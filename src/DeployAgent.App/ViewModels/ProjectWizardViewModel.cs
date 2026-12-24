using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Databases;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Core.Validation;
using Microsoft.Extensions.Logging;

namespace DeployAgent.App.ViewModels;

public enum WizardStep { Project, Server, Files, Database, Websites, Connection, Settings, Review, Deploy }

// The same form and server check appear on different steps, so each step has its own type to choose its view by.
public sealed record ProjectStepContent(ProjectFormViewModel Form);
public sealed record WebsitesStepContent(ProjectFormViewModel Form, CertificatesViewModel Certificates);
public sealed record SettingsStepContent(ProjectFormViewModel Form);
public sealed record ServerStepContent(ServerViewModel Server);

/// <summary>Guides the user from a project's details to a finished deployment.</summary>
public sealed partial class ProjectWizardViewModel : ObservableObject, IDialogViewModel
{
    private readonly ConnectionResolver _connections;
    private readonly IDialogService _dialogs;
    private readonly INotifier _notifier;
    private readonly ILogger<ProjectWizardViewModel> _logger;
    private readonly ServerViewModel _server;
    private readonly IDatabaseProvider _databases;
    private readonly IFrontendConnector _connector;
    private ServerParameter? _checkedServer;
    private bool _isDeployOnly;

    public ProjectWizardViewModel(ProjectFormViewModel form, ServerViewModel server, FilesViewModel files, ReviewViewModel review,
        DeployViewModel deploy, ConnectionResolver connections, IServerService serverService, IFilePicker picker, IDatabaseProvider databases, IFrontendConnector connector,
        IDialogService dialogs, INotifier notifier, ILogger<ProjectWizardViewModel> logger)
    {
        (Form, _server, Files, Review, Deploy) = (form, server, files, review, deploy);
        (_connections, _dialogs, _notifier, _logger) = (connections, dialogs, notifier, logger);
        (_databases, _connector) = (databases, connector);
        Certificates = new CertificatesViewModel(connections, serverService, picker, notifier, form);
        form.PropertyChanged += (_, _) => LoadCertificatesIfNeeded();
        foreach (INotifyPropertyChanged part in new INotifyPropertyChanged[] { form, server, files.Backend, files.Frontend, review, deploy })
            part.PropertyChanged += (_, _) => Refresh();
        files.Backend.PropertyChanged += (_, _) => form.BackendSource = files.Backend.Path;
        files.Frontend.PropertyChanged += (_, _) => form.FrontendSource = files.Frontend.Path;
    }

    public event EventHandler? CloseRequested;

    public ProjectFormViewModel Form { get; }
    public FilesViewModel Files { get; }
    public CertificatesViewModel Certificates { get; }
    public ReviewViewModel Review { get; }
    public DeployViewModel Deploy { get; }

    /// <summary>Whether the project was saved, by itself or as part of a deployment.</summary>
    public bool IsSaved { get; private set; }

    public string Title => _isDeployOnly ? $"Deploy {Form.OriginalName}" : Form.Id is null || Form.OriginalName.Length == 0 ? "New project" : $"Edit {Form.OriginalName}";

    [ObservableProperty] public partial IReadOnlyList<WizardStepItem> Steps { get; private set; } = [];
    [ObservableProperty] public partial WizardStep Step { get; private set; }

    /// <summary>What the current step shows.</summary>
    [ObservableProperty] public partial object? Content { get; private set; }

    /// <summary>Why the user cannot go on, or empty.</summary>
    [ObservableProperty] public partial string BlockedReason { get; private set; } = "";

    public string NextText => Step == WizardStep.Review ? "_Deploy now" : Step == WizardStep.Deploy ? "_Try again" : "_Next";
    public bool ShowsNext => Step != WizardStep.Deploy || Deploy is { IsRunning: false, HasFailed: true };
    public bool ShowsBack => Index > 0 && Step != WizardStep.Deploy;
    public bool ShowsSave => !_isDeployOnly && Step != WizardStep.Deploy;
    public string SaveHelp => CanSave() ? "Saves the project without deploying" : "To save, first complete the Project, Database, Websites, Connection and Settings steps.";
    public string CancelText => Step != WizardStep.Deploy ? "Cancel" : Deploy.IsRunning ? "Stop deployment" : "Close";

    private int Index => Steps.ToList().FindIndex(s => s.Step == Step);

    /// <param name="projectId">The project, or null to create one.</param>
    /// <param name="deployOnly">Start with the files, for a project that is already set up.</param>
    public async Task LoadAsync(int? projectId, bool deployOnly)
    {
        await Form.LoadAsync(projectId);
        _isDeployOnly = deployOnly;
        Files.Backend.Path = Form.BackendSource;
        Files.Frontend.Path = Form.FrontendSource;
        var steps = Enum.GetValues<WizardStep>();
        if (deployOnly)
        {
            steps = [.. steps.Where(s => s is WizardStep.Files or WizardStep.Review or WizardStep.Deploy
                || (s == WizardStep.Database && Form.Database.IsUsed)
                // Projects that were saved early have not decided this yet.
                || (s == WizardStep.Connection && Form.Connection.Strategy == ApiUrlStrategy.Undecided))];
        }
        Steps = [.. steps.Select((s, i) => new WizardStepItem(s, i + 1, steps.Length))];
        await ShowAsync(steps[0]);
    }

    private async Task ShowAsync(WizardStep step)
    {
        if (step == WizardStep.Database)
            Form.Database.Suggest(Form.Name, Files.Backend.Info?.ConnectionStringKeys ?? []);
        if (step == WizardStep.Connection)
            SuggestConnection();
        Step = step;
        Content = step switch
        {
            WizardStep.Project => new ProjectStepContent(Form),
            WizardStep.Server => new ServerStepContent(_server),
            WizardStep.Files => Files,
            WizardStep.Database => Form.Database,
            WizardStep.Websites => new WebsitesStepContent(Form, Certificates),
            WizardStep.Connection => Form.Connection,
            WizardStep.Settings => new SettingsStepContent(Form),
            WizardStep.Review => Review,
            _ => Deploy
        };
        foreach (var item in Steps)
            (item.IsCurrent, item.IsDone) = (item.Step == step, item.Number - 1 < Index);
        Refresh();

        if (step == WizardStep.Server && (_checkedServer != Form.Server || !_server.HasFacts))
        {
            _checkedServer = Form.Server;
            await _server.OnNavigatedToAsync(Form.Server);
        }
        else if (step == WizardStep.Websites)
        {
            LoadCertificatesIfNeeded();
        }
        else if (step == WizardStep.Review)
        {
            await Review.LoadAsync(CreateRequestAsync);
        }
    }

    private static int Port(string text) => int.Parse(text, CultureInfo.InvariantCulture);
    private string BackendUrl => SiteUrl.Build(Form.BackendProtocol, Form.PublicHost, Port(Form.BackendPort));
    private string FrontendUrl => SiteUrl.Build(Form.FrontendProtocol, Form.PublicHost, Port(Form.FrontendPort));

    private void SuggestConnection() => Form.Connection.Suggest(Files.Frontend.Info?.Clues ?? FrontendClues.None, BackendUrl, FrontendUrl);

    private void LoadCertificatesIfNeeded()
    {
        if (Step != WizardStep.Websites || !Form.NeedsCertificate)
            return;
        Certificates.Refresh();
        _ = Certificates.EnsureLoadedAsync();
    }

    private void Refresh()
    {
        BlockedReason = Step switch
        {
            WizardStep.Server => _server.IsBusy ? "Checking the server…" : _server.HasFacts ? "" : "To continue, solve the connection problem shown above.",
            WizardStep.Files => Files.BlockedReason,
            WizardStep.Review => Review.BlockedReason,
            WizardStep.Deploy => "",
            WizardStep.Connection when Form.Connection.Strategy == ApiUrlStrategy.Undecided => "To continue, choose how the frontend finds the backend.",
            _ => Form.GetBlockedReason(Step)
        };
        foreach (var name in new[] { nameof(NextText), nameof(ShowsNext), nameof(ShowsBack), nameof(ShowsSave), nameof(CancelText), nameof(SaveHelp), nameof(Title) })
            OnPropertyChanged(name);
        NextCommand.NotifyCanExecuteChanged();
        BackCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
    }

    private bool CanGoNext() => BlockedReason.Length == 0 && ShowsNext;
    private bool CanSave() => new[] { WizardStep.Project, WizardStep.Database, WizardStep.Websites, WizardStep.Connection, WizardStep.Settings }.All(s => Form.GetBlockedReason(s).Length == 0);

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextAsync()
    {
        if (Step is WizardStep.Review or WizardStep.Deploy)
        {
            await DeployAsync();
            return;
        }
        if (Step == WizardStep.Server && !await _server.CanLeaveAsync())
            return;
        Form.Database.IsReviewed |= Step == WizardStep.Database;
        var next = Steps[Index + 1].Step;
        if (next == WizardStep.Review)
        {
            // The files may have changed since they were chosen, for example by publishing again.
            await Task.WhenAll(Files.Backend.RefreshAsync(), Files.Frontend.RefreshAsync());
            if (Files.BlockedReason.Length > 0)
                next = WizardStep.Files;
        }
        await ShowAsync(next);
    }

    [RelayCommand(CanExecute = nameof(ShowsBack))]
    private async Task BackAsync()
    {
        if (Step == WizardStep.Server && !await _server.CanLeaveAsync())
            return;
        Review.Cancel();
        await ShowAsync(Steps[Index - 1].Step);
    }

    private async Task<DeploymentRequest> CreateRequestAsync()
    {
        var connection = await _connections.ResolveAsync(Form.Server.ServerId);
        var variables = await Form.GetVariablesAsync();
        var database = await Form.Database.CreateRequestAsync(Form.EnvironmentName.Trim());
        if (database is not null)
            variables = [.. variables, new IisVariable(InputRules.ToVariable(Form.Database.ConnectionStringKey.Trim()), _databases.BuildConnectionString(database.Runtime, database.Name))];
        // The addresses can have changed since the Connection step was open, or it is not part of this deployment.
        SuggestConnection();
        var settings = Form.Connection.ToInput();
        var usesProxy = settings.Strategy == ApiUrlStrategy.ReverseProxy;
        if (!usesProxy)
            variables = [.. variables, new IisVariable(InputRules.ToVariable(settings.CorsKey), FrontendUrl)];
        // Inside the server, "localhost" reaches a website only when it has no host name, and no certificate is issued for it.
        var localHost = Form.HostName.Trim() is { Length: > 0 } name ? name : Form.BackendProtocol == WebProtocol.Https ? Form.PublicHost : "localhost";
        var frontend = await _connector.ConnectAsync(Files.Frontend.ToPackage().Path, Files.Frontend.Info!,
            Form.Connection.ToConnection(SiteUrl.Build(Form.BackendProtocol, localHost, Port(Form.BackendPort))));
        return new DeploymentRequest(Form.Id ?? 0, Form.Name.Trim(), Form.Server.Name, connection, Form.InstallRoot.Trim(),
            Files.Backend.ToPackage(), Files.Backend.Info!, frontend.Package, Files.Frontend.Info!)
        {
            BackendSite = CreateSite(Form.BackendSiteName, Form.BackendProtocol, Form.BackendPort),
            FrontendSite = CreateSite(Form.FrontendSiteName, Form.FrontendProtocol, Form.FrontendPort),
            Variables = variables,
            Database = database,
            PersistentFolders = Form.PersistentFolders,
            OpenFirewall = Form.OpenFirewall,
            BackendUrl = BackendUrl,
            FrontendUrl = FrontendUrl,
            FrontendDetails = frontend.Details,
            ContentCheck = frontend.Check,
            HealthPath = settings.HealthPath,
            CorsOrigin = usesProxy ? null : FrontendUrl,
            CorsKey = settings.CorsKey,
            CorsTestPath = Form.Connection.CorsTestPath,
            ProxyPath = usesProxy ? settings.ProxyPath : null,
            AllowServerProxy = settings.AllowServerProxy
        };

        SiteSettings CreateSite(string name, WebProtocol protocol, string port) => new(name.Trim(), protocol, Port(port),
            Form.HostName.Trim(), protocol == WebProtocol.Https ? Form.CertificateThumbprint : null);
    }

    private async Task DeployAsync()
    {
        if (!await TrySaveAsync())
            return;
        var request = await CreateRequestAsync();
        await ShowAsync(WizardStep.Deploy);
        await Deploy.RunAsync(request);
    }

    private async Task<bool> TrySaveAsync()
    {
        try
        {
            await Form.SaveAsync();
        }
        catch (DuplicateProjectNameException ex)
        {
            await _dialogs.ShowErrorAsync("Project not saved", ex.Message);
            await ShowAsync(Steps[0].Step);
            return false;
        }
        IsSaved = true;
        _logger.LogInformation(LogEvents.Success, "Saved project {Project}", Form.Name.Trim());
        return true;
    }

    /// <summary>Saves the project without deploying.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!await _server.CanLeaveAsync() || !await TrySaveAsync())
            return;
        _notifier.Notify(NotificationKind.Success, "Project saved", Form.Name.Trim());
        Close();
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (Deploy.IsRunning)
        {
            // The window stays open to show how the changes are undone.
            if (await _dialogs.ConfirmAsync("Stop deployment", "Stop the deployment and undo what it has changed so far?"))
                Deploy.Cancel();
            return;
        }
        if (!await _server.CanLeaveAsync())
            return;
        if (!Form.HasChanges || await _dialogs.ConfirmAsync("Unsaved changes", "Close this window and lose your changes?"))
            Close();
    }

    private void Close()
    {
        Review.Cancel();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}

public sealed partial class WizardStepItem(WizardStep step, int number, int count) : ObservableObject
{
    public WizardStep Step => step;
    public int Number => number;
    public string Label => step.ToString();
    public string AccessibleText => $"Step {number} of {count}: {Label}{(IsDone ? ", done" : IsCurrent ? ", current" : "")}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleText))]
    public partial bool IsCurrent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleText))]
    public partial bool IsDone { get; set; }
}
