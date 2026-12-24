using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Validation;

namespace DeployAgent.App.ViewModels;

/// <summary>The project details that the wizard asks for on its Project, Websites and Settings steps.</summary>
public sealed partial class ProjectFormViewModel(
    IProjectRepository projects, IServerRepository serverStore, IServerEditor serverEditor, CredentialVault vault,
    DatabaseFormViewModel database) : ObservableObject
{
    private static readonly IReadOnlyDictionary<string, string> FieldLabels = new Dictionary<string, string>
    {
        [nameof(Name)] = "Project name",
        [nameof(SelectedServer)] = "Server",
        [nameof(InstallRoot)] = "Folder on the server",
        [nameof(BackendSiteName)] = "Backend website name",
        [nameof(FrontendSiteName)] = "Frontend website name",
        [nameof(HostName)] = "Host name",
        [nameof(CertificateThumbprint)] = "Certificate",
        [nameof(EnvironmentName)] = "Environment",
        [nameof(Settings)] = "Backend settings",
        [nameof(PersistentFolders)] = "Persistent folders",
        [nameof(BackendProtocol)] = "Backend protocol",
        [nameof(BackendPort)] = "Backend port",
        [nameof(FrontendPort)] = "Frontend port",
        [nameof(PublicHost)] = "Public host",
        ["Database.AdminServer"] = "Database server",
        ["Database.AdminUser"] = "User name",
        ["Database.AdminPassword"] = "Password",
        ["Database.Name"] = "Database name",
        ["Database.SchemaSource"] = "File",
        ["Database.ConfirmedName"] = "Name to confirm",
        ["Database.RuntimeLogin"] = "Backend login",
        ["Database.RuntimeServer"] = "SQL Server, as the web server reaches it",
        ["Database.ConnectionStringKey"] = "Connection string setting",
        ["Connection.ConfigKey"] = "Setting with the backend's address",
        ["Connection.ApiPath"] = "Path after the address",
        ["Connection.Origins"] = "Addresses to replace",
        ["Connection.ProxyPath"] = "Path that the frontend calls",
        ["Connection.CorsKey"] = "Setting that receives the frontend's address",
        ["Connection.HealthPath"] = "Health path"
    };

    // All fields that are not listed here are on the Websites step.
    private static readonly IReadOnlyDictionary<string, WizardStep> FieldSteps = new Dictionary<string, WizardStep>
    {
        [nameof(Name)] = WizardStep.Project,
        [nameof(SelectedServer)] = WizardStep.Project,
        [nameof(EnvironmentName)] = WizardStep.Settings,
        [nameof(Settings)] = WizardStep.Settings,
        [nameof(PersistentFolders)] = WizardStep.Settings
    };

    // Fields that are empty in a new form. Their messages wait until the user has been there.
    private static readonly HashSet<string> EmptyDatabaseFields = ["Database.AdminServer", "Database.Name", "Database.SchemaSource", "Database.RuntimeLogin"];

    private readonly HashSet<string> _touched = [];
    private List<string> _otherNames = [];
    private List<ValidationIssue> _issues = [];
    private ProjectInput _original = new();
    private bool _ready;

    public DatabaseFormViewModel Database { get; } = database;
    public ConnectionFormViewModel Connection { get; } = new();

    public int? Id => _original.Id;
    public bool IsDeployed => _original.IsDeployed;
    public bool CanChangeFolder => !IsDeployed;
    public string OriginalName => _original.Name;
    public IReadOnlyList<WebProtocol> Protocols { get; } = [WebProtocol.Http, WebProtocol.Https];

    [ObservableProperty] public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocal))]
    public partial bool IsRemote { get; set; }

    public bool IsLocal
    {
        get => !IsRemote;
        set => IsRemote = !value;
    }

    [ObservableProperty] public partial IReadOnlyList<ServerChoice> Servers { get; private set; } = [];
    [ObservableProperty] public partial ServerChoice? SelectedServer { get; set; }
    [ObservableProperty] public partial WebProtocol BackendProtocol { get; set; }
    [ObservableProperty] public partial string BackendPort { get; set; } = "";
    [ObservableProperty] public partial WebProtocol FrontendProtocol { get; set; }
    [ObservableProperty] public partial string FrontendPort { get; set; } = "";
    [ObservableProperty] public partial string PublicHost { get; set; } = "";
    [ObservableProperty] public partial string InstallRoot { get; set; } = "";

    [ObservableProperty] public partial string BackendSiteName { get; set; } = "";
    [ObservableProperty] public partial string FrontendSiteName { get; set; } = "";
    [ObservableProperty] public partial string HostName { get; set; } = "";
    [ObservableProperty] public partial string CertificateThumbprint { get; set; } = "";
    [ObservableProperty] public partial bool OpenFirewall { get; set; }
    [ObservableProperty] public partial string EnvironmentName { get; set; } = "";

    [ObservableProperty] public partial IReadOnlyList<SettingItem> Settings { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<string> PersistentFolders { get; private set; } = [];

    // What the user is typing before choosing Add.
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddSettingCommand))]
    public partial string NewKey { get; set; } = "";
    [ObservableProperty] public partial string NewValue { get; set; } = "";
    [ObservableProperty] public partial bool NewIsSecret { get; set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddFolderCommand))]
    public partial string NewFolder { get; set; } = "";

    public bool NeedsCertificate => BackendProtocol == WebProtocol.Https || FrontendProtocol == WebProtocol.Https;

    // Chosen on the Files step and saved with the project, so that the next deployment can start from them.
    [ObservableProperty] public partial string BackendSource { get; set; } = "";
    [ObservableProperty] public partial string FrontendSource { get; set; } = "";

    [ObservableProperty] public partial FieldMessages Messages { get; private set; } = new([]);

    public bool HasChanges => ToInput() != _original with { Database = Database.Original, Connection = Connection.Original };

    /// <summary>The server to check and deploy to.</summary>
    public ServerParameter Server => IsRemote && SelectedServer is { } server
        ? new ServerParameter(server.Id, server.Name)
        : new ServerParameter(null, "This computer");

    /// <summary>Fills the form. Pass null to create a project.</summary>
    public async Task LoadAsync(int? projectId)
    {
        _otherNames = [.. (await projects.ListAsync()).Where(p => p.Id != projectId).Select(p => p.Name)];
        var input = projectId is { } id
            ? await projects.GetInputAsync(id) ?? throw new InvalidOperationException("This project no longer exists.")
            : new ProjectInput
            {
                InstallRoot = ProjectInput.DefaultInstallRoot(""), BackendSiteName = ProjectInput.DefaultBackendSite(""),
                FrontendSiteName = ProjectInput.DefaultFrontendSite("")
            };

        Name = input.Name;
        IsRemote = input.TargetKind == TargetKind.Remote;
        await LoadServersAsync(input.ServerId);
        BackendProtocol = input.BackendProtocol;
        BackendPort = Format(input.BackendPort);
        FrontendProtocol = input.FrontendProtocol;
        FrontendPort = Format(input.FrontendPort);
        PublicHost = input.PublicHost;
        InstallRoot = input.InstallRoot;
        BackendSiteName = input.BackendSiteName;
        FrontendSiteName = input.FrontendSiteName;
        HostName = input.HostName;
        CertificateThumbprint = input.CertificateThumbprint;
        OpenFirewall = input.OpenFirewall;
        EnvironmentName = input.EnvironmentName;
        Settings = [.. input.Settings.Select(s => new SettingItem(s.Key, s.Value, s.IsSecret, s.SecretReference))];
        PersistentFolders = input.PersistentFolders;
        BackendSource = input.BackendSource;
        FrontendSource = input.FrontendSource;
        _original = input;
        await Database.LoadAsync(input.Database, input.IsDeployed);
        Database.Edited += (_, _) =>
        {
            Validate();
            OnPropertyChanged(nameof(Database));
        };
        Connection.Load(input.Connection, input.IsDeployed);
        Connection.Edited += (_, _) =>
        {
            Validate();
            OnPropertyChanged(nameof(Connection));
        };
        _ready = true;
        Validate();
    }

    /// <summary>Saves the project and returns its id.</summary>
    /// <exception cref="DuplicateProjectNameException">The name was taken in the meantime.</exception>
    public async Task<int> SaveAsync()
    {
        try
        {
            // Store new secret values first; the project keeps only their references.
            var settings = new List<SettingItem>();
            foreach (var item in Settings)
                settings.Add(item is { IsSecret: true, Reference: null } ? item with { Reference = await vault.SaveValueAsync(item.Value ?? "") } : item);
            Settings = settings;
            var input = ToInput() with { Database = await Database.SaveSignInsAsync() };
            var id = await projects.SaveAsync(input);
            _original = input with { Id = id };
            Database.Accept(input.Database);
            Connection.Accept(input.Connection);
            await vault.CleanUpAsync();
            return id;
        }
        catch (DuplicateProjectNameException)
        {
            _otherNames.Add(Name.Trim());
            Validate();
            throw;
        }
    }

    /// <summary>Returns the backend's settings as environment variables, with secret values.</summary>
    /// <exception cref="DeploymentException">A saved value belongs to another Windows user.</exception>
    public async Task<IReadOnlyList<IisVariable>> GetVariablesAsync()
    {
        List<IisVariable> variables = [new("ASPNETCORE_ENVIRONMENT", EnvironmentName.Trim())];
        foreach (var item in Settings)
        {
            var value = item.Reference is null ? item.Value : await vault.GetValueAsync(item.Reference)
                ?? throw new DeploymentException($"The saved value of {item.Key} belongs to another Windows user or computer. Edit the project and add this setting again.");
            variables.Add(new(InputRules.ToVariable(item.Key), value ?? ""));
        }
        return variables;
    }

    /// <summary>Returns why a step is not complete, or an empty string.</summary>
    public string GetBlockedReason(WizardStep step) =>
        step == WizardStep.Settings && NewKey.Trim().Length > 0 ? "To continue, add the setting you typed, or clear it."
        : step == WizardStep.Settings && NewFolder.Trim().Length > 0 ? "To continue, add the folder you typed, or clear it."
        : _issues.FirstOrDefault(i => i.Severity == IssueSeverity.Error && StepOf(i.Field) == step) is { } error
            ? $"To continue, complete \"{FieldLabels[error.Field]}\": {error.Message}"
            : "";

    private static WizardStep StepOf(string field) =>
        field.StartsWith("Database.") ? WizardStep.Database : field.StartsWith("Connection.") ? WizardStep.Connection : FieldSteps.GetValueOrDefault(field, WizardStep.Websites);

    private async Task LoadServersAsync(int? selectedId)
    {
        Servers = [.. (await serverStore.ListAsync()).Select(s => new ServerChoice(s.Id, s.Name, s.Host))];
        SelectedServer = Servers.FirstOrDefault(s => s.Id == selectedId);
    }

    [RelayCommand]
    private async Task AddServerAsync()
    {
        if (await serverEditor.OpenAsync(null) is { } id)
            await LoadServersAsync(id);
    }

    [RelayCommand(CanExecute = nameof(CanAddSetting))]
    private void AddSetting()
    {
        // Adding a name again replaces its value.
        var item = new SettingItem(NewKey.Trim(), NewValue, NewIsSecret, null);
        Settings = [.. Settings.Where(s => !s.Key.Equals(item.Key, StringComparison.OrdinalIgnoreCase)), item];
        (NewKey, NewValue, NewIsSecret) = ("", "", false);
    }

    private bool CanAddSetting() => NewKey.Trim().Length > 0;

    [RelayCommand]
    private void RemoveSetting(SettingItem item) => Settings = [.. Settings.Where(s => s != item)];

    [RelayCommand(CanExecute = nameof(CanAddFolder))]
    private void AddFolder()
    {
        PersistentFolders = [.. PersistentFolders, NewFolder.Trim().Replace('/', '\\').Trim('\\')];
        NewFolder = "";
    }

    private bool CanAddFolder() => NewFolder.Trim().Length > 0;

    [RelayCommand]
    private void RemoveFolder(string folder) => PersistentFolders = [.. PersistentFolders.Where(f => f != folder)];

    partial void OnNameChanged(string oldValue, string newValue)
    {
        if (!_ready || IsDeployed)
            return;
        // The folder and the website names follow the project name until the user chooses others.
        if (InstallRoot == ProjectInput.DefaultInstallRoot(oldValue))
            InstallRoot = ProjectInput.DefaultInstallRoot(newValue);
        if (BackendSiteName == ProjectInput.DefaultBackendSite(oldValue))
            BackendSiteName = ProjectInput.DefaultBackendSite(newValue);
        if (FrontendSiteName == ProjectInput.DefaultFrontendSite(oldValue))
            FrontendSiteName = ProjectInput.DefaultFrontendSite(newValue);
    }

    partial void OnSelectedServerChanged(ServerChoice? oldValue, ServerChoice? newValue)
    {
        // Follow the server until the user enters another address.
        if (_ready && IsRemote && newValue is not null && (PublicHost.Length == 0 || PublicHost == oldValue?.Host))
            PublicHost = newValue.Host;
    }

    partial void OnBackendProtocolChanged(WebProtocol value) => OnPropertyChanged(nameof(NeedsCertificate));
    partial void OnFrontendProtocolChanged(WebProtocol value) => OnPropertyChanged(nameof(NeedsCertificate));

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_ready || e.PropertyName is null or nameof(Messages) or nameof(Servers) or nameof(Database) or nameof(Connection))
            return;
        _touched.Add(e.PropertyName);
        Validate();
    }

    private void Validate()
    {
        // The form shows the server as a choice, so its message belongs to that field.
        _issues = [.. ProjectInputValidator.Validate(ToInput(), _otherNames)
            .Select(i => i.Field == nameof(ProjectInput.ServerId) ? i with { Field = nameof(SelectedServer) } : i), .. Database.ValidateSignIn()];
        Database.Show(_issues.Where(i => StepOf(i.Field) == WizardStep.Database), IsDeployed || Database.IsReviewed ? new HashSet<string>() : EmptyDatabaseFields);
        Connection.Show(_issues.Where(i => StepOf(i.Field) == WizardStep.Connection));
        // Do not greet the user with errors about fields they have not reached yet.
        Messages = new FieldMessages(_issues.Where(i => !IsUntouchedAndEmpty(i.Field)));
    }

    private bool IsUntouchedAndEmpty(string field) => !_touched.Contains(field) && field switch
    {
        nameof(Name) => Name.Length == 0,
        nameof(SelectedServer) => true,
        nameof(PublicHost) => PublicHost.Length == 0,
        nameof(CertificateThumbprint) => true,
        _ => false
    };

    private ProjectInput ToInput() => _original with
    {
        Name = Name,
        TargetKind = IsRemote ? TargetKind.Remote : TargetKind.Local,
        // A server that was chosen before switching back to this computer does not count.
        ServerId = IsRemote ? SelectedServer?.Id : null,
        BackendProtocol = BackendProtocol,
        BackendPort = Parse(BackendPort),
        FrontendProtocol = FrontendProtocol,
        FrontendPort = Parse(FrontendPort),
        PublicHost = PublicHost,
        InstallRoot = InstallRoot,
        BackendSiteName = BackendSiteName,
        FrontendSiteName = FrontendSiteName,
        HostName = HostName,
        CertificateThumbprint = CertificateThumbprint,
        OpenFirewall = OpenFirewall,
        EnvironmentName = EnvironmentName,
        Settings = [.. Settings.Select(s => new SettingInput(s.Key, s.IsSecret ? null : s.Value, s.IsSecret ? s.Reference ?? "new" : null))],
        PersistentFolders = [.. PersistentFolders],
        Database = Database.ToInput(),
        Connection = Connection.ToInput(),
        BackendSource = BackendSource,
        FrontendSource = FrontendSource
    };

    private static string Format(int? port) => port?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static int? Parse(string text) => int.TryParse(
        text, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var port) ? port : null;
}

/// <param name="Value">The value, or null for a secret that is already saved.</param>
/// <param name="Reference">Where a saved secret is stored.</param>
public sealed record SettingItem(string Key, string? Value, bool IsSecret, string? Reference)
{
    public string DisplayValue => IsSecret ? SecretMasker.Hidden : Value ?? "";
    public override string ToString() => $"{Key}: {DisplayValue}";
}

/// <summary>A saved server in the drop-down list.</summary>
public sealed record ServerChoice(int Id, string Name, string Host)
{
    // The list shows this text, and screen readers announce it.
    public override string ToString() => Name.Equals(Host, StringComparison.OrdinalIgnoreCase) ? Name : $"{Name} ({Host})";
}

public sealed record FieldMessage(bool IsError, string Text);

/// <summary>Validation messages by field, for binding as Messages[FieldName]. The most severe message wins.</summary>
public sealed class FieldMessages(IEnumerable<ValidationIssue> issues)
{
    private readonly Dictionary<string, FieldMessage> _messages = issues
        .GroupBy(i => i.Field)
        .ToDictionary(g => g.Key, g =>
        {
            var worst = g.MaxBy(i => i.Severity)!;
            return new FieldMessage(worst.Severity == IssueSeverity.Error, $"{worst.Severity}: {worst.Message}");
        });

    public FieldMessage? this[string field] => _messages.GetValueOrDefault(field);
}
