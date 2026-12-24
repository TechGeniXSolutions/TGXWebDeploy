using DeployAgent.Core.Databases;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Core.Validation;
using DeployAgent.Infrastructure.Execution;
using DeployAgent.Infrastructure.Publishing;
using DeployAgent.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeployAgent.Tests;

public static class Requests
{
    public static DeploymentRequest Create(int projectId = 1, string root = @"C:\Apps\Shop", string backend = "b", string frontend = "f", long bytes = 1000) => new(
        projectId, "Shop", "This computer", TargetConnection.Local, root,
        new PackageSource(backend, "", new Dictionary<string, string>()), new BackendInfo("", "Shop.dll", new Version(10, 0), false, false, bytes, null),
        new PackageSource(frontend, "", new Dictionary<string, string>()), new FrontendInfo("", [""], "/", bytes))
    {
        BackendSite = new SiteSettings("Shop-api", WebProtocol.Http, 5000),
        FrontendSite = new SiteSettings("Shop-web", WebProtocol.Http, 8080)
    };
}

public sealed class FakeVerifier : IDeploymentVerifier
{
    public IReadOnlyList<HealthResult> Results { get; set; } = [];

    public Task<IReadOnlyList<HealthResult>> VerifyAsync(DeploymentContext context, Action<HealthResult> progress, CancellationToken ct)
    {
        foreach (var result in Results)
            progress(result);
        return Task.FromResult(Results);
    }
}

public sealed class FakeStep(string id, List<string> journal) : IDeploymentStep
{
    public string Id => id;
    public string Title => $"Step {id}";
    public StepCheck Result { get; set; } = new(PlannedAction.Create, []);
    public Func<IStepReporter, CancellationToken, Task>? Work { get; set; }
    public Exception? RollbackError { get; set; }

    public Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct) => Task.FromResult(Result);

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        journal.Add($"do {id}");
        if (Work is not null)
            await Work(reporter, ct);
    }

    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        Assert.False(ct.IsCancellationRequested);
        journal.Add($"undo {id}");
        return RollbackError is null ? Task.CompletedTask : Task.FromException(RollbackError);
    }
}

public sealed class FakeExecutor : ITargetExecutor, ITargetExecutorFactory
{
    public bool Locked { get; set; }
    public PrerequisiteFacts Facts { get; set; } = Tests.Facts.Ready;

    public Task<T> RunAsync<T>(TargetScript script, IReadOnlyDictionary<string, object?>? parameters = null, IProgress<string>? log = null, CancellationToken ct = default) =>
        Task.FromResult(script switch
        {
            TargetScript.GetPrerequisites => (T)(object)Facts,
            TargetScript.AcquireDeploymentLock => System.Text.Json.JsonSerializer.Deserialize<T>($$"""{"Acquired":{{(Locked ? "false" : "true")}}}""")!,
            _ => throw new NotSupportedException(script.ToString())
        });

    public Task<IUploadedFile> UploadFileAsync(string localPath, IProgress<double>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    public ITargetExecutor Create(TargetConnection connection) => this;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class DeploymentEngineTests : IAsyncLifetime
{
    private sealed class Planner(IReadOnlyList<IDeploymentStep> steps) : IDeploymentPlanner
    {
        public IReadOnlyList<IDeploymentStep> CreateSteps(DeploymentRequest request) => steps;
    }

    private sealed class Updates : IProgress<DeploymentUpdate>
    {
        public List<DeploymentUpdate> All { get; } = [];
        public void Report(DeploymentUpdate value) { lock (All) All.Add(value); }
    }

    private readonly List<string> _journal = [];
    private readonly FakeExecutor _executor = new();
    private readonly SecretMasker _masker = new();
    private readonly Updates _updates = new();
    private readonly FakeVerifier _verifier = new();
    private Func<IReadOnlyList<HealthResult>, Task<bool>> _keep = _ => throw new InvalidOperationException("Nothing to ask");
    private readonly FakeStep _a, _b, _c;
    private TestStore _store = null!;
    private int _projectId;

    public DeploymentEngineTests() => (_a, _b, _c) = (new("a", _journal), new("b", _journal), new("c", _journal));

    public async ValueTask InitializeAsync()
    {
        _store = await TestStore.CreateAsync();
        _projectId = await _store.Projects.SaveAsync(new ProjectInput { Name = "Shop", PublicHost = "a" });
    }

    public ValueTask DisposeAsync()
    {
        _store.Dispose();
        return ValueTask.CompletedTask;
    }

    private DeploymentEngine Engine => new(new Planner([_a, _b, _c]), _executor, _store.Recorder, _verifier, _masker, TimeProvider.System, NullLogger<DeploymentEngine>.Instance);
    private Task<DeploymentOutcome> RunAsync(CancellationToken ct = default) => Engine.RunAsync(Requests.Create(_projectId), _updates, _keep, ct);

    private async Task<Deployment> SavedAsync()
    {
        await using var db = _store.Open();
        return await db.Deployments.Include(d => d.Steps.OrderBy(s => s.Order)).Include(d => d.Logs.OrderBy(l => l.Id)).SingleAsync();
    }

    [Fact]
    public async Task Websites_that_do_not_work_are_undone_or_kept_as_the_user_decides()
    {
        _masker.Register("t0psecret");
        _verifier.Results = [new("backend", "The backend answers", CheckState.Failed, "Status 500", "Password=t0psecret"), new("frontend", "The frontend opens", CheckState.Warning, "slow")];
        _keep = results => Task.FromResult(!results[0].Help!.Contains("t0psecret") && _journal.Count > 5);
        var undone = await RunAsync();
        Assert.Equal((DeploymentStatus.Failed, null), (undone.Status, undone.FailedStep));
        Assert.Contains("The backend answers: Status 500", undone.Error);
        Assert.Equal(["do a", "do b", "do c", "undo c", "undo b", "undo a"], _journal);
        Assert.DoesNotContain(_updates.All, u => u.Health?.Help?.Contains("t0psecret") == true || u.Log?.Message.Contains("t0psecret") == true);

        var kept = await RunAsync();
        Assert.Equal((DeploymentStatus.NeedsAttention, 9), (kept.Status, _journal.Count));
        await using (var db = _store.Open())
            Assert.Equal([DeploymentStatus.Failed, DeploymentStatus.NeedsAttention], await db.Deployments.OrderBy(d => d.Id).Select(d => d.Status).ToListAsync());

        // Cancelling while the question is open undoes everything.
        using var cancel = new CancellationTokenSource();
        _keep = _ => { cancel.Cancel(); return new TaskCompletionSource<bool>().Task; };
        Assert.Equal((DeploymentStatus.Cancelled, false), await RunAsync(cancel.Token) is var o ? (o.Status, o.RollbackIncomplete) : default);

        // A warning alone is no reason to ask.
        _verifier.Results = [_verifier.Results[1]];
        Assert.Equal(DeploymentStatus.Succeeded, (await RunAsync()).Status);
    }

    [Fact]
    public async Task Runs_steps_in_order_skips_what_is_done_and_records_it()
    {
        _a.Work = async (reporter, _) => { reporter.Progress(0.5); reporter.Log("half"); await reporter.SaveUndoStateAsync("undo-a"); };
        _b.Result = new StepCheck(PlannedAction.NoChange, [], ["careful"]);
        var outcome = await RunAsync();

        Assert.Equal(DeploymentStatus.Succeeded, outcome.Status);
        Assert.Equal(["do a", "do c"], _journal);
        var saved = await SavedAsync();
        Assert.Equal((DeploymentStatus.Succeeded, outcome.Version), (saved.Status, saved.Version));
        Assert.NotNull(saved.EndedUtc);
        Assert.Equal([StepStatus.Succeeded, StepStatus.Skipped, StepStatus.Succeeded], saved.Steps.Select(s => s.Status));
        Assert.Equal("undo-a", saved.Steps[0].UndoState);
        // Warnings come from the check, which happens before the first change.
        Assert.Equal(["careful", "half"], saved.Logs.Select(l => l.Message).Where(m => m is "half" or "careful"));
        Assert.Contains(_updates.All, u => u is { StepId: "a", Progress: 0.5 });
        Assert.Matches(@"^\d{8}-\d{6}$", outcome.Version);
    }

    [Fact]
    public async Task A_failure_undoes_started_steps_in_reverse_and_hides_secrets()
    {
        _masker.Register("t0psecret");
        _c.Work = (_, _) => throw new InvalidOperationException("login t0psecret failed");
        var outcome = await RunAsync();

        Assert.Equal(["do a", "do b", "do c", "undo c", "undo b", "undo a"], _journal);
        Assert.Equal((DeploymentStatus.Failed, "Step c", false), (outcome.Status, outcome.FailedStep, outcome.RollbackIncomplete));
        var saved = await SavedAsync();
        Assert.Equal(DeploymentStatus.Failed, saved.Status);
        Assert.Equal([StepStatus.RolledBack, StepStatus.RolledBack, StepStatus.Failed], saved.Steps.Select(s => s.Status));
        Assert.All([outcome.Error!, saved.Steps[2].Error!, .. saved.Logs.Select(l => l.Message)], text => Assert.DoesNotContain("t0psecret", text));
    }

    [Fact]
    public async Task Changes_that_stay_are_reported()
    {
        _a.Work = (reporter, _) => { reporter.KeepsChange("the schema stays"); return Task.CompletedTask; };
        _b.Work = (_, _) => throw new DeploymentException("no");
        Assert.Equal(["the schema stays"], (await RunAsync()).KeptChanges);
        Assert.Contains((await SavedAsync()).Logs, l => l is { Level: DeploymentLogLevel.Warning, Message: "the schema stays" });
    }

    [Fact]
    public void Schema_changes_come_right_before_the_switch()
    {
        var planner = new DeploymentPlanner(null!, new MemoryResources(), new FakeDatabases(), null!);
        var database = new DatabaseRequest(DatabaseMode.UseExisting, "Shop", new DatabaseConnection("db")) { Schema = SchemaMode.SqlScript, RuntimeAuthentication = RuntimeAuthentication.Windows };
        Assert.Equal(["server", "database-server", "folders", "copy-backend", "copy-frontend", "firewall", "database-backup", "database-schema",
            "application-pool", "database-access", "database-connection", "websites"],
            planner.CreateSteps(Requests.Create() with { OpenFirewall = true, Database = database }).Select(s => s.Id));
        Assert.DoesNotContain(planner.CreateSteps(Requests.Create()), s => s.Id.StartsWith("database"));
    }

    [Fact]
    public async Task A_failed_undo_does_not_stop_the_others()
    {
        _c.Work = (_, _) => throw new DeploymentException("no");
        _b.RollbackError = new InvalidOperationException("stuck");
        var outcome = await RunAsync();
        Assert.True(outcome.RollbackIncomplete);
        Assert.Equal("undo a", _journal[^1]);
        Assert.Equal([StepStatus.RolledBack, StepStatus.RollbackFailed, StepStatus.Failed], (await SavedAsync()).Steps.Select(s => s.Status));
    }

    [Fact]
    public async Task Cancelling_undoes_the_running_step_too()
    {
        using var cancel = new CancellationTokenSource();
        _b.Work = (_, ct) => { cancel.Cancel(); return Task.Delay(Timeout.Infinite, ct); };
        var outcome = await RunAsync(cancel.Token);
        Assert.Equal(DeploymentStatus.Cancelled, outcome.Status);
        Assert.Equal(["do a", "do b", "undo b", "undo a"], _journal);
        Assert.Equal((DeploymentStatus.Cancelled, StepStatus.Pending), ((await SavedAsync()).Status, (await SavedAsync()).Steps[2].Status));
    }

    [Fact]
    public async Task A_step_with_a_problem_or_a_locked_server_changes_nothing()
    {
        _a.Result = new StepCheck(PlannedAction.Create, [], Problem: "blocked");
        Assert.Equal("blocked", (await RunAsync()).Error);
        _executor.Locked = true;
        Assert.Contains("Another deployment", (await RunAsync()).Error);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task The_preview_changes_and_records_nothing()
    {
        _b.Result = new StepCheck(PlannedAction.NoChange, ["same"]);
        var plan = await Engine.PreviewAsync(Requests.Create(_projectId));
        Assert.Equal([PlannedAction.Create, PlannedAction.NoChange, PlannedAction.Create], plan.Select(s => s.Check.Action));
        Assert.Empty(_journal);
        _a.Result = new StepCheck(PlannedAction.NoChange, [], Problem: "blocked");
        Assert.Single(await Engine.PreviewAsync(Requests.Create(_projectId)));
        Assert.Empty(await _store.Deployments.ListAsync(_projectId));
    }

    [Fact]
    public async Task A_run_that_was_cut_off_is_marked_at_the_next_start()
    {
        await _store.Recorder.StartAsync(Requests.Create(_projectId), "20260101-000000", [_a]);
        Assert.Equal(1, await _store.Recorder.MarkInterruptedAsync());
        Assert.Equal(0, await _store.Recorder.MarkInterruptedAsync());
        Assert.Equal(DeploymentStatus.Interrupted, (await SavedAsync()).Status);
        // Releases may exist, so the folder is fixed from now on.
        Assert.True((await _store.Projects.GetInputAsync(_projectId))!.IsDeployed);
    }

    [Fact]
    public async Task A_failed_first_deployment_does_not_fix_the_folder()
    {
        _a.Work = (_, _) => throw new DeploymentException("no");
        await RunAsync();
        var input = (await _store.Projects.GetInputAsync(_projectId))!;
        Assert.False(input.IsDeployed);
        await _store.Projects.SaveAsync(input with { InstallRoot = @"D:\Sites\Shop", BackendSource = @"C:\pub" });
        input = (await _store.Projects.GetInputAsync(_projectId))!;
        Assert.Equal((@"D:\Sites\Shop", @"C:\pub"), (input.InstallRoot, input.BackendSource));

        _a.Work = null;
        await RunAsync();
        await _store.Projects.SaveAsync(input with { InstallRoot = @"D:\Elsewhere" });
        Assert.Equal(@"D:\Sites\Shop", (await _store.Projects.GetInputAsync(_projectId))!.InstallRoot);
    }
}

public class DeploymentStepTests
{
    private static async Task<StepCheck> CheckServerAsync(PrerequisiteFacts facts, long bytes = 1000)
    {
        var executor = new FakeExecutor { Facts = facts };
        return await new ServerAccessStep().CheckAsync(new DeploymentContext(Requests.Create(bytes: bytes), executor, "v"), CancellationToken.None);
    }

    [Fact]
    public async Task The_server_check_blocks_on_missing_rights_space_and_modules()
    {
        var ready = await CheckServerAsync(Facts.Ready);
        Assert.Null(ready.Problem);
        Assert.Empty(ready.Warnings!);
        Assert.Contains("Administrator", (await CheckServerAsync(Facts.Ready with { Server = Facts.Ready.Server with { IsAdministrator = false } })).Problem);
        Assert.Contains("disk space", (await CheckServerAsync(Facts.Ready with { FreeBytes = 6L << 30 }, bytes: 2L << 30)).Problem);
        Assert.StartsWith("IIS:", (await CheckServerAsync(Facts.NoIis)).Problem);
        Assert.Contains("10.0 is missing", (await CheckServerAsync(Facts.Ready with { AspNetCoreRuntimes = ["9.0.1"] })).Problem);
        // The deployed frontend's web.config uses it, and without the module IIS refuses the whole file.
        Assert.Contains("URL Rewrite", (await CheckServerAsync(Facts.Ready with { UrlRewriteVersion = null })).Problem);
    }

    [Theory]
    [InlineData(@"C:\inetpub\DeployAgent\Shop", true)]
    [InlineData(@"D:\Sites", true)]
    [InlineData(@"C:\", false)]
    [InlineData(@"C:\Windows", false)]
    [InlineData(@"c:\windows\Temp", false)]
    [InlineData(@"C:\inetpub", false)]
    [InlineData(@"C:\Sites\..\Windows", false)]
    [InlineData(@"C:\Sites\", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData(@"Sites\Shop", false)]
    [InlineData(@"C:\Sites\a*b", false)]
    public void Install_folders(string path, bool valid) => Assert.Equal(!valid, ProjectInputValidator
        .Validate(new ProjectInput { Name = "Shop", PublicHost = "web01", InstallRoot = path }, []).Any(i => i.Field == nameof(ProjectInput.InstallRoot)));
}

/// <summary>Real files and real Windows PowerShell, in a temporary install folder.</summary>
public class LocalDeploymentTests(LocalPowerShell shell) : IClassFixture<LocalPowerShell>
{
    private sealed class CopyOnlyPlanner(IPackageBuilder packages) : IDeploymentPlanner
    {
        public IDeploymentStep? Last { get; set; }

        // Only the copying, which works without administrator rights and IIS.
        public IReadOnlyList<IDeploymentStep> CreateSteps(DeploymentRequest request) =>
            [.. new DeploymentPlanner(packages, new MemoryResources(), new FakeDatabases(), new DeployAgent.Infrastructure.SqlServer.MigrationBundleRunner()).CreateSteps(request).Where(s => s.Id.StartsWith("copy-")), .. Last is null ? Array.Empty<IDeploymentStep>() : [Last]];
    }

    private sealed class NoProgress : IProgress<DeploymentUpdate>
    {
        public void Report(DeploymentUpdate value) { }
    }

    [Fact]
    public async Task Copies_both_apps_and_a_later_failure_leaves_the_earlier_release_alone()
    {
        using var store = await TestStore.CreateAsync();
        using var target = new TempFolder();
        using var backend = new TempFolder().Add("app/Shop.dll", "dll").Add("app/wwwroot/a b.txt", "x").Add("ignored.txt");
        using var frontend = new TempFolder().Add("index.html", "<html>");
        var id = await store.Projects.SaveAsync(new ProjectInput { Name = "Shop", PublicHost = "a" });
        var request = Requests.Create(id, target.Path) with
        {
            Backend = new PackageSource(backend.Path, "app", new Dictionary<string, string> { ["web.config"] = "<x />" }),
            Frontend = new PackageSource(frontend.Zip(), "", new Dictionary<string, string>())
        };
        var planner = new CopyOnlyPlanner(new PackageBuilder(store.Folder));
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var engine = new DeploymentEngine(planner, new TargetExecutorFactory(new SecretMasker()), store.Recorder, new FakeVerifier(), new SecretMasker(), time, NullLogger<DeploymentEngine>.Instance);

        var plan = await engine.PreviewAsync(request);
        Assert.Contains(plan[0].Check.Details, d => d.Contains("web.config is added"));
        Assert.Empty(Directory.GetFileSystemEntries(target.Path));

        var first = await engine.RunAsync(request, new NoProgress(), _ => Task.FromResult(false));
        Assert.Equal((null, "20260102-030405"), (first.Error, first.Version));
        var release = Path.Combine(target.Path, "backend", "releases", first.Version);
        Assert.Equal(["Shop.dll", "web.config", @"wwwroot\a b.txt"], Directory.GetFiles(release, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(release, f)).Order());
        Assert.True(File.Exists(Path.Combine(target.Path, "frontend", "releases", first.Version, "index.html")));

        // The same second again: the folder exists and must not be touched.
        Assert.Contains("already exists", (await engine.RunAsync(request, new NoProgress(), _ => Task.FromResult(false))).Error);

        time.Advance(TimeSpan.FromMinutes(1));
        planner.Last = new FakeStep("last", []) { Work = (_, _) => throw new DeploymentException("forced") };
        var second = await engine.RunAsync(request, new NoProgress(), _ => Task.FromResult(false));
        Assert.Equal((DeploymentStatus.Failed, false), (second.Status, second.RollbackIncomplete));
        foreach (var part in new[] { "backend", "frontend" })
            Assert.Equal([first.Version], Directory.GetDirectories(Path.Combine(target.Path, part, "releases")).Select(d => Path.GetFileName(d)!));
        Assert.Empty(Directory.GetFiles(Path.Combine(store.Folder.Root, "packages")));
    }

    [Fact]
    public async Task Only_one_session_can_hold_the_deployment_lock()
    {
        var factory = new TargetExecutorFactory(new SecretMasker());
        await using var second = factory.Create(TargetConnection.Local);
        await using (var first = factory.Create(TargetConnection.Local))
        {
            Assert.True((await first.RunAsync<Dictionary<string, bool>>(TargetScript.AcquireDeploymentLock))["Acquired"]);
            Assert.False((await second.RunAsync<Dictionary<string, bool>>(TargetScript.AcquireDeploymentLock))["Acquired"]);
        }
        // Closing the first session is enough to free the lock.
        Assert.True((await second.RunAsync<Dictionary<string, bool>>(TargetScript.AcquireDeploymentLock))["Acquired"]);
    }

    [Fact]
    public async Task Removing_a_release_keeps_linked_folders_and_refuses_other_paths()
    {
        using var root = new TempFolder();
        root.Add("shared/upload.txt", "keep").Add(@"backend\releases\20260102-030405\sub\a.txt", "a");
        var release = Path.Combine(root.Path, "backend", "releases", "20260102-030405");
        File.SetAttributes(Path.Combine(release, "sub", "a.txt"), FileAttributes.ReadOnly);
        using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            $"/c mklink /J \"{Path.Combine(release, "uploads")}\" \"{Path.Combine(root.Path, "shared")}\"") { CreateNoWindow = true })!)
            await link.WaitForExitAsync();
        Assert.True(File.Exists(Path.Combine(release, "uploads", "upload.txt")));

        foreach (var path in new[] { root.Path, Path.Combine(root.Path, "shared"), release + @"\..\..\..\shared", Path.GetDirectoryName(release)! })
            await Assert.ThrowsAsync<TargetException>(() => shell.Executor.RunAsync<object>(TargetScript.RemoveRelease, new Dictionary<string, object?> { ["Path"] = path }));

        await shell.Executor.RunAsync<object>(TargetScript.RemoveRelease, new Dictionary<string, object?> { ["Path"] = release });
        Assert.False(Directory.Exists(release));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(root.Path, "shared", "upload.txt")));
    }

    [Fact]
    public async Task The_target_also_refuses_unsafe_packages()
    {
        using var root = new TempFolder();
        var zip = Path.Combine(root.Path, "evil.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
            archive.CreateEntry("../../evil.txt");
        var error = await Assert.ThrowsAsync<TargetException>(() => shell.Executor.RunAsync<object>(TargetScript.ExtractPackage,
            new Dictionary<string, object?> { ["Package"] = zip, ["Path"] = Path.Combine(root.Path, "backend", "releases", "20260102-030405") }));
        Assert.Contains("unsafe name", error.Message);
        Assert.Empty(Directory.GetFiles(root.Path, "evil.txt", SearchOption.AllDirectories));
    }
}
