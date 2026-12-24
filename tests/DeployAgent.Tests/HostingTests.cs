using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Publishing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace DeployAgent.Tests;

/// <summary>Sends the IIS scripts to a private copy of an IIS Express configuration file. Everything else is real.</summary>
public sealed class IisExpressExecutor(ITargetExecutor inner, string config) : ITargetExecutor, ITargetExecutorFactory
{
    public Task<T> RunAsync<T>(TargetScript script, IReadOnlyDictionary<string, object?>? parameters = null, IProgress<string>? log = null, CancellationToken ct = default)
    {
        // The lock would last as long as the shared session. It has its own tests.
        if (script == TargetScript.AcquireDeploymentLock)
            return Task.FromResult(JsonSerializer.Deserialize<T>("""{"Acquired":true}""")!);
        if (script is TargetScript.GetOtherSites or TargetScript.GetIisState or TargetScript.SetIisState or TargetScript.TestPorts)
            parameters = new Dictionary<string, object?>(parameters!) { ["ConfigPath"] = config };
        return inner.RunAsync<T>(script, parameters, log, ct);
    }

    public Task<IUploadedFile> UploadFileAsync(string localPath, IProgress<double>? progress = null, CancellationToken ct = default) =>
        inner.UploadFileAsync(localPath, progress, ct);
    public ITargetExecutor Create(TargetConnection connection) => this;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class MemoryResources : IManagedResourceStore
{
    public HashSet<(ManagedResourceType Type, string Name)> Items { get; } = [];
    public Task<IReadOnlySet<string>> ListAsync(int projectId, ManagedResourceType type, CancellationToken ct = default, string scope = "") =>
        Task.FromResult<IReadOnlySet<string>>(Items.Where(i => i.Type == type).Select(i => i.Name).ToHashSet());
    public Task AddAsync(int projectId, int deploymentId, ManagedResourceType type, string name, string scope = "") { Items.Add((type, name)); return Task.CompletedTask; }
    public Task RemoveAsync(int projectId, ManagedResourceType type, string name, string scope = "") { Items.Remove((type, name)); return Task.CompletedTask; }
}

/// <summary>A private IIS Express configuration, a temporary install folder and the real deployment steps.</summary>
public abstract class IisExpressTests(LocalPowerShell shell) : IClassFixture<LocalPowerShell>, IAsyncLifetime
{
    private static readonly string IisExpress = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IIS Express");
    private static readonly string Me = WindowsIdentity.GetCurrent().User!.Value;

    private sealed class NoProgress : IProgress<DeploymentUpdate>
    {
        public void Report(DeploymentUpdate value) { }
    }

    private sealed class Planner(IReadOnlyList<Func<IDeploymentStep>> steps) : IDeploymentPlanner
    {
        public IReadOnlyList<IDeploymentStep> CreateSteps(DeploymentRequest request) => [.. steps.Select(s => s())];
    }

    private readonly TempFolder _root = new();
    protected MemoryResources Resources { get; } = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
    protected TestStore Store { get; private set; } = null!;
    protected DeploymentRequest Request { get; set; } = null!;
    protected string Config { get; private set; } = null!;
    protected bool Fail { get; set; }

    /// <summary>Whether to keep a deployment whose websites do not work.</summary>
    protected bool Keep { get; set; }
    protected virtual IDeploymentVerifier Verifier => new FakeVerifier();

    /// <summary>Steps that run after the files are copied.</summary>
    protected virtual IEnumerable<Func<IDeploymentStep>> StepsBeforeWebsites() => [];

    protected string Target => Path.Combine(_root.Path, "target");
    protected IisExpressExecutor Executor => new(shell.Executor, Config);

    public async ValueTask InitializeAsync()
    {
        var template = Path.Combine(IisExpress, "config", "templates", "PersonalWebServer", "applicationhost.config");
        Assert.SkipUnless(File.Exists(template), "IIS Express is not installed.");
        Config = Path.Combine(_root.Path, "applicationhost.config");
        // Register the ASP.NET Core Module, as the Hosting Bundle does on a server.
        await File.WriteAllTextAsync(Config, (await File.ReadAllTextAsync(template))
            .Replace("<sectionGroup name=\"rewrite\">", "<section name=\"aspNetCore\" overrideModeDefault=\"Allow\" />\n<sectionGroup name=\"rewrite\">")
            .Replace("<add name=\"RewriteModule\" image", "<add name=\"AspNetCoreModuleV2\" image=\"%IIS_BIN%\\Asp.Net Core Module\\V2\\aspnetcorev2.dll\" />\n<add name=\"RewriteModule\" image")
            .Replace("<add name=\"RewriteModule\" />", "<add name=\"AspNetCoreModuleV2\" />\n<add name=\"RewriteModule\" />"));

        Store = await TestStore.CreateAsync();
        var backend = Path.Combine(Repository.Root, "samples", "SampleApi", "publish");
        Assert.SkipUnless(Directory.Exists(backend), "Publish samples/SampleApi first.");
        _root.Add(@"web\index.html", "<html>hello from the frontend</html>").Add(@"web\main.js", "1");
        var inspector = new PublishInspector();
        var web = Path.Combine(_root.Path, "web");
        Request = new DeploymentRequest(await Store.Projects.SaveAsync(new ProjectInput { Name = "Shop", PublicHost = "a" }), "Shop", "This computer",
            TargetConnection.Local, Target,
            new PackageSource(backend, "", new Dictionary<string, string>()), (await inspector.InspectBackendAsync(backend)).Info!,
            new PackageSource(web, "", new Dictionary<string, string>()), (await inspector.InspectFrontendAsync(web)).Info!)
        {
            BackendSite = new SiteSettings("Shop-api", WebProtocol.Http, FreePort()),
            FrontendSite = new SiteSettings("Shop-web", WebProtocol.Http, FreePort()),
            Variables = [new("ASPNETCORE_ENVIRONMENT", "Staging"), new("Cors__AllowedOrigins__0", "http://shop.test")],
            PersistentFolders = ["uploads", @"data\logs"]
        };
    }

    public ValueTask DisposeAsync()
    {
        Store?.Dispose();
        _root.Dispose();
        return ValueTask.CompletedTask;
    }

    protected static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    protected DeploymentEngine Engine()
    {
        var packages = new PackageBuilder(Store.Folder);
        List<Func<IDeploymentStep>> steps =
        [
            () => new FoldersStep(Me),
            () => new CopyReleaseStep("backend", Request.Backend, 1, packages),
            () => new CopyReleaseStep("frontend", Request.Frontend, 1, packages),
            () => new PersistentFoldersStep(),
            .. StepsBeforeWebsites(),
            () => new WebsitesStep(Resources)
        ];
        if (Fail)
            steps.Add(() => new FakeStep("last", []) { Work = (_, _) => throw new DeploymentException("forced") });
        return new DeploymentEngine(new Planner(steps), Executor, Store.Recorder, Verifier, new SecretMasker(), _time, NullLogger<DeploymentEngine>.Instance);
    }

    protected async Task<DeploymentOutcome> DeployAsync()
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        return await Engine().RunAsync(Request, new NoProgress(), _ => Task.FromResult(Keep));
    }

    protected Task<IisState> StateAsync() => Executor.RunAsync<IisState>(TargetScript.GetIisState, new Dictionary<string, object?> { ["Names"] = new[] { "Shop-api", "Shop-web" } });

    protected sealed class RunningServer(Process process) : IAsyncDisposable
    {
        private readonly Task _output = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        public bool HasExited => process.HasExited;

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await _output;
            process.Dispose();
        }
    }

    /// <summary>Lets IIS Express host one deployed website with the ASP.NET Core Module.</summary>
    protected async Task<RunningServer> StartServerAsync(string site, int port, Dictionary<string, string>? environment = null)
    {
        // Without administrator rights only "localhost" can be opened, so this copy of the configuration is limited to it.
        var config = Path.Combine(_root.Path, $"{site}.config");
        await File.WriteAllTextAsync(config, (await File.ReadAllTextAsync(Config)).Replace($"*:{port}:", $"*:{port}:localhost"));
        var start = new ProcessStartInfo(Path.Combine(IisExpress, "iisexpress.exe"), $"\"/config:{config}\" /site:{site} /systray:false")
        {
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // IIS gives the pool's variables to its worker process. IIS Express has none, so the test does it.
        foreach (var (name, value) in environment ?? [])
            start.Environment[name] = value;
        return new RunningServer(Process.Start(start)!);
    }

    /// <summary>Serves one deployed website and asks it for a page.</summary>
    protected async Task ServeAndCheckAsync(string site, int port, string path, string expected, Dictionary<string, string>? environment = null)
    {
        await using var server = await StartServerAsync(site, port, environment);
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string? answer = null;
            for (var attempt = 0; attempt < 30 && answer is null; attempt++)
            {
                try
                {
                    using var response = await client.GetAsync($"http://localhost:{port}/{path}");
                    answer = $"{(int)response.StatusCode} {System.Text.RegularExpressions.Regex.Replace(await response.Content.ReadAsStringAsync(), "<style.*?</style>|<[^>]+>|\\s+", " ", System.Text.RegularExpressions.RegexOptions.Singleline)}";
                }
                catch (HttpRequestException ex) when (ex.StatusCode is null && !server.HasExited)
                {
                    await Task.Delay(200);
                }
            }
            Assert.True(answer?.StartsWith("200") == true && answer.Contains(expected), answer);
        }
    }
}

public class HostingTests(LocalPowerShell shell) : IisExpressTests(shell)
{
    [Fact]
    public async Task Deploys_redeploys_and_restores_the_working_release_after_a_failure()
    {
        var original = await File.ReadAllTextAsync(Config);
        // Someone else's website, as on a server that already hosts others.
        original = original.Replace("<siteDefaults>", """
            <site name="Customer" id="77"><application path="/" applicationPool="Clr4IntegratedAppPool"><virtualDirectory path="/" physicalPath="C:\Customer" /></application>
            <bindings><binding protocol="http" bindingInformation="*:61234:" /></bindings></site><siteDefaults>
            """);
        await File.WriteAllTextAsync(Config, original);
        System.Xml.Linq.XElement Foreign() => System.Xml.Linq.XDocument.Parse(File.ReadAllText(Config)).Descendants("site").Single(s => (string?)s.Attribute("name") == "Customer");
        var foreign = Foreign();

        // A failed first deployment leaves nothing behind.
        Fail = true;
        var failed = await DeployAsync();
        Assert.Equal("forced", failed.Error);
        Assert.Equal((DeploymentStatus.Failed, false), (failed.Status, failed.RollbackIncomplete));
        Assert.All((await StateAsync()).Sites, s => Assert.False(s.Exists));
        Assert.All((await StateAsync()).Pools, p => Assert.False(p.Exists));
        Assert.DoesNotContain("Shop-", await File.ReadAllTextAsync(Config));
        Assert.Empty(Resources.Items);

        Assert.True(System.Xml.Linq.XNode.DeepEquals(foreign, Foreign()));

        Fail = false;
        var first = await DeployAsync();
        Assert.Null(first.Error);
        Assert.True(System.Xml.Linq.XNode.DeepEquals(foreign, Foreign()));
        Assert.Contains("Customer", (await OtherSites.ReadAsync(Executor, ["Shop-api", "Shop-web"], CancellationToken.None)).Select(s => s.Name));
        Assert.DoesNotContain("Shop-api", (await OtherSites.ReadAsync(Executor, ["Shop-api", "Shop-web"], CancellationToken.None)).Select(s => s.Name));
        var state = await StateAsync();
        Assert.Equal(Path.Combine(Target, "backend", "releases", first.Version), state.Sites[0].Path);
        Assert.Equal(new IisBinding("http", $"*:{Request.FrontendSite.Port}:", "", false), Assert.Single(state.Sites[1].Bindings));
        Assert.Equal(Request.Variables, state.Pools[0].Variables);
        Assert.Empty(state.Pools[1].Variables);
        Assert.Equal(4, Resources.Items.Count);
        Assert.Contains("managedRuntimeVersion=\"\"", await File.ReadAllTextAsync(Config));

        // An upload must survive everything that follows.
        await File.WriteAllTextAsync(Path.Combine(state.Sites[0].Path, "uploads", "photo.txt"), "mine");
        await ServeAndCheckAsync("Shop-api", Request.BackendSite.Port, "health", "healthy");
        await ServeAndCheckAsync("Shop-web", Request.FrontendSite.Port, "", "hello from the frontend");

        // The same settings again: nothing is duplicated, only the path moves.
        var plan = await Engine().PreviewAsync(Request);
        Assert.Equal(PlannedAction.NoChange, plan[0].Check.Action);
        Assert.DoesNotContain(plan[^1].Check.Details, d => d.Contains("settings") || d.Contains("listens"));
        var second = await DeployAsync();
        Assert.Null(second.Error);
        state = await StateAsync();
        Assert.EndsWith(second.Version, state.Sites[0].Path);
        Assert.Equal(2, (await File.ReadAllTextAsync(Config)).Split("<site name=\"Shop-").Length - 1);
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(state.Sites[0].Path, "uploads", "photo.txt")));

        // A failure after new settings and a new port were applied brings the second release back exactly.
        var working = await File.ReadAllTextAsync(Config);
        var good = Request;
        Request = Request with { Variables = [new("New", "1")], FrontendSite = Request.FrontendSite with { Port = FreePort() } };
        Fail = true;
        Assert.Equal((DeploymentStatus.Failed, false), ((failed = await DeployAsync()).Status, failed.RollbackIncomplete));
        Assert.Equal(JsonSerializer.Serialize(state), JsonSerializer.Serialize(await StateAsync()));
        Assert.Equal(working.Length, (await File.ReadAllTextAsync(Config)).Length);
        Assert.Equal(4, Resources.Items.Count);
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(Target, "shared", "uploads", "photo.txt")));
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(Target, "backend", "releases")).Length);
        Request = good;
        await ServeAndCheckAsync("Shop-api", Request.BackendSite.Port, "health", "healthy");

        // Nothing else in the configuration was touched.
        Assert.Contains("name=\"WebSite1\"", original);
        Assert.Contains("name=\"WebSite1\"", await File.ReadAllTextAsync(Config));
    }

    private async Task<StepCheck> CheckWebsitesAsync() =>
        await new WebsitesStep(Resources).CheckAsync(new DeploymentContext(Request, Executor, "20260102-030405"), CancellationToken.None);

    [Fact]
    public async Task Refuses_websites_that_it_did_not_create()
    {
        Assert.Null((await CheckWebsitesAsync()).Problem);
        Request = Request with { FrontendSite = Request.FrontendSite with { Name = "WebSite1" } };
        Assert.Contains("\"WebSite1\" already exists", (await CheckWebsitesAsync()).Problem);
    }

    [Fact]
    public async Task Finds_port_conflicts_before_anything_changes_and_suggests_a_free_port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var taken = ((IPEndPoint)listener.LocalEndpoint).Port;
        Request = Request with { BackendSite = Request.BackendSite with { Port = taken } };
        var problem = (await CheckWebsitesAsync()).Problem!;
        Assert.Contains($"Port {taken} is already used by the program", problem);
        Assert.Contains("is free", problem);

        var before = await File.ReadAllTextAsync(Config);
        Assert.Contains($"Port {taken}", (await DeployAsync()).Error);
        Assert.False(Directory.Exists(Target));
        Assert.Equal(before, await File.ReadAllTextAsync(Config));

        // 8080 belongs to the example website in the configuration.
        var ports = await Executor.RunAsync<PortStates>(TargetScript.TestPorts, new Dictionary<string, object?> { ["Ports"] = new[] { 8080 } });
        Assert.Contains("WebSite1", ports.Ports[0].UsedBy);
        ports = await Executor.RunAsync<PortStates>(TargetScript.TestPorts, new Dictionary<string, object?> { ["Ports"] = new[] { 8080 }, ["OwnSites"] = new[] { "WebSite1" } });
        Assert.Null(ports.Ports[0].UsedBy);
    }

    [Fact]
    public async Task The_review_names_settings_but_never_shows_values()
    {
        Request = Request with { Variables = [new("Api__Key", "t0psecret")], Backend = Request.Backend };
        var check = await CheckWebsitesAsync();
        Assert.Contains(check.Details, d => d.Contains("Api__Key"));
        Assert.DoesNotContain(check.Details, d => d.Contains("t0psecret"));
        Assert.DoesNotContain("t0psecret", Request.ToString());

        await DeployAsync();
        await using var db = Store.Open();
        var saved = await db.Deployments.Include(d => d.Steps).Include(d => d.Logs).SingleAsync();
        Request = Request with { Variables = [] };
        Assert.Contains((await CheckWebsitesAsync()).Details, d => d.Contains("Remove backend settings: Api__Key"));
        await DeployAsync();
        db.ChangeTracker.Clear();
        foreach (var deployment in await db.Deployments.Include(d => d.Steps).Include(d => d.Logs).ToListAsync())
            Assert.DoesNotContain("t0psecret", JsonSerializer.Serialize(new { deployment.SettingsSnapshot, Undo = deployment.Steps.Select(s => s.UndoState), Log = deployment.Logs.Select(l => l.Message) }));

        Request = Request with { Variables = [new("A", "1")], BackendInfo = Request.BackendInfo with { WebConfigVariables = ["a"] } };
        Assert.Contains("web.config also sets", Assert.Single((await CheckWebsitesAsync()).Warnings!));
    }
}

public class HostingScriptTests(LocalPowerShell shell) : IClassFixture<LocalPowerShell>
{
    private static readonly string Me = WindowsIdentity.GetCurrent().User!.Value;
    private readonly ITargetExecutor _executor = shell.Executor;

    [Fact]
    public void Application_pool_accounts_follow_from_the_name() =>
        // The documented account of the pool that every IIS has.
        Assert.Equal("S-1-5-82-3006700770-424185619-1745488364-794895919-4004696415", WellKnownAccounts.ApplicationPool("DefaultAppPool"));

    [Fact]
    public async Task Folders_get_exactly_the_wanted_permissions_and_can_be_restored()
    {
        using var root = new TempFolder().Add(@"target\frontend\old.txt", "old");
        var target = Path.Combine(root.Path, "target");
        var frontend = new DirectoryInfo(Path.Combine(target, "frontend"));
        var before = frontend.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var request = Requests.Create(root: target) with { PersistentFolders = ["uploads"] };
        var context = new DeploymentContext(request, _executor, "20260102-030405");
        var step = new FoldersStep(Me);
        var reporter = new NoReporter();

        var check = await step.CheckAsync(context, CancellationToken.None);
        Assert.Equal(PlannedAction.Create, check.Action);
        Assert.False(Directory.Exists(Path.Combine(target, "backend")));
        await step.ExecuteAsync(context, reporter, CancellationToken.None);

        var pool = WellKnownAccounts.ApplicationPool(request.BackendSite.Name);
        var rules = Rules(Path.Combine(target, "backend"), includeInherited: false);
        Assert.Equal(new[] { WellKnownAccounts.Administrators, WellKnownAccounts.System, Me, pool }.Order(), rules.Keys.Order());
        Assert.Equal(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, rules[pool]);
        Assert.True(Rules(Path.Combine(target, "shared", "uploads"), includeInherited: false)[pool].HasFlag(FileSystemRights.Modify));
        Assert.DoesNotContain(pool, Rules(frontend.FullName, includeInherited: true).Keys);

        Assert.Equal(PlannedAction.NoChange, (await new FoldersStep(Me).CheckAsync(context, CancellationToken.None)).Action);

        await step.RollbackAsync(context, reporter, CancellationToken.None);
        Assert.Equal(before, frontend.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.Equal([frontend.FullName], Directory.GetDirectories(target));
    }

    private static Dictionary<string, FileSystemRights> Rules(string path, bool includeInherited) => new DirectoryInfo(path).GetAccessControl()
        .GetAccessRules(true, includeInherited, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
        .GroupBy(r => r.IdentityReference.Value).ToDictionary(g => g.Key, g => g.Aggregate((FileSystemRights)0, (all, r) => all | r.FileSystemRights));

    private sealed class NoReporter : IStepReporter
    {
        public void Log(string message) { }
        public void Progress(double ratio) { }
        public Task SaveUndoStateAsync(string state) => Task.CompletedTask;
        public void KeepsChange(string note) { }
    }

    [Fact]
    public async Task Published_files_fill_a_shared_folder_but_never_replace_what_is_there()
    {
        using var root = new TempFolder().Add(@"release\uploads\sub\new.txt", "new").Add(@"release\uploads\kept.txt", "published")
            .Add(@"shared\uploads\kept.txt", "user").Add(@"shared\data\logs\x.txt", "x");
        var parameters = new Dictionary<string, object?>
        {
            ["Release"] = Path.Combine(root.Path, "release"), ["Shared"] = Path.Combine(root.Path, "shared"), ["Names"] = new[] { "uploads", @"data\logs" }
        };
        await _executor.RunAsync<object>(TargetScript.LinkFolders, parameters);
        string Read(string path) => File.ReadAllText(Path.Combine(root.Path, path));
        Assert.Equal(("user", "new", "x"), (Read(@"release\uploads\kept.txt"), Read(@"shared\uploads\sub\new.txt"), Read(@"release\data\logs\x.txt")));
        Assert.NotNull(new DirectoryInfo(Path.Combine(root.Path, @"release\uploads")).LinkTarget);

        foreach (var name in new[] { @"..\other", @"C:\Windows", "a.", "" })
        {
            parameters["Names"] = new[] { name };
            await Assert.ThrowsAsync<TargetException>(() => _executor.RunAsync<object>(TargetScript.LinkFolders, parameters));
        }
    }

    [Fact]
    public async Task Firewall_scripts_read_rules_and_refuse_foreign_ones()
    {
        var rules = await _executor.RunAsync<FirewallRules>(TargetScript.GetFirewallRules, new Dictionary<string, object?> { ["Names"] = new[] { "GenixDeploy-none" } });
        Assert.Equal(new FirewallRule("GenixDeploy-none", 0, false), Assert.Single(rules.Rules));
        var error = await Assert.ThrowsAsync<TargetException>(() => _executor.RunAsync<object>(TargetScript.SetFirewallRules,
            new Dictionary<string, object?> { ["Rules"] = """{"Rules":[{"Name":"CoreNet-DNS","Port":0}]}""" }));
        Assert.Contains("was not created by GenixDeploy", error.Message);
    }

    [Fact]
    public async Task Certificates_are_listed_and_bad_files_refused()
    {
        var service = new ServerService(new TargetExecutorFactoryStub(_executor), NullLogger<ServerService>.Instance);
        Assert.NotNull(await service.GetCertificatesAsync(TargetConnection.Local));

        using var folder = new TempFolder();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var expired = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-9), DateTimeOffset.Now.AddDays(-1));
        folder.Add("expired.pfx", expired.Export(X509ContentType.Pfx, "right")).Add("public.pfx", expired.Export(X509ContentType.Cert));
        async Task<string> FailAsync(string file, string password) => (await Assert.ThrowsAsync<TargetException>(() =>
            service.ImportCertificateAsync(TargetConnection.Local, Path.Combine(folder.Path, file), password))).Message;
        Assert.Contains("Check the password", await FailAsync("expired.pfx", "wrong"));
        Assert.Contains("expired on", await FailAsync("expired.pfx", "right"));
        Assert.Contains("no private key", await FailAsync("public.pfx", ""));
    }

    // Keeps the shared session open when the service disposes its executor.
    private sealed class TargetExecutorFactoryStub(ITargetExecutor executor) : ITargetExecutorFactory
    {
        public ITargetExecutor Create(TargetConnection connection) => new IisExpressExecutor(executor, "");
    }
}

public class FirewallStepTests
{
    private sealed class Firewall : ITargetExecutor
    {
        public Dictionary<string, int> Rules { get; } = [];
        public Task<T> RunAsync<T>(TargetScript script, IReadOnlyDictionary<string, object?>? parameters = null, IProgress<string>? log = null, CancellationToken ct = default)
        {
            if (script == TargetScript.GetFirewallRules)
                return Task.FromResult((T)(object)new FirewallRules([.. ((string[])parameters!["Names"]!).Select(n => new FirewallRule(n, Rules.GetValueOrDefault(n), Rules.ContainsKey(n)))]));
            foreach (var rule in JsonSerializer.Deserialize<FirewallRules>((string)parameters!["Rules"]!)!.Rules)
            {
                Rules.Remove(rule.Name);
                if (rule.Port > 0)
                    Rules[rule.Name] = rule.Port;
            }
            return Task.FromResult(JsonSerializer.Deserialize<T>("{}")!);
        }
        public Task<IUploadedFile> UploadFileAsync(string localPath, IProgress<double>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoReporter : IStepReporter
    {
        public void Log(string message) { }
        public void Progress(double ratio) { }
        public Task SaveUndoStateAsync(string state) => Task.CompletedTask;
        public void KeepsChange(string note) { }
    }

    [Fact]
    public async Task Rules_are_created_updated_and_put_back()
    {
        var firewall = new Firewall();
        var resources = new MemoryResources();
        async Task<(FirewallStep, StepCheck, DeploymentContext)> CheckAsync(int port)
        {
            var request = Requests.Create();
            var context = new DeploymentContext(request with { BackendSite = request.BackendSite with { Port = port } }, firewall, "v");
            var step = new FirewallStep(resources);
            return (step, await step.CheckAsync(context, CancellationToken.None), context);
        }

        var (step, check, context) = await CheckAsync(5000);
        Assert.Equal((PlannedAction.Create, 2), (check.Action, check.Details.Count));
        await step.ExecuteAsync(context, new NoReporter(), CancellationToken.None);
        Assert.Equal(PlannedAction.NoChange, (await CheckAsync(5000)).Item2.Action);

        (step, check, context) = await CheckAsync(5001);
        Assert.Equal((PlannedAction.Update, "Allow incoming connections on TCP port 5001"), (check.Action, Assert.Single(check.Details)));
        await step.ExecuteAsync(context, new NoReporter(), CancellationToken.None);
        await step.RollbackAsync(context, new NoReporter(), CancellationToken.None);
        Assert.Equal([5000, 8080], firewall.Rules.Values.Order());
        Assert.Equal(2, resources.Items.Count);
    }
}
