using DeployAgent.App.Services;
using DeployAgent.App.ViewModels;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using DeployAgent.Core.Databases;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Core.Validation;

namespace DeployAgent.Tests;

public sealed class FakeProjects : IProjectRepository
{
    public List<ProjectInput> Items { get; } = [];
    public Func<IEnumerable<string?>> References { get; set; } = () => [];
    public bool FailAsDuplicate { get; set; }

    public Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ProjectSummary>>(
            [.. Items.Select(p => new ProjectSummary(p.Id!.Value, p.Name, p.TargetKind, p.ServerId, "", "", "", null, null))]);

    public Task<ProjectInput?> GetInputAsync(int id, CancellationToken ct = default) =>
        Task.FromResult(Items.SingleOrDefault(p => p.Id == id));

    public Task<IReadOnlyCollection<string>> ListSecretReferencesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyCollection<string>>([.. References().Concat(Items.SelectMany(p => p.Settings).Select(s => s.SecretReference))
            .Concat(Items.SelectMany(p => new[] { p.Database.AdminCredentialReference, p.Database.RuntimeCredentialReference })).OfType<string>()]);

    public Task<int> SaveAsync(ProjectInput input, CancellationToken ct = default)
    {
        if (FailAsDuplicate)
            throw new DuplicateProjectNameException(input.Name);
        var id = input.Id ?? Items.Count + 1;
        Items.RemoveAll(p => p.Id == id);
        Items.Add(input with { Id = id });
        return Task.FromResult(id);
    }

    public Task DeleteAsync(int id, CancellationToken ct = default)
    {
        Items.RemoveAll(p => p.Id == id);
        return Task.CompletedTask;
    }
}

public sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

public sealed class FakeDatabases : IDatabaseProvider
{
    public List<DatabaseConnection> Connections { get; } = [];
    public DatabaseException? Error { get; set; }
    public DatabaseServerInfo Server { get; set; } = new("DB01", "DB01", "16.0, Express", false, true, true, @"C:\Backup");

    public Task<DatabaseServerInfo> GetServerAsync(DatabaseConnection connection, CancellationToken ct = default)
    {
        Connections.Add(connection);
        return Error is null ? Task.FromResult(Server) : Task.FromException<DatabaseServerInfo>(Error);
    }

    public Task<IReadOnlyList<string>> ListDatabasesAsync(DatabaseConnection connection, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(["Old", "Shop"]);
    public string BuildConnectionString(DatabaseConnection connection, string database) => $"Server={connection.Server};Database={database};{(connection.Login is { } l ? $"User={l.UserName};Password={l.Password}" : "Windows")}";
    public Task<bool> DatabaseExistsAsync(DatabaseConnection connection, string database, CancellationToken ct = default) => throw new NotSupportedException();
    public Task CreateDatabaseAsync(DatabaseConnection connection, string database, CancellationToken ct = default) => throw new NotSupportedException();
    public Task DropDatabaseAsync(DatabaseConnection connection, string database, CancellationToken ct = default) => throw new NotSupportedException();
    public Task BackupAsync(DatabaseConnection connection, string database, string path, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RestoreAsync(DatabaseConnection connection, string database, string path, bool overwrite, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RunScriptAsync(DatabaseConnection connection, string database, string script, Action<string> log, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> LoginExistsAsync(DatabaseConnection connection, string login, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> CanSignInAsync(DatabaseConnection connection, DatabaseLogin login, CancellationToken ct = default) => throw new NotSupportedException();
    public Task CreateLoginAsync(DatabaseConnection connection, string login, string? password, CancellationToken ct = default) => throw new NotSupportedException();
    public Task DropLoginAsync(DatabaseConnection connection, string login, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<string> ChangePasswordAsync(DatabaseConnection connection, string login, string password, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RestorePasswordAsync(DatabaseConnection connection, string login, string token, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<AccessChange> GrantAsync(DatabaseConnection connection, string database, string login, bool allowSchemaChanges, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RevokeAsync(DatabaseConnection connection, string database, AccessChange change, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> FindMissingRightsAsync(DatabaseConnection connection, string database, string login, CancellationToken ct = default) => throw new NotSupportedException();
}

public sealed class FakeInspector : IPublishInspector
{
    public PublishReport<BackendInfo> Backend { get; set; } = new(new BackendInfo("", "Shop.dll", new Version(10, 0), false, false, 1000, null), []);
    public PublishReport<FrontendInfo> Frontend { get; set; } = new(new FrontendInfo("browser", ["browser", ""], "/", 1000)
    {
        Clues = new FrontendClues([new ConfigFile("config.json", [new ConfigValue("api.url", "https://localhost:7001/api", true), new ConfigValue("title", "Shop", false)])], [], null)
    }, []);
    public List<string> Paths { get; } = [];
    public string? LastRoot { get; private set; }

    public Task<PublishReport<BackendInfo>> InspectBackendAsync(string path, CancellationToken ct = default)
    {
        lock (Paths) Paths.Add(path);
        return Task.FromResult(Backend);
    }

    public Task<PublishReport<FrontendInfo>> InspectFrontendAsync(string path, string? root = null, CancellationToken ct = default)
    {
        lock (Paths) Paths.Add(path);
        LastRoot = root;
        return Task.FromResult(root is null || Frontend.Info is null ? Frontend : Frontend with { Info = Frontend.Info with { Root = root } });
    }
}

public sealed class FakeConnector : IFrontendConnector
{
    public List<FrontendConnection> Connections { get; } = [];
    public string? Error { get; set; }

    public Task<ConnectedFrontend> ConnectAsync(string path, FrontendInfo info, FrontendConnection connection, CancellationToken ct = default)
    {
        Connections.Add(connection);
        return Error is null ? Task.FromResult(new ConnectedFrontend(new PackageSource(path, info.Root, new Dictionary<string, string>()), ["changed"], new ContentCheck("config.json", connection.ApiUrl)))
            : Task.FromException<ConnectedFrontend>(new DeploymentException(Error));
    }
}

public sealed class FakeEngine : IDeploymentEngine
{
    public List<DeploymentRequest> Previews { get; } = [];
    public List<DeploymentRequest> Runs { get; } = [];
    public StepCheck Check { get; set; } = new(PlannedAction.Create, ["New folder"], ["careful"]);
    public Exception? PreviewError { get; set; }
    public DeploymentStatus Status { get; set; } = DeploymentStatus.Succeeded;
    public Func<CancellationToken, Task>? Work { get; set; }
    public IReadOnlyList<HealthResult> Health { get; set; } = [];

    public Task<IReadOnlyList<PlannedStep>> PreviewAsync(DeploymentRequest request, CancellationToken ct = default)
    {
        Previews.Add(request);
        return PreviewError is null ? Task.FromResult<IReadOnlyList<PlannedStep>>([new("copy-backend", "Copy", Check)])
            : Task.FromException<IReadOnlyList<PlannedStep>>(PreviewError);
    }

    public async Task<DeploymentOutcome> RunAsync(DeploymentRequest request, IProgress<DeploymentUpdate> progress,
        Func<IReadOnlyList<HealthResult>, Task<bool>> keepDespiteProblems, CancellationToken ct = default)
    {
        Runs.Add(request);
        progress.Report(new DeploymentUpdate("copy-backend", StepStatus.Running));
        progress.Report(new DeploymentUpdate("copy-backend", Progress: 0.5));
        progress.Report(new DeploymentUpdate(null, Log: new DeploymentLogEntry(DateTime.UtcNow, DeploymentLogLevel.Information, "copying")));
        if (Work is not null)
            await Work(ct);
        var status = ct.IsCancellationRequested ? DeploymentStatus.Cancelled : Status;
        if (Health.Count > 0)
        {
            foreach (var result in Health)
                progress.Report(new DeploymentUpdate(null, Health: result));
            if (Health.Any(h => h.State == CheckState.Failed))
                status = await keepDespiteProblems(Health).WaitAsync(ct) ? DeploymentStatus.NeedsAttention : DeploymentStatus.Failed;
        }
        progress.Report(new DeploymentUpdate("copy-backend", status == DeploymentStatus.Succeeded ? StepStatus.Succeeded : StepStatus.RolledBack));
        return new DeploymentOutcome(1, "20260102-030405", status, status == DeploymentStatus.Failed ? "Copy" : null, status == DeploymentStatus.Failed ? "disk full" : null) { Health = Health };
    }
}

public class ViewModelTests
{
    private sealed class FakeDialogs : IDialogService
    {
        public bool Answer { get; set; }
        public int Questions { get; private set; }
        public int Errors { get; private set; }
        public Task<bool> ConfirmAsync(string title, string question) { Questions++; return Task.FromResult(Answer); }
        public Task ShowErrorAsync(string title, string message) { Errors++; return Task.CompletedTask; }
    }

    private sealed class FakeDeployments : IDeploymentRepository
    {
        public Task<IReadOnlyList<DeploymentSummary>> ListAsync(int projectId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DeploymentSummary>>([]);
    }

    private sealed class FakeServerEditor : IServerEditor
    {
        public Func<int?> Result { get; set; } = () => null;
        public List<int?> Opened { get; } = [];

        public Task<int?> OpenAsync(int? serverId)
        {
            Opened.Add(serverId);
            return Task.FromResult(Result());
        }
    }

    private sealed class BrokenPage : PageViewModel
    {
        public override string Title => "";
        public override Task OnNavigatedToAsync(object? parameter) => throw new InvalidOperationException();
    }

    private sealed class FakePackages : IPackageBuilder
    {
        public Task<IPackage> BuildAsync(PackageSource source, CancellationToken ct = default) => throw new NotSupportedException();
        public void RemoveLeftovers() { }
    }

    /// <summary>Stands in for the wizard window: "User" acts on the open wizard.</summary>
    private sealed class FakeWizard(IServiceProvider services) : IProjectWizard
    {
        public Func<ProjectWizardViewModel, Task> User { get; set; } = w => w.CancelCommand.ExecuteAsync(null);
        public int CloseCount { get; private set; }

        public async Task<bool> OpenAsync(int? projectId, bool deployOnly = false)
        {
            var wizard = services.GetRequiredService<ProjectWizardViewModel>();
            wizard.CloseRequested += (_, _) => CloseCount++;
            await wizard.LoadAsync(projectId, deployOnly);
            await User(wizard);
            return wizard.IsSaved;
        }
    }

    private sealed class Fixture
    {
        public FakeDialogs Dialogs { get; } = new();
        public FakeProjects Projects { get; } = new();
        public FakeServerStore Servers { get; } = new();
        public FakeServerEditor ServerEditor { get; } = new();
        public FakeServers Checks { get; } = new();
        public FakeInspector Inspector { get; } = new();
        public FakeEngine Engine { get; } = new();
        public FakeDatabases Databases { get; } = new();
        public FakeConnector Connector { get; } = new();
        public FakeWizard Wizard { get; }
        public INavigationService Navigation { get; }
        public ShellViewModel Shell { get; }

        public Fixture()
        {
            var services = new ServiceCollection().AddLogging()
                .AddSingleton<IDialogService>(Dialogs)
                .AddSingleton<IProjectRepository>(Projects)
                .AddSingleton<IServerRepository>(Servers)
                .AddSingleton<IServerEditor>(ServerEditor)
                .AddSingleton<IServerService>(Checks)
                .AddSingleton<IPublishInspector>(Inspector)
                .AddSingleton<IDeploymentEngine>(Engine)
                .AddSingleton<IDeploymentPlanner, DeploymentPlanner>()
                .AddSingleton<IPackageBuilder, FakePackages>()
                .AddSingleton<IDatabaseProvider>(Databases)
                .AddSingleton<IFrontendConnector>(Connector)
                .AddSingleton<IMigrationBundleRunner, DeployAgent.Infrastructure.SqlServer.MigrationBundleRunner>()
                .AddTransient<DatabaseFormViewModel>()
                .AddSingleton<IManagedResourceStore, MemoryResources>()
                .AddSingleton<IDeploymentRepository, FakeDeployments>()
                .AddSingleton<IUiDispatcher, InlineDispatcher>()
                .AddSingleton(new InMemoryLogSink(new SecretMasker()))
                .AddSingleton(TimeProvider.System)
                .AddSingleton<IServerProbe, FakeProbe>()
                .AddSingleton<StatusMonitor>()
                .AddSingleton<ISecretStore, MemorySecrets>()
                .AddSingleton<ISecretMasker, SecretMasker>()
                .AddSingleton<CredentialVault>()
                .AddSingleton<ConnectionResolver>()
                .AddSingleton<NotificationCenter>()
                .AddSingleton<INotifier>(s => s.GetRequiredService<NotificationCenter>())
                .AddSingleton<StatusViewModel>()
                .AddSingleton<IFilePicker, FilePicker>()
                .AddSingleton<ILinkOpener, LinkOpener>()
                .AddSingleton<ITextFileWriter, TextFileWriter>()
                .AddSingleton<IProjectWizard, FakeWizard>()
                .AddSingleton<INavigationService, NavigationService>()
                .AddSingleton<ShellViewModel>()
                .AddSingleton<LogViewModel>()
                .AddTransient<HomeViewModel>()
                .AddTransient<ProjectsViewModel>()
                .AddTransient<ServersViewModel>()
                .AddTransient<ServerViewModel>()
                .AddTransient<HistoryViewModel>()
                .AddTransient<BrokenPage>()
                .AddTransient<ProjectWizardViewModel>()
                .AddTransient<ProjectFormViewModel>()
                .AddTransient<FilesViewModel>()
                .AddTransient<ReviewViewModel>()
                .AddTransient<DeployViewModel>()
                .BuildServiceProvider();
            Wizard = (FakeWizard)services.GetRequiredService<IProjectWizard>();
            Navigation = services.GetRequiredService<INavigationService>();
            Shell = services.GetRequiredService<ShellViewModel>();
        }

        public T Page<T>() => Assert.IsType<T>(Shell.CurrentPage);

        /// <summary>Opens the wizard and leaves it open.</summary>
        public async Task<ProjectWizardViewModel> OpenAsync(int? projectId = null, bool deployOnly = false)
        {
            ProjectWizardViewModel? wizard = null;
            Wizard.User = w => { wizard = w; return Task.CompletedTask; };
            await Wizard.OpenAsync(projectId, deployOnly);
            return wizard!;
        }

        public void AddProject(int id = 1) => Projects.Items.Add(new ProjectInput
        {
            Id = id, Name = "Shop", PublicHost = "server01", InstallRoot = @"D:\Sites\Shop", BackendSource = @"C:\old\api", FrontendSource = @"C:\old\web",
            Connection = new ConnectionInput { Strategy = ApiUrlStrategy.AlreadySet }
        });
    }

    private static Task NextAsync(ProjectWizardViewModel wizard)
    {
        Assert.Equal("", wizard.BlockedReason);
        return wizard.NextCommand.ExecuteAsync(null);
    }

    private static async Task ChooseFilesAsync(ProjectWizardViewModel wizard)
    {
        (wizard.Files.Backend.Path, wizard.Files.Frontend.Path) = (@"C:\new\api", @"""C:\new\web""");
        await Task.WhenAll(wizard.Files.Backend.Checked, wizard.Files.Frontend.Checked);
    }

    // ---- Wizard ----

    [Fact]
    public async Task The_wizard_leads_from_details_to_a_finished_deployment()
    {
        var f = new Fixture();
        var w = await f.OpenAsync();
        Assert.Equal("New project", w.Title);
        Assert.Contains("Project name", w.BlockedReason);
        Assert.Null(w.Form.Messages["Name"]);
        Assert.False(w.NextCommand.CanExecute(null));
        w.Form.Name = "Shop";

        await NextAsync(w);
        Assert.Equal(WizardStep.Server, w.Step);
        Assert.Equal(6, Assert.IsType<ServerStepContent>(w.Content).Server.Results.Count);

        await NextAsync(w);
        Assert.Contains("backend files", w.BlockedReason);
        await ChooseFilesAsync(w);
        Assert.Equal("Shop.dll · needs ASP.NET Core 10.0 · 1 KB", w.Files.Backend.Summary);

        await NextAsync(w);
        Assert.Equal(WizardStep.Database, w.Step);
        await NextAsync(w);
        Assert.Contains("Public host", w.BlockedReason);
        Assert.False(w.SaveCommand.CanExecute(null));
        w.Form.PublicHost = "server01";
        Assert.True(w.SaveCommand.CanExecute(null));

        await NextAsync(w);
        Assert.Equal(WizardStep.Connection, w.Step);
        Assert.Equal(("config.json", "/api"), (w.Form.Connection.SelectedConfig!.File, w.Form.Connection.ApiPath));
        Assert.Equal("The frontend will call http://server01:5000/api", w.Form.Connection.Result);
        await NextAsync(w);
        Assert.Equal(WizardStep.Settings, w.Step);
        await NextAsync(w);
        Assert.Equal("_Deploy now", w.NextText);
        var item = Assert.Single(w.Review.Items);
        Assert.Equal(("Create", CheckState.Warning), (item.Action, item.State));
        Assert.Empty(f.Projects.Items);
        Assert.Empty(f.Engine.Runs);

        await NextAsync(w);
        var request = Assert.Single(f.Engine.Runs);
        Assert.Equal((1, "Shop", @"C:\inetpub\DeployAgent\Shop", @"C:\new\api", @"C:\new\web", "browser"),
            (request.ProjectId, request.ProjectName, request.InstallRoot, request.Backend.Path, request.Frontend.Path, request.Frontend.Root));
        Assert.Equal((new SiteSettings("Shop-api", WebProtocol.Http, 5000), new SiteSettings("Shop-web", WebProtocol.Http, 8080), true),
            (request.BackendSite, request.FrontendSite, request.OpenFirewall));
        Assert.Equal([new("ASPNETCORE_ENVIRONMENT", "Production"), new("Cors__AllowedOrigins__0", "http://server01:8080")], request.Variables);
        Assert.Equal(("http://server01:8080", new ContentCheck("config.json", "http://server01:5000/api")), (request.CorsOrigin, request.ContentCheck));
        Assert.True(w.Deploy.Result!.IsConnected);
        Assert.Equal((true, "http://server01:8080"), (w.Deploy.IsDeployed, w.Deploy.FrontendUrl));
        Assert.Equal((false, "Close", true), (w.ShowsNext, w.CancelText, w.IsSaved));
        Assert.Contains("copying", w.Deploy.LogText);
        Assert.Equal(@"""C:\new\web""", Assert.Single(f.Projects.Items).FrontendSource);
        Assert.Equal(StatusViewModel.NoDeployment, f.Shell.Status.DeploymentText);
        Assert.Contains(f.Shell.Status.Checks, c => c is { Name: "Deploy · Copy the backend files", Detail: "Done" });

        await w.CancelCommand.ExecuteAsync(null);
        Assert.Equal((1, 0), (f.Wizard.CloseCount, f.Dialogs.Questions));
    }

    [Fact]
    public async Task Deploying_a_saved_project_starts_with_its_last_files()
    {
        var f = new Fixture();
        f.AddProject();
        var w = await f.OpenAsync(1, deployOnly: true);
        Assert.Equal("Deploy Shop", w.Title);
        Assert.Equal([WizardStep.Files, WizardStep.Review, WizardStep.Deploy], w.Steps.Select(s => s.Step));
        Assert.Equal(@"C:\old\api", w.Files.Backend.Path);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        await NextAsync(w);
        Assert.Equal(@"D:\Sites\Shop", Assert.Single(f.Engine.Runs).InstallRoot);
    }

    [Fact]
    public async Task Files_are_checked_again_before_the_review()
    {
        var f = new Fixture();
        f.AddProject();
        var w = await f.OpenAsync(1, deployOnly: true);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        f.Inspector.Backend = new(null, [new PublishIssue(IssueSeverity.Error, "gone")]);
        await NextAsync(w);
        Assert.Equal(WizardStep.Files, w.Step);
        Assert.Equal("gone", Assert.Single(w.Files.Backend.Issues).Message);
        Assert.Contains("fix the problem", w.BlockedReason);
    }

    [Fact]
    public async Task Problems_in_the_review_block_the_deployment()
    {
        var f = new Fixture();
        f.AddProject();
        f.Engine.Check = new StepCheck(PlannedAction.NoChange, [], Problem: "no rights");
        var w = await f.OpenAsync(1, deployOnly: true);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        Assert.True(w.Review.Items[0].HasProblem);
        Assert.False(w.NextCommand.CanExecute(null));

        await w.BackCommand.ExecuteAsync(null);
        f.Engine.PreviewError = new TargetException(TargetProblem.Unreachable, "raw");
        await NextAsync(w);
        Assert.NotNull(w.Review.Problem);
        Assert.False(w.NextCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_failed_deployment_is_explained_and_can_be_tried_again()
    {
        var f = new Fixture();
        f.AddProject();
        f.Engine.Status = DeploymentStatus.Failed;
        var w = await f.OpenAsync(1, deployOnly: true);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        await NextAsync(w);
        Assert.Contains("\"Copy\"", w.Deploy.Result!.Title);
        Assert.Contains("disk full", w.Deploy.Result.Detail);
        Assert.Contains("was undone", w.Deploy.Result.Detail);
        Assert.Equal(("_Try again", true), (w.NextText, w.ShowsNext));

        f.Engine.Status = DeploymentStatus.Succeeded;
        await NextAsync(w);
        Assert.Equal(2, f.Engine.Runs.Count);
        Assert.False(w.Deploy.HasFailed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Websites_that_do_not_work_can_be_kept_or_undone(bool keep)
    {
        var f = new Fixture();
        f.AddProject();
        f.Engine.Health = [new("backend", "The backend answers", CheckState.Running, "Checking…"), new("backend", "The backend answers", CheckState.Failed, "Status 500", "It crashed.")];
        var w = await f.OpenAsync(1, deployOnly: true);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        var run = NextAsync(w);
        Assert.True(w.Deploy.IsDeciding);
        Assert.Equal(("Status 500", true), (Assert.Single(w.Deploy.Health).Detail, w.Deploy.Health[0].HasHelp));
        Assert.Contains(f.Shell.Status.Checks, c => c.Name == "Test · The backend answers");
        (keep ? w.Deploy.KeepCommand : w.Deploy.UndoCommand).Execute(null);
        await run;
        Assert.Equal((false, keep, !keep), (w.Deploy.IsDeciding, w.Deploy.IsDeployed, w.Deploy.HasFailed));
        Assert.Contains(keep ? "was kept" : "failed", w.Deploy.Result!.Title);
        Assert.False(w.Deploy.KeepCommand.CanExecute(null));
    }

    [Fact]
    public async Task Older_projects_are_asked_for_the_connection_and_files_that_changed_are_reported()
    {
        var f = new Fixture();
        f.AddProject();
        f.Projects.Items[0] = f.Projects.Items[0] with { Connection = new() };
        f.Inspector.Frontend = f.Inspector.Frontend with { Info = f.Inspector.Frontend.Info! with { Clues = new([], [], null) } };
        var w = await f.OpenAsync(1, deployOnly: true);
        Assert.Equal([WizardStep.Files, WizardStep.Connection, WizardStep.Review, WizardStep.Deploy], w.Steps.Select(s => s.Step));
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        Assert.True(w.Form.Connection.HasNoClue);
        Assert.Contains("choose how", w.BlockedReason);
        w.Form.Connection.ReplacesAddresses = true;
        Assert.Contains("Select the address", w.BlockedReason);
        w.Form.Connection.UsesProxy = true;
        f.Connector.Error = "files changed";
        await NextAsync(w);
        Assert.Contains("files changed", w.Review.Problem!.Detail);
        await w.BackCommand.ExecuteAsync(null);
        f.Connector.Error = null;
        await NextAsync(w);
        var request = Assert.Single(f.Engine.Previews);
        Assert.Equal(("/api", null, "http://localhost:5000"), (request.ProxyPath, request.CorsOrigin, f.Connector.Connections[^1].ProxyTarget));
        Assert.DoesNotContain(request.Variables, v => v.Name.StartsWith("Cors"));
    }

    [Fact]
    public void The_connection_is_suggested_from_the_files_and_then_left_alone()
    {
        static ConnectionFormViewModel Suggest(FrontendClues clues, ConnectionInput? saved = null)
        {
            var form = new ConnectionFormViewModel();
            form.Load(saved ?? new ConnectionInput(), false);
            form.Suggest(clues, "http://s:5000", "http://s:8080");
            return form;
        }
        CompiledOrigin local = new("https://localhost:7001", 2, ["main.js"], "https://localhost:7001/api", true), api = new("https://api.example.com", 1, ["main.js"], "https://api.example.com", true);
        var bundles = Suggest(new([], [local, api], null));
        Assert.Equal((ApiUrlStrategy.ReplaceInBundles, "https://localhost:7001"), (bundles.Strategy, Assert.Single(bundles.ToInput().Origins)));
        Assert.Equal((ApiUrlStrategy.ReverseProxy, "/API"), Suggest(new([], [], "/API")) is var p ? (p.Strategy, p.ProxyPath) : default);
        Assert.Equal(ApiUrlStrategy.AlreadySet, Suggest(new([], [new("http://S:5000", 1, ["a"], "", true)], null)).Strategy);

        // A decision stays, also when the new files no longer match it.
        var saved = new ConnectionInput { Strategy = ApiUrlStrategy.ReplaceInBundles, Origins = ["http://old:1"] };
        var form = Suggest(new([new ConfigFile("config.json", [new ConfigValue("url", "/api", true)])], [local], null), saved);
        Assert.Equal((ApiUrlStrategy.ReplaceInBundles, "http://old:1"), (form.Strategy, Assert.Single(form.ToInput().Origins)));
        Assert.Contains(form.Origins, o => o is { Origin: "http://old:1", Detail: "not in these files" });
    }

    [Fact]
    public async Task Stopping_asks_first_and_keeps_the_window_open_until_all_is_undone()
    {
        var f = new Fixture();
        f.AddProject();
        var undoing = new TaskCompletionSource();
        f.Engine.Work = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { });
            await undoing.Task;
        };
        var w = await f.OpenAsync(1, deployOnly: true);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        var run = NextAsync(w);
        Assert.Equal(("Stop deployment", "Deploying Shop"), (w.CancelText, f.Shell.Status.DeploymentText));
        Assert.True(w.Deploy.Steps.Single(s => s.Id == "copy-backend").IsUploading);

        await w.CancelCommand.ExecuteAsync(null);
        Assert.True(w.Deploy.IsRunning);
        f.Dialogs.Answer = true;
        await w.CancelCommand.ExecuteAsync(null);
        Assert.Equal((0, true), (f.Wizard.CloseCount, w.Deploy.IsRunning));
        undoing.SetResult();
        await run;
        Assert.Contains("cancelled", w.Deploy.Result!.Title);
    }

    [Fact]
    public async Task The_server_step_needs_a_connection_and_runs_again_for_another_server()
    {
        var f = new Fixture();
        f.Servers.Add("web01");
        var w = await f.OpenAsync();
        w.Form.Name = "Shop";
        await NextAsync(w);
        await w.BackCommand.ExecuteAsync(null);
        await NextAsync(w);
        Assert.Single(f.Checks.Connections);

        await w.BackCommand.ExecuteAsync(null);
        (w.Form.IsRemote, w.Form.SelectedServer) = (true, w.Form.Servers[0]);
        f.Checks.Error = new TargetException(TargetProblem.Unreachable, "raw");
        await NextAsync(w);
        Assert.Equal("web01.local", f.Checks.Connections[^1].Host);
        Assert.Contains("connection problem", w.BlockedReason);

        f.Checks.Error = null;
        await w.BackCommand.ExecuteAsync(null);
        await NextAsync(w);
        Assert.Equal("", w.BlockedReason);
    }

    [Fact]
    public async Task A_missing_web_config_needs_permission()
    {
        var f = new Fixture();
        f.Inspector.Backend = f.Inspector.Backend with { Info = f.Inspector.Backend.Info! with { WebConfig = "<x />" } };
        f.AddProject();
        var w = await f.OpenAsync(1, deployOnly: true);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        Assert.Contains("web.config", w.BlockedReason);
        w.Files.Backend.AddWebConfig = true;
        await NextAsync(w);
        Assert.Equal("<x />", f.Engine.Previews[0].Backend.AddedFiles["web.config"]);
    }

    [Fact]
    public async Task The_frontend_folder_can_be_chosen()
    {
        var f = new Fixture();
        var w = await f.OpenAsync();
        await ChooseFilesAsync(w);
        Assert.Equal(["browser", "(top folder)"], w.Files.Frontend.Roots);
        w.Files.Frontend.SelectedRoot = "(top folder)";
        await w.Files.Frontend.Checked;
        Assert.Equal(("", ""), (f.Inspector.LastRoot, w.Files.Frontend.Info!.Root));
        Assert.Equal("(top folder)", w.Files.Frontend.SelectedRoot);
    }

    [Fact]
    public async Task Only_the_last_typed_path_is_checked()
    {
        var f = new Fixture();
        var w = await f.OpenAsync();
        foreach (var path in new[] { "C", "C:", @"C:\x" })
            w.Files.Backend.Path = path;
        Assert.Contains("Checking", w.Files.Backend.BlockedReason);
        await w.Files.Backend.Checked;
        Assert.Equal([@"C:\x"], f.Inspector.Paths);
        w.Files.Backend.Path = "";
        Assert.Equal("", w.Files.Backend.Summary);
        Assert.Contains("choose the backend files", w.Files.Backend.BlockedReason);
    }

    // ---- Project form ----

    [Fact]
    public async Task Port_text_that_is_not_a_number_is_an_error()
    {
        var form = (await new Fixture().OpenAsync()).Form;
        (form.Name, form.PublicHost) = ("Shop", "server01");
        form.BackendPort = "50o0";
        Assert.StartsWith("Error: ", form.Messages["BackendPort"]!.Text);
        Assert.Contains("Backend port", form.GetBlockedReason(WizardStep.Websites));
    }

    [Fact]
    public async Task The_folder_follows_the_name_until_it_is_changed_or_used()
    {
        var f = new Fixture();
        var form = (await f.OpenAsync()).Form;
        form.Name = "Shop";
        Assert.Equal(@"C:\inetpub\DeployAgent\Shop", form.InstallRoot);
        form.InstallRoot = @"D:\Sites\Shop";
        form.Name = "Store";
        Assert.Equal(@"D:\Sites\Shop", form.InstallRoot);

        f.Projects.Items.Add(new ProjectInput { Id = 1, Name = "Blog", InstallRoot = @"C:\inetpub\DeployAgent\Blog", IsDeployed = true });
        form = (await f.OpenAsync(1)).Form;
        form.Name = "News";
        Assert.Equal((@"C:\inetpub\DeployAgent\Blog", false), (form.InstallRoot, form.CanChangeFolder));
    }

    [Fact]
    public async Task Unsaved_changes_are_kept_unless_the_user_agrees_to_lose_them()
    {
        var f = new Fixture();
        var w = await f.OpenAsync();
        w.Form.Name = "Shop";
        await w.CancelCommand.ExecuteAsync(null);
        Assert.Equal((0, 1), (f.Wizard.CloseCount, f.Dialogs.Questions));

        f.Dialogs.Answer = true;
        await w.CancelCommand.ExecuteAsync(null);
        Assert.Equal((1, false), (f.Wizard.CloseCount, w.IsSaved));
        Assert.Empty(f.Projects.Items);
    }

    [Fact]
    public async Task A_name_taken_meanwhile_is_reported_and_leads_back_to_the_name()
    {
        var f = new Fixture();
        f.AddProject();
        var w = await f.OpenAsync(1);
        Assert.Equal("Edit Shop", w.Title);
        f.Projects.FailAsDuplicate = true;
        await w.SaveCommand.ExecuteAsync(null);
        Assert.Equal((0, false, 1), (f.Wizard.CloseCount, w.IsSaved, f.Dialogs.Errors));
        Assert.Equal(WizardStep.Project, w.Step);
        Assert.Contains("already has this name", w.BlockedReason);
    }

    [Fact]
    public async Task A_remote_project_chooses_or_adds_a_saved_server()
    {
        var f = new Fixture();
        f.Servers.Add("web01");
        var w = await f.OpenAsync();
        (w.Form.Name, w.Form.PublicHost, w.Form.IsRemote) = ("Shop", "shop.example", true);
        Assert.Contains("\"Server\"", w.BlockedReason);
        Assert.Equal(["web01 (web01.local)"], w.Form.Servers.Select(s => s.ToString()));
        w.Form.SelectedServer = w.Form.Servers[0];
        Assert.Equal("shop.example", w.Form.PublicHost);
        w.Form.PublicHost = "";
        w.Form.SelectedServer = null;
        w.Form.SelectedServer = w.Form.Servers[0];
        Assert.Equal("web01.local", w.Form.PublicHost);

        await w.Form.AddServerCommand.ExecuteAsync(null);
        Assert.Equal("web01", w.Form.SelectedServer!.Name);
        f.ServerEditor.Result = () => f.Servers.Add("web02");
        await w.Form.AddServerCommand.ExecuteAsync(null);
        Assert.Equal("web02", w.Form.SelectedServer!.Name);

        await w.SaveCommand.ExecuteAsync(null);
        Assert.Equal(2, Assert.Single(f.Projects.Items).ServerId);
        Assert.Equal("Project saved", Assert.Single(f.Shell.Notifications.Items).Title);
    }

    [Fact]
    public async Task A_new_database_gets_a_generated_password_that_stays_the_same()
    {
        var f = new Fixture();
        f.AddProject();
        f.Inspector.Backend = f.Inspector.Backend with { Info = f.Inspector.Backend.Info! with { ConnectionStringKeys = ["ConnectionStrings:Main"] } };
        var w = await f.OpenAsync(1);
        await NextAsync(w);
        await NextAsync(w);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        var d = w.Form.Database;
        Assert.Equal(("Shop", "Shop_app", "ConnectionStrings:Main"), (d.Name, d.RuntimeLogin, d.ConnectionStringKey));
        Assert.False(w.Form.HasChanges);
        d.IsNew = true;
        Assert.Contains("Database server", w.BlockedReason);
        Assert.Null(d.Messages["AdminServer"]);
        (d.AdminServer, d.AdminUser, d.UsesSqlLogin) = ("db01", "sa", true);
        Assert.Contains("Password", w.BlockedReason);
        d.AdminPassword = "adm1n";
        await NextAsync(w);
        await NextAsync(w);
        await NextAsync(w);
        await NextAsync(w);

        var preview = Assert.Single(f.Engine.Previews);
        Assert.Equal(("adm1n", "db01", "Shop_app"), (preview.Database!.Admin.Login!.Password, preview.Database.RuntimeServer, preview.Database.RuntimeAccount));
        Assert.Equal(32, preview.Database.RuntimePassword.Length);
        Assert.Equal($"Server=db01;Database=Shop;User=Shop_app;Password={preview.Database.RuntimePassword}", preview.Variables.Single(v => v.Name == "ConnectionStrings__Main").Value);
        await NextAsync(w);
        Assert.Equal(preview.Database.RuntimePassword, Assert.Single(f.Engine.Runs).Database!.RuntimePassword);
        var saved = Assert.Single(f.Projects.Items).Database;
        Assert.DoesNotContain("adm1n", saved.ToString());
        Assert.NotEqual("new", saved.AdminCredentialReference);

        // Next time the saved passwords are used, and only for the same server and login.
        w = await f.OpenAsync(1, deployOnly: true);
        Assert.Equal([WizardStep.Files, WizardStep.Database, WizardStep.Review, WizardStep.Deploy], w.Steps.Select(s => s.Step));
        d = w.Form.Database;
        Assert.False(w.Form.HasChanges);
        var request = (await d.CreateRequestAsync("Production"))!;
        Assert.Equal(("adm1n", preview.Database.RuntimePassword), (request.Admin.Login!.Password, request.RuntimePassword));
        d.RuntimeLogin = "other";
        Assert.NotEqual(preview.Database.RuntimePassword, (await d.CreateRequestAsync("Production"))!.RuntimePassword);
        d.AdminServer = "db02";
        Assert.Contains("Enter the password", w.Form.GetBlockedReason(WizardStep.Database));
        Assert.False(d.TestConnectionCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_database_connection_is_tested_and_offers_existing_databases()
    {
        var f = new Fixture();
        var d = (await f.OpenAsync()).Form.Database;
        (d.IsExisting, d.AdminServer) = (true, "db01");
        await d.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(d.Report!.IsConnected);
        Assert.Null(Assert.Single(f.Databases.Connections).Login);
        d.KnownDatabase = "Old";
        Assert.Equal("Old", d.Name);
        Assert.NotNull(d.Report);
        d.TrustServerCertificate = true;
        Assert.Null(d.Report);
        f.Databases.Error = new DatabaseException(DatabaseProblem.CertificateNotTrusted, "raw");
        await d.TestConnectionCommand.ExecuteAsync(null);
        Assert.Contains("certificate", d.Report!.Title);
    }

    [Fact]
    public async Task Replacing_a_database_needs_its_typed_name_and_is_not_repeated()
    {
        var f = new Fixture();
        var d = (await f.OpenAsync()).Form.Database;
        (d.IsNew, d.AdminServer, d.Name, d.SchemaSource) = (true, "db01", "Shop", @"C:\shop.bak");
        d.Schema = d.SchemaChoices.Single(c => c.Mode == SchemaMode.RestoreBackup);
        Assert.False(d.NeedsConfirmation);
        d.IsExisting = true;
        Assert.True(d.NeedsConfirmation);
        Assert.False((await d.CreateRequestAsync(""))!.OverwriteConfirmed);
        d.ConfirmedName = "shop";
        Assert.Contains(d.ValidateSignIn(), i => i.Field == "Database.ConfirmedName");
        d.ConfirmedName = "Shop";
        Assert.True((await d.CreateRequestAsync(""))!.OverwriteConfirmed);

        f.Projects.Items.Add(new ProjectInput { Id = 1, Name = "Shop", PublicHost = "a", IsDeployed = true, Database = d.ToInput() });
        d = (await f.OpenAsync(1)).Form.Database;
        Assert.Equal(SchemaMode.None, d.Schema!.Mode);
    }

    [Fact]
    public async Task Settings_are_added_replaced_removed_and_secrets_stored_separately()
    {
        var f = new Fixture();
        f.AddProject();
        var w = await f.OpenAsync(1);
        var form = w.Form;
        (form.NewKey, form.NewValue) = ("Smtp:Host", "mail");
        Assert.Contains("add the setting", form.GetBlockedReason(WizardStep.Settings));
        form.AddSettingCommand.Execute(null);
        (form.NewKey, form.NewValue, form.NewIsSecret) = ("Smtp:Password", "t0psecret", true);
        form.AddSettingCommand.Execute(null);
        (form.NewKey, form.NewValue) = ("smtp:host", "mail2");
        form.AddSettingCommand.Execute(null);
        Assert.Equal(["Smtp:Password: ••••••", "smtp:host: mail2"], form.Settings.Select(s => s.ToString()));
        Assert.Equal([new("ASPNETCORE_ENVIRONMENT", "Production"), new("Smtp__Password", "t0psecret"), new("smtp__host", "mail2")], await form.GetVariablesAsync());

        form.NewFolder = "uploads/";
        form.AddFolderCommand.Execute(null);
        Assert.Equal(["uploads"], form.PersistentFolders);
        Assert.Equal("", form.GetBlockedReason(WizardStep.Settings));
        await w.SaveCommand.ExecuteAsync(null);
        var saved = Assert.Single(f.Projects.Items);
        Assert.Null(saved.Settings[0].Value);
        Assert.NotNull(saved.Settings[0].SecretReference);

        // Opened again, the secret is still known but not shown, and nothing counts as changed.
        form = (await f.OpenAsync(1)).Form;
        Assert.False(form.HasChanges);
        Assert.Null(form.Settings[0].Value);
        Assert.Contains(new IisVariable("Smtp__Password", "t0psecret"), await form.GetVariablesAsync());
        form.RemoveSettingCommand.Execute(form.Settings[0]);
        Assert.True(form.HasChanges);
    }

    [Fact]
    public async Task Https_needs_a_certificate_from_the_server()
    {
        var f = new Fixture();
        f.Checks.Certificates = [new("AA", "Self", ["server01"], "2030-01-01", true), new("BB", "Wild", ["*.example.com"], "2030-01-01", false)];
        f.AddProject();
        var w = await f.OpenAsync(1);
        await NextAsync(w);
        await NextAsync(w);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        await NextAsync(w);
        Assert.Empty(w.Certificates.Items);
        (w.Form.BackendProtocol, w.Form.FrontendProtocol) = (WebProtocol.Https, WebProtocol.Https);
        Assert.Equal(2, w.Certificates.Items.Count);
        Assert.Contains("Certificate", w.BlockedReason);

        w.Certificates.Selected = w.Certificates.Items[0];
        Assert.Contains("self-signed", w.Certificates.Warning);
        w.Certificates.Selected = w.Certificates.Items[1];
        Assert.Contains("not issued for server01", w.Certificates.Warning);
        w.Form.PublicHost = "shop.example.com";
        Assert.Equal("", w.Certificates.Warning);
        w.Form.PublicHost = "a.b.example.com";
        Assert.NotEqual("", w.Certificates.Warning);
        await NextAsync(w);
        await NextAsync(w);
        await NextAsync(w);
        Assert.Equal("BB", f.Engine.Previews[0].BackendSite.CertificateThumbprint);
        await w.SaveCommand.ExecuteAsync(null);

        // The certificate has disappeared from the server.
        f.Checks.Certificates = [];
        w = await f.OpenAsync(1);
        await NextAsync(w);
        await NextAsync(w);
        await Task.WhenAll(w.Files.Backend.Checked, w.Files.Frontend.Checked);
        await NextAsync(w);
        await NextAsync(w);
        Assert.Contains("no longer on the server", w.Certificates.Error);
        Assert.False(w.NextCommand.CanExecute(null));
    }

    // ---- Pages and navigation ----

    [Fact]
    public async Task Creating_a_project_from_home_opens_the_project_list()
    {
        var f = new Fixture();
        await f.Shell.StartAsync();
        await f.Page<HomeViewModel>().NewProjectCommand.ExecuteAsync(null);
        f.Page<HomeViewModel>();
        Assert.Equal((1, 0), (f.Wizard.CloseCount, f.Dialogs.Questions));

        f.Wizard.User = w =>
        {
            (w.Form.Name, w.Form.PublicHost) = ("Shop", "server01");
            return w.SaveCommand.ExecuteAsync(null);
        };
        await f.Page<HomeViewModel>().NewProjectCommand.ExecuteAsync(null);
        Assert.Equal("Shop", Assert.Single(f.Page<ProjectsViewModel>().Projects).Name);
    }

    [Fact]
    public async Task Editing_a_project_updates_the_list_in_place()
    {
        var f = new Fixture();
        f.AddProject();
        await f.Navigation.NavigateAsync<ProjectsViewModel>();
        var page = f.Page<ProjectsViewModel>();
        f.Wizard.User = w => { w.Form.Name = "Store"; return w.SaveCommand.ExecuteAsync(null); };
        await page.EditCommand.ExecuteAsync(page.Projects[0]);
        Assert.Same(page, f.Shell.CurrentPage);
        Assert.Equal("Store", Assert.Single(page.Projects).Name);

        f.Wizard.User = w => { Assert.Equal("Deploy Store", w.Title); return w.CancelCommand.ExecuteAsync(null); };
        await page.DeployCommand.ExecuteAsync(page.Projects[0]);
        Assert.Equal(2, f.Wizard.CloseCount);
    }

    [Fact]
    public async Task The_servers_page_creates_edits_checks_and_removes()
    {
        var f = new Fixture();
        await f.Shell.Items[2].OpenCommand.ExecuteAsync(null);
        var page = f.Page<ServersViewModel>();
        Assert.True(page.IsEmpty);

        f.ServerEditor.Result = () => f.Servers.Add("web01");
        page.Action.Command.Execute(null);
        var card = Assert.Single(page.Servers);
        Assert.Equal("web01.local, WinRM port 5986 over HTTPS", card.Address);
        f.ServerEditor.Result = () => null;
        await page.EditCommand.ExecuteAsync(card);
        Assert.Equal([null, 1], f.ServerEditor.Opened);

        await page.CheckCommand.ExecuteAsync(card);
        Assert.Equal("Server check: web01", f.Page<ServerViewModel>().Title);
        // The check was opened from Servers, so that stays the current section.
        Assert.True(f.Shell.Items[2].IsCurrent);
        await f.Shell.GoBackCommand.ExecuteAsync(null);
        page = f.Page<ServersViewModel>();

        await page.DeleteCommand.ExecuteAsync(page.Servers[0]);
        Assert.Single(page.Servers);
        (f.Dialogs.Answer, f.Servers.FailAsInUse) = (true, true);
        await page.DeleteCommand.ExecuteAsync(page.Servers[0]);
        Assert.Equal(1, f.Dialogs.Errors);
        f.Servers.FailAsInUse = false;
        await page.DeleteCommand.ExecuteAsync(page.Servers[0]);
        Assert.True(page.IsEmpty);
    }

    [Fact]
    public async Task Removing_a_project_needs_confirmation()
    {
        var f = new Fixture();
        f.AddProject();
        await f.Navigation.NavigateAsync<ProjectsViewModel>();
        var page = f.Page<ProjectsViewModel>();
        await page.DeleteCommand.ExecuteAsync(page.Projects[0]);
        Assert.Single(page.Projects);
        f.Dialogs.Answer = true;
        await page.DeleteCommand.ExecuteAsync(page.Projects[0]);
        Assert.True(page.IsEmpty);
    }

    [Fact]
    public async Task A_page_that_fails_to_load_leaves_the_current_page_open()
    {
        var f = new Fixture();
        await f.Shell.StartAsync();
        var page = f.Shell.CurrentPage;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Navigation.NavigateAsync<BrokenPage>());
        Assert.Same(page, f.Shell.CurrentPage);
        Assert.True(await f.Navigation.NavigateAsync<HistoryViewModel>(new HistoryParameter(1, "Shop")));
        Assert.True(f.Shell.CanGoBack);
        Assert.True(f.Shell.Items[0].IsCurrent);
        await f.Shell.GoBackCommand.ExecuteAsync(null);
        f.Page<HomeViewModel>();
    }

    [Fact]
    public async Task The_app_opens_on_home_and_projects_offers_create()
    {
        var f = new Fixture();
        await f.Shell.StartAsync();
        Assert.True(f.Shell.Items[0].IsCurrent);
        await f.Page<HomeViewModel>().ShowProjectsCommand.ExecuteAsync(null);
        var action = f.Page<ProjectsViewModel>().Action;
        Assert.Equal("_Create", action.Label);
        action.Command.Execute(null);
        Assert.Equal(1, f.Wizard.CloseCount);
    }

    [Fact]
    public void Only_one_copy_can_use_a_data_folder()
    {
        using var folder = new TempFolder();
        using (SingleInstance.TryAcquire(folder.Path))
            Assert.Null(SingleInstance.TryAcquire(folder.Path));
        using var again = SingleInstance.TryAcquire(folder.Path);
        Assert.NotNull(again);
    }
}
