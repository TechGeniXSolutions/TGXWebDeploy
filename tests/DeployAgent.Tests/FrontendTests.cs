using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Publishing;
using DeployAgent.Infrastructure.Verification;
using Microsoft.Extensions.Time.Testing;

namespace DeployAgent.Tests;

public class FrontendAddressTests
{
    [Fact]
    public void Finds_likely_backends_first_and_leaves_out_documentation()
    {
        var origins = FrontendAddresses.FindOrigins([
            ("a.js", "see https://angular.dev/errors and http://www.w3.org/2000/svg; x=\"https://cdn.example.com/lib\""),
            ("b.js", "u=\"https://localhost:7001/api\",v=`https://localhost:7001/${id}`,w='http://[::1]:5000/x',y=\"https://${host}/z\"")]);
        Assert.Equal(["https://localhost:7001", "http://[::1]:5000", "https://cdn.example.com"], origins.Select(o => o.Origin));
        Assert.Equal((2, "https://localhost:7001/api"), (origins[0].Count, origins[0].Example));
        Assert.Equal([true, true, false], origins.Select(o => o.IsLikely));
        Assert.Equal("/api", FrontendAddresses.FindRelativeApi("get(\"/api/orders\")"));
        Assert.Null(FrontendAddresses.FindRelativeApi("\"/apiary\" \"x/api/\""));
    }

    [Fact]
    public void Replaces_only_the_whole_address()
    {
        const string script = "\"http://localhost:50/a\" \"http://localhost:5000/a\" \"http://localhost/b\" \"HTTP://LOCALHOST:50\" \"http://localhost:50.\" \"xhttp://localhost:50\"";
        Assert.Equal("\"https://x$1/a\" \"http://localhost:5000/a\" \"http://localhost/b\" \"https://x$1\" \"https://x$1.\" \"xhttp://localhost:50\"",
            FrontendAddresses.ReplaceOrigin(script, "http://localhost:50", "https://x$1"));
        Assert.Equal("http://api.com.evil http://api.com-x N/y", FrontendAddresses.ReplaceOrigin("http://api.com.evil http://api.com-x http://api.com/y", "http://api.com", "N"));
    }

    [Fact]
    public void Reads_and_changes_one_setting_and_keeps_the_rest()
    {
        const string json = """{ /* note */ "title": "Ä & <b>", "count": 3, "api": { "url": "https://localhost:1/api", "key.x": "y" }, "list": ["a"], }""";
        var file = FrontendAddresses.ReadConfig("config.json", json)!;
        Assert.Equal(new ConfigValue("api.url", "https://localhost:1/api", true), file.Values[0]);
        Assert.Equal(2, file.Values.Count);
        var changed = JsonNode.Parse(FrontendAddresses.SetConfigValue(json, "api.url", "http://b/api"))!;
        Assert.Equal(("http://b/api", "Ä & <b>", 3, "y"), ((string)changed["api"]!["url"]!, (string)changed["title"]!, (int)changed["count"]!, (string)changed["api"]!["key.x"]!));
        Assert.Throws<KeyNotFoundException>(() => FrontendAddresses.SetConfigValue(json, "api.gone", "x"));
        Assert.Throws<KeyNotFoundException>(() => FrontendAddresses.SetConfigValue(json, "count", "x"));
        Assert.Null(FrontendAddresses.ReadConfig("config.json", "[1]"));
        Assert.Null(FrontendAddresses.ReadConfig("config.json", "{ broken"));
    }

    [Theory]
    [InlineData("config.json", true)]
    [InlineData("assets/app-settings.json", true)]
    [InlineData("assets/env.prod.json", true)]
    [InlineData("i18n/en.json", false)]
    [InlineData("ngsw.json", false)]
    [InlineData("config.js", false)]
    public void Recognizes_settings_files(string path, bool expected) => Assert.Equal(expected, FrontendAddresses.IsConfigFile(path));

    [Theory]
    [InlineData("main-FA4LBMCL.js", true)]
    [InlineData("media/logo.3f2a9c1b4d5e6f70.svg", true)]
    [InlineData("ngsw-worker.js", false)]
    [InlineData("favicon.ico", false)]
    [InlineData("my-document.js", false)]
    public void Recognizes_names_that_change_with_the_content(string path, bool expected) => Assert.Equal(expected, FileHashes.HasHashedName(path));
}

public class FrontendWebConfigTests
{
    private static readonly WebConfigOptions Plain = new(null, null, ["main-FA4LBMCL.js"]);

    [Fact]
    public void Creates_rules_types_and_caching()
    {
        var root = XDocument.Parse(FrontendWebConfig.Create(null, new WebConfigOptions("/api", "http://localhost:5000", ["main-FA4LBMCL.js"]))).Root!;
        var rules = root.Descendants("rule").ToList();
        Assert.Equal(["http://localhost:5000/api{R:1}", "/index.html"], rules.Select(r => r.Element("action")!.Attribute("url")!.Value));
        var calls = new Regex(rules[0].Element("match")!.Attribute("url")!.Value);
        Assert.Equal([true, true, false, false], new[] { "api", "api/orders/1", "apiary", "x/api" }.Select(p => calls.IsMatch(p)));
        Assert.Equal("main-FA4LBMCL.js", Assert.Single(root.Elements("location")).Attribute("path")!.Value);
        Assert.Equal(root.Descendants("mimeMap").Count(), root.Descendants("mimeMap").Select(m => m.Attribute("fileExtension")!.Value).Distinct().Count());
    }

    [Fact]
    public void Keeps_what_an_existing_file_contains()
    {
        const string existing = """
            <configuration><system.webServer>
              <rewrite><rules><rule name="Angular"><match url=".*" /><action type="Rewrite" url="./index.html" /></rule></rules></rewrite>
              <staticContent><mimeMap fileExtension=".JSON" mimeType="text/json" /><clientCache cacheControlMode="UseMaxAge" cacheControlMaxAge="1.00:00:00" /></staticContent>
              <httpProtocol><customHeaders><add name="X-Test" value="1" /></customHeaders></httpProtocol>
            </system.webServer></configuration>
            """;
        var text = FrontendWebConfig.Create(existing, Plain);
        var root = XDocument.Parse(text).Root!;
        Assert.Equal("Angular", Assert.Single(root.Descendants("rule")).Attribute("name")!.Value);
        Assert.Equal("text/json", root.Descendants("mimeMap").Single(m => m.Attribute("fileExtension")!.Value.Equals(".json", StringComparison.OrdinalIgnoreCase)).Attribute("mimeType")!.Value);
        Assert.Single(root.Descendants("clientCache"));
        Assert.Single(root.Descendants("customHeaders").Elements("add"));
        // Running it again changes nothing.
        Assert.Equal(text, FrontendWebConfig.Create(text, Plain));
        var own = FrontendWebConfig.Create(null, Plain);
        Assert.Equal(own, FrontendWebConfig.Create(own, Plain));
        Assert.Throws<FormatException>(() => FrontendWebConfig.Create("<configuration>", Plain));
        Assert.Throws<FormatException>(() => FrontendWebConfig.Create("<other />", Plain));
    }
}

public class FrontendConnectorTests
{
    public static readonly string Build = Path.Combine(Repository.Root, "samples", "sample-web", "dist", "sample-web", "browser");

    private static async Task<(ConnectedFrontend Result, FrontendInfo Info)> ConnectAsync(string path, FrontendConnection connection)
    {
        var info = (await new PublishInspector().InspectFrontendAsync(path)).Info!;
        return (await new FrontendConnector(TimeProvider.System).ConnectAsync(path, info, connection), info);
    }

    [Fact]
    public async Task Recognizes_how_a_real_build_finds_its_backend()
    {
        Assert.SkipUnless(Directory.Exists(Build), "Build samples/sample-web first.");
        var info = (await new PublishInspector().InspectFrontendAsync(Build)).Info!;
        Assert.Equal(("config.json", "api.url"), (info.Clues.ConfigFiles[0].Path, info.Clues.ConfigFiles[0].Values[0].Path));
        Assert.Equal("https://localhost:7001", Assert.Single(info.Clues.Origins).Origin);
        Assert.StartsWith("polyfills-", info.Marker);
    }

    [Fact]
    public async Task Changing_a_real_build_keeps_every_checksum_correct()
    {
        Assert.SkipUnless(Directory.Exists(Build), "Build samples/sample-web first.");
        var before = Directory.GetFiles(Build).ToDictionary(f => f, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        var (result, _) = await ConnectAsync(Build, new FrontendConnection(ApiUrlStrategy.ReplaceInBundles, "http://server01:5000") { Origins = ["https://localhost:7001"] });

        var added = result.Package.AddedFiles;
        var script = Assert.Single(added.Keys, k => k.EndsWith(".js"));
        Assert.Contains("http://server01:5000/api", added[script]);
        Assert.Equal(new ContentCheck(script, "http://server01:5000"), result.Check);
        byte[] Deployed(string name) => added.TryGetValue(name, out var text) ? Encoding.UTF8.GetBytes(text) : File.ReadAllBytes(Path.Combine(Build, name));

        // Browsers compare these with the files, and refuse to run a script that differs.
        var tags = Regex.Matches(added["index.html"], "(?:src|href)=\"([^\"]+)\"[^>]*integrity=\"sha384-([^\"]+)\"");
        Assert.True(tags.Count >= 4);
        Assert.All(tags, t => Assert.Equal(Convert.ToBase64String(SHA384.HashData(Deployed(t.Groups[1].Value))), t.Groups[2].Value));
        // Angular's service worker does the same with its own list.
        var hashes = JsonNode.Parse(added["ngsw.json"])!["hashTable"]!.AsObject();
        Assert.True(hashes.Count >= 6);
        Assert.All(hashes, h => Assert.Equal(Convert.ToHexStringLower(SHA1.HashData(Deployed(h.Key[1..]))), (string)h.Value!));

        // The changed script keeps its name, so browsers must not keep an old copy of it.
        Assert.DoesNotContain($"path=\"{script}\"", added["web.config"]);
        Assert.Contains("path=\"polyfills-", added["web.config"]);
        Assert.All(before, f => Assert.Equal(f.Value, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.Key)))));
    }

    [Fact]
    public async Task Leaves_out_compressed_copies_of_changed_files_and_reports_what_no_longer_fits()
    {
        using var folder = new TempFolder().Add("index.html", "<script src=\"main.js\"></script>").Add("main.js", "'http://localhost:1/api'").Add("main.js.gz").Add("main.js.br")
            .Add("other.js", "1").Add("other.js.gz").Add("assets/config.json", """{"apiUrl":"x"}""");
        var replace = new FrontendConnection(ApiUrlStrategy.ReplaceInBundles, "http://b") { Origins = ["http://localhost:1"] };
        var (result, info) = await ConnectAsync(folder.Zip(), replace);
        Assert.Equal(["main.js.br", "main.js.gz"], result.Package.RemovedFiles.Order());
        Assert.Equal("main.js", info.Marker);

        var config = new FrontendConnection(ApiUrlStrategy.RuntimeConfigFile, "http://b") { ApiPath = "/api", ConfigFile = "assets/config.json", ConfigKey = "apiUrl" };
        (result, _) = await ConnectAsync(folder.Path, config);
        Assert.Contains("http://b/api", result.Package.AddedFiles["assets/config.json"]);
        Assert.Equal(["assets/config.json", "web.config"], result.Package.AddedFiles.Keys.Order());

        async Task<string> FailAsync(FrontendConnection c) => (await Assert.ThrowsAsync<DeploymentException>(() => ConnectAsync(folder.Path, c))).Message;
        Assert.Contains("no longer contains http://gone", await FailAsync(replace with { Origins = ["http://gone"] }));
        Assert.Contains("no longer contains config.json", await FailAsync(config with { ConfigFile = "config.json" }));
        Assert.Contains("\"other\" is no longer in", await FailAsync(config with { ConfigKey = "other" }));
        folder.Add("web.config", "<broken");
        Assert.Contains("not valid XML", await FailAsync(config));
    }
}

public class DeploymentVerifierTests
{
    /// <summary>Answers for the web server itself and for this computer.</summary>
    private sealed class FakeWeb(FakeTimeProvider time) : ITargetExecutor, IWebProbe
    {
        public Func<string, string?, WebAnswer> Server { get; set; } = Good;
        public Func<string, string?, WebAnswer> Network { get; set; } = Good;
        public List<string> Events { get; } = [];
        public IReadOnlyList<OtherSite> OtherNow { get; set; } = [];
        public List<string?> Hosts { get; } = [];
        public int Asked { get; private set; }

        public static WebAnswer Good(string url, string? origin) => origin is not null ? new(204, AllowOrigin: origin) : new(200, url.Contains(":5000") ? "ok" : "<script src=main-1.js>");

        public Task<WebAnswer> AskAsync(WebQuestion question, CancellationToken ct) => Task.FromResult(Network(question.Url, question.Origin));

        public Task<T> RunAsync<T>(TargetScript script, IReadOnlyDictionary<string, object?>? parameters = null, IProgress<string>? log = null, CancellationToken ct = default)
        {
            if (script == TargetScript.GetOtherSites)
                return Task.FromResult(JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(new { Sites = OtherNow }))!);
            if (script == TargetScript.GetHostingEvents)
                return Task.FromResult(JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(new { Messages = Events }))!);
            Assert.Equal(TargetScript.RequestUrl, script);
            Asked++;
            // Waiting between two attempts must not take real time.
            time.AutoAdvanceAmount = TimeSpan.FromSeconds(1);
            Hosts.Add(parameters!["HostName"] as string);
            return Task.FromResult((T)(object)Server((string)parameters["Url"]!, parameters["Origin"] as string is { Length: > 0 } origin ? origin : null));
        }

        public Task<IUploadedFile> UploadFileAsync(string localPath, IProgress<double>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private readonly FakeTimeProvider _time = new();
    private readonly FakeWeb _web;
    private DeploymentRequest _request = Requests.Create() with
    {
        BackendUrl = "http://shop:5000", FrontendUrl = "http://shop:8080", CorsOrigin = "http://shop:8080", CorsKey = "Cors:AllowedOrigins:0"
    };

    public DeploymentVerifierTests()
    {
        _web = new FakeWeb(_time);
        _request = _request with { FrontendInfo = _request.FrontendInfo with { Marker = "main-1.js" } };
    }

    private async Task<Dictionary<string, HealthResult>> VerifyAsync(params OtherSite[] othersBefore)
    {
        var context = new DeploymentContext(_request, _web, "v") { OtherSites = othersBefore };
        var verify = new DeploymentVerifier(_web, _time).VerifyAsync(context, _ => { }, CancellationToken.None);
        while (!verify.IsCompleted)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }
        return (await verify).ToDictionary(r => r.Id);
    }

    [Fact]
    public async Task Everything_works_also_after_a_slow_start()
    {
        _web.Server = (url, origin) => _web.Asked < 4 ? new(503) : FakeWeb.Good(url, origin);
        _request = _request with { ContentCheck = new ContentCheck("config.json", "main-1"), BackendSite = _request.BackendSite with { HostName = "api.shop" } };
        var results = await VerifyAsync();
        Assert.Equal(["backend", "frontend", "deep-link", "backend-address", "cors"], results.Keys);
        Assert.All(results.Values, r => Assert.Equal(CheckState.Passed, r.State));
        Assert.Equal("api.shop:5000", _web.Hosts[0]);
        Assert.Equal("", _web.Hosts[^2]);
    }

    [Fact]
    public async Task Other_websites_that_stopped_are_named()
    {
        OtherSite a = new("Customer A", "Started", "Started"), b = new("Customer B", "Started", "Started"), off = new("Old", "Stopped", "Started");
        _web.OtherNow = [a, b, off];
        Assert.Equal((CheckState.Passed, "2 websites, as before"), (await VerifyAsync(a, b, off))["other-sites"] is var ok ? (ok.State, ok.Detail) : default);
        _web.OtherNow = [a, b with { PoolState = "Stopped" }, off];
        var result = (await VerifyAsync(a, b, off))["other-sites"];
        Assert.Equal((CheckState.Warning, "No longer running: Customer B"), (result.State, result.Detail));
        Assert.DoesNotContain("other-sites", (await VerifyAsync(off)).Keys);
    }

    [Fact]
    public async Task A_network_problem_is_a_warning_and_not_a_failure()
    {
        _web.Network = (_, _) => new(0, Error: "No connection");
        var results = await VerifyAsync();
        Assert.All(results.Values, r => Assert.Equal(CheckState.Warning, r.State));
        Assert.Contains("port 5000", results["backend"].Help);
    }

    [Fact]
    public async Task Without_a_health_path_any_answer_below_500_counts()
    {
        _web.Server = (url, origin) => url.Contains(":5000") && origin is null ? new(404) : FakeWeb.Good(url, origin);
        _web.Network = _web.Server;
        Assert.Equal(CheckState.Passed, (await VerifyAsync())["backend"].State);
        _request = _request with { HealthPath = "/health" };
        var backend = (await VerifyAsync())["backend"];
        Assert.Equal(CheckState.Failed, backend.State);
        Assert.Contains("no address /health", backend.Help);
    }

    [Fact]
    public async Task A_crash_is_explained_once_and_dependent_tests_are_skipped()
    {
        _web.Server = (url, origin) => url.Contains(":5000") ? new(500, "<h1>HTTP Error 500.30 - ASP.NET Core app failed to start</h1>") : FakeWeb.Good(url, origin);
        _web.Events.Add("Application 'x' failed.\nException message: Login failed for user 'shop_app'.");
        var results = await VerifyAsync();
        Assert.Contains("cannot use its database", results["backend"].Help);
        Assert.Equal((CheckState.Info, CheckState.Passed), (results["cors"].State, results["frontend"].State));
    }

    [Fact]
    public async Task Wrong_pages_and_missing_permissions_are_found()
    {
        _web.Server = (url, origin) => origin is not null ? new(204, AllowOrigin: "http://other") : url.EndsWith("/check") ? new(404) : url.Contains(":8080") ? new(200, "IIS Windows Server") : new(200);
        var results = await VerifyAsync();
        Assert.Contains("Another page", results["frontend"].Detail);
        Assert.Contains("URL Rewrite", results["deep-link"].Help);
        Assert.Contains("only http://other", results["cors"].Detail);
        Assert.Contains("http://shop:8080", results["cors"].Help);
        Assert.Contains("GetSection(\"Cors:AllowedOrigins\")", results["cors"].Help);

        // Through the proxy, the Angular page is the wrong answer.
        _request = _request with { CorsOrigin = null, ProxyPath = "/api" };
        _web.Server = FakeWeb.Good;
        results = await VerifyAsync();
        Assert.DoesNotContain("cors", results.Keys);
        Assert.Equal((CheckState.Failed, "The frontend answers by itself"), (results["proxy"].State, results["proxy"].Detail));
    }

    [Theory]
    [InlineData("500.19", "Hosting Bundle")]
    [InlineData("500.31", "ASP.NET Core 10.0")]
    [InlineData("502.5", "ended right after")]
    [InlineData("503", "application pool is stopped")]
    public void Common_errors_get_a_cause(string code, string expected)
    {
        var answer = new WebAnswer(int.Parse(code[..3]), $"<h3>HTTP Error {code} - x</h3>");
        Assert.Contains(expected, HostingErrors.Explain(answer, [], _request));
    }
}

public class ProxyStepTests
{
    private sealed class Server(bool installed, bool enabled) : ITargetExecutor
    {
        public bool Enabled { get; private set; } = enabled;
        public Task<T> RunAsync<T>(TargetScript script, IReadOnlyDictionary<string, object?>? parameters = null, IProgress<string>? log = null, CancellationToken ct = default)
        {
            if (script == TargetScript.SetProxyState)
                Enabled = (bool)parameters!["Enabled"]!;
            return Task.FromResult(JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(new { Installed = installed, Enabled }))!);
        }
        public Task<IUploadedFile> UploadFileAsync(string localPath, IProgress<double>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Changes_the_whole_server_only_with_permission_and_undoes_it()
    {
        var request = Requests.Create() with { ProxyPath = "/api" };
        Task<StepCheck> CheckAsync(Server server, bool allow) =>
            new ProxyStep().CheckAsync(new DeploymentContext(request with { AllowServerProxy = allow }, server, "v"), CancellationToken.None);
        Assert.Contains("Application Request Routing", (await CheckAsync(new Server(false, false), true)).Problem);
        Assert.Contains("allow enabling", (await CheckAsync(new Server(true, false), false)).Problem);
        Assert.Equal((PlannedAction.NoChange, null), ((await CheckAsync(new Server(true, true), false)).Action, (await CheckAsync(new Server(true, true), false)).Problem));

        var off = new Server(true, false);
        Assert.Single((await CheckAsync(off, true)).Warnings!);
        var context = new DeploymentContext(request, off, "v");
        await new ProxyStep().ExecuteAsync(context, null!, CancellationToken.None);
        Assert.True(off.Enabled);
        await new ProxyStep().RollbackAsync(context, null!, CancellationToken.None);
        Assert.False(off.Enabled);
    }

    [Fact]
    public async Task The_script_reports_a_missing_module()
    {
        await using var executor = new Infrastructure.Execution.TargetExecutorFactory(new SecretMasker()).Create(TargetConnection.Local);
        Assert.SkipWhen(File.Exists(Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\IIS\Application Request Routing\requestRouter.dll")), "ARR is installed here.");
        Assert.Contains("needs the IIS module", (await new ProxyStep().CheckAsync(new DeploymentContext(Requests.Create(), executor, "v"), CancellationToken.None)).Problem);
    }
}

/// <summary>Deploys the real Angular build and the real API, lets IIS Express serve both, and opens them in a browser.</summary>
public class ConnectedDeploymentTests(LocalPowerShell shell) : IisExpressTests(shell)
{
    private static readonly string Edge = Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe");
    private Func<Task>? _whileRunning;

    /// <summary>Serves the deployed websites for as long as the real tests run.</summary>
    private sealed class ServingVerifier(ConnectedDeploymentTests owner) : IDeploymentVerifier
    {
        public async Task<IReadOnlyList<HealthResult>> VerifyAsync(DeploymentContext context, Action<HealthResult> progress, CancellationToken ct)
        {
            await using var backend = await owner.StartServerAsync("Shop-api", owner.Request.BackendSite.Port, owner.Request.Variables.ToDictionary(v => v.Name, v => v.Value));
            await using var frontend = await owner.StartServerAsync("Shop-web", owner.Request.FrontendSite.Port);
            using var probe = new WebProbe();
            var results = await new DeploymentVerifier(probe, TimeProvider.System).VerifyAsync(context, progress, ct);
            if (owner._whileRunning is not null)
                await owner._whileRunning();
            return results;
        }
    }

    protected override IDeploymentVerifier Verifier => new ServingVerifier(this);

    private async Task PrepareAsync(string build, FrontendConnection connection, params IisVariable[] variables)
    {
        var info = (await new PublishInspector().InspectFrontendAsync(build)).Info!;
        var backendUrl = $"http://localhost:{Request.BackendSite.Port}";
        var frontendUrl = $"http://localhost:{Request.FrontendSite.Port}";
        var connected = await new FrontendConnector(TimeProvider.System).ConnectAsync(build, info, connection with { BackendOrigin = backendUrl });
        Request = Request with
        {
            Frontend = connected.Package, FrontendInfo = info, FrontendDetails = connected.Details, ContentCheck = connected.Check,
            BackendUrl = backendUrl, FrontendUrl = frontendUrl, HealthPath = "/health", CorsOrigin = frontendUrl, CorsKey = "Cors:AllowedOrigins:0", CorsTestPath = "/api/message",
            Variables = [new("Cors__AllowedOrigins__0", frontendUrl), .. variables]
        };
    }

    [Theory]
    [InlineData(ApiUrlStrategy.RuntimeConfigFile)]
    [InlineData(ApiUrlStrategy.ReplaceInBundles)]
    public async Task A_browser_shows_data_from_the_backend(ApiUrlStrategy strategy)
    {
        Assert.SkipUnless(Directory.Exists(FrontendConnectorTests.Build), "Build samples/sample-web first.");
        await using var sql = await SqlExpress.OpenAsync();
        var database = sql.NewName();
        await sql.Provider.CreateDatabaseAsync(SqlExpress.Connection, database);
        await sql.Provider.RunScriptAsync(SqlExpress.Connection, database, await File.ReadAllTextAsync(Path.Combine(Repository.Root, "samples", "SampleApi", "database", "schema.sql")), _ => { });

        using var build = new TempFolder();
        // Without its settings file, the app uses the compiled address.
        foreach (var file in Directory.GetFiles(FrontendConnectorTests.Build).Where(f => strategy == ApiUrlStrategy.RuntimeConfigFile || Path.GetFileName(f) != "config.json"))
            build.Add(Path.GetFileName(file), await File.ReadAllBytesAsync(file));
        await PrepareAsync(build.Path, new FrontendConnection(strategy, "") { ApiPath = "/api", ConfigFile = "config.json", ConfigKey = "api.url", Origins = ["https://localhost:7001"] },
            new IisVariable("ConnectionStrings__DefaultConnection", sql.Provider.BuildConnectionString(SqlExpress.Connection, database)));

        var page = "";
        var caching = new Dictionary<string, string?>();
        _whileRunning = async () =>
        {
            using var client = new HttpClient();
            foreach (var name in new[] { "index.html", Request.FrontendInfo.Marker!, Request.ContentCheck!.File })
            {
                using var response = await client.GetAsync($"{Request.FrontendUrl}/{name}");
                caching[name] = response.Headers.CacheControl?.ToString();
            }
            using var missing = await client.GetAsync($"{Request.FrontendUrl}/missing.js");
            caching["missing"] = ((int)missing.StatusCode).ToString();
            page = await OpenInBrowserAsync($"{Request.FrontendUrl}/about");
        };
        var outcome = await DeployAsync();
        Assert.True(outcome.Status == DeploymentStatus.Succeeded, $"{outcome.Error}\n{string.Join("\n", outcome.Health)}");
        Assert.All(outcome.Health, h => Assert.True(h.State == CheckState.Passed, h.ToString()));
        Assert.Equal(5, outcome.Health.Count);

        Assert.Equal(("no-cache", "max-age=31536000", "no-cache", "404"),
            (caching["index.html"], caching[Request.FrontendInfo.Marker!], caching[Request.ContentCheck!.File], caching["missing"]));
        Assert.SkipUnless(File.Exists(Edge), "Edge is not installed.");
        Assert.Contains("Hello from the database", page);
        Assert.Contains("This page is loaded separately", page);
    }

    [Fact]
    public async Task A_backend_that_crashes_is_explained_and_undone_or_kept()
    {
        Assert.SkipUnless(Directory.Exists(FrontendConnectorTests.Build), "Build samples/sample-web first.");
        // .NET refuses this value while the app starts.
        await PrepareAsync(FrontendConnectorTests.Build, new FrontendConnection(ApiUrlStrategy.AlreadySet, ""), new IisVariable("Logging__LogLevel__Default", "Nonsense"));
        var outcome = await DeployAsync();
        Assert.Equal((DeploymentStatus.Failed, false), (outcome.Status, outcome.RollbackIncomplete));
        Assert.Contains("The websites do not work", outcome.Error);
        var backend = outcome.Health.Single(h => h.Id == "backend");
        Assert.Contains("crashed while it was starting", backend.Help);
        Assert.Contains("Nonsense", backend.Help);
        Assert.Equal(CheckState.Passed, outcome.Health.Single(h => h.Id == "deep-link").State);
        Assert.All((await StateAsync()).Sites, s => Assert.False(s.Exists));

        Keep = true;
        outcome = await DeployAsync();
        Assert.Equal(DeploymentStatus.NeedsAttention, outcome.Status);
        Assert.All((await StateAsync()).Sites, s => Assert.True(s.Exists));
    }

    private static async Task<string> OpenInBrowserAsync(string url)
    {
        if (!File.Exists(Edge))
            return "";
        var profile = Directory.CreateTempSubdirectory("DeployAgentEdge");
        var start = new ProcessStartInfo(Edge) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var argument in new[] { "--headless=new", "--disable-gpu", "--no-first-run", "--disable-extensions", $"--user-data-dir={profile.FullName}", "--virtual-time-budget=10000", "--dump-dom", url })
            start.ArgumentList.Add(argument);
        using var browser = Process.Start(start)!;
        try
        {
            _ = browser.StandardError.ReadToEndAsync();
            return await browser.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            if (!browser.HasExited)
                browser.Kill(entireProcessTree: true);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    profile.Delete(recursive: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(250);
                }
            }
        }
    }
}
