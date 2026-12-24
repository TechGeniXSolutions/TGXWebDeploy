using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Databases;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Core.Validation;

namespace DeployAgent.App.ViewModels;

public sealed record SchemaChoice(SchemaMode Mode, string Label)
{
    // The list shows this text, and screen readers announce it.
    public override string ToString() => Label;
}

/// <summary>The project's database details, on the wizard's Database step.</summary>
public sealed partial class DatabaseFormViewModel(CredentialVault vault, IDatabaseProvider provider, IFilePicker files) : ObservableObject
{
    private DatabaseInput _original = new();
    private string _savedAdminUser = "";
    private string? _generatedPassword;
    private bool _isDeployed;
    private bool _ready;

    public IReadOnlyList<SchemaChoice> SchemaChoices { get; } =
    [
        new(SchemaMode.None, "Nothing; the tables are there, or the app creates them"),
        new(SchemaMode.SqlScript, "Run a SQL script (.sql)"),
        new(SchemaMode.MigrationBundle, "Run an EF Core migration bundle (efbundle.exe)"),
        new(SchemaMode.RestoreBackup, "Restore a backup (.bak)")
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSkipped), nameof(IsNew), nameof(IsExisting), nameof(IsUsed), nameof(NeedsConfirmation))]
    public partial DatabaseMode Mode { get; set; }

    public bool IsSkipped { get => Mode == DatabaseMode.Skip; set { if (value) Mode = DatabaseMode.Skip; } }
    public bool IsNew { get => Mode == DatabaseMode.CreateNew; set { if (value) Mode = DatabaseMode.CreateNew; } }
    public bool IsExisting { get => Mode == DatabaseMode.UseExisting; set { if (value) Mode = DatabaseMode.UseExisting; } }
    public bool IsUsed => Mode != DatabaseMode.Skip;

    [ObservableProperty] public partial string AdminServer { get; set; } = "";
    [ObservableProperty] public partial string AdminUser { get; set; } = "";
    [ObservableProperty] public partial string AdminPassword { get; set; } = "";
    [ObservableProperty] public partial bool TrustServerCertificate { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSource), nameof(IsRestore), nameof(IsFileOnThisComputer), nameof(NeedsConfirmation), nameof(SourceLabel))]
    public partial SchemaChoice? Schema { get; set; }
    [ObservableProperty] public partial string SchemaSource { get; set; } = "";
    [ObservableProperty] public partial bool BackupFirst { get; set; }

    /// <summary>The name that the user types to allow a restore over an existing database.</summary>
    [ObservableProperty] public partial string ConfirmedName { get; set; } = "";

    [ObservableProperty] public partial string RuntimeServer { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesWindows))]
    public partial bool UsesSqlLogin { get; set; }
    public bool UsesWindows { get => !UsesSqlLogin; set => UsesSqlLogin = !value; }

    [ObservableProperty] public partial string RuntimeLogin { get; set; } = "";
    [ObservableProperty] public partial string RuntimeAccount { get; set; } = "";
    [ObservableProperty] public partial string RuntimePassword { get; set; } = "";
    [ObservableProperty] public partial bool AllowSchemaChanges { get; set; }
    [ObservableProperty] public partial string ConnectionStringKey { get; set; } = "";

    /// <summary>The connection strings that the published backend mentions.</summary>
    [ObservableProperty] public partial IReadOnlyList<string> KeySuggestions { get; private set; } = [];

    [ObservableProperty] public partial string AdminHelp { get; private set; } = "";
    [ObservableProperty] public partial FieldMessages Messages { get; private set; } = new([]);
    [ObservableProperty] public partial ConnectionReport? Report { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> KnownDatabases { get; private set; } = [];
    [ObservableProperty] public partial string? KnownDatabase { get; set; }

    public bool HasSource => Schema is { Mode: not SchemaMode.None };
    public bool IsRestore => Schema?.Mode == SchemaMode.RestoreBackup;
    public bool IsFileOnThisComputer => HasSource && !IsRestore;
    public string SourceLabel => IsRestore ? "Backup file, as the database server sees it" : "File on this computer";

    /// <summary>A restore may replace a database that already exists.</summary>
    public bool NeedsConfirmation => IsUsed && IsRestore && (IsExisting || _isDeployed);

    /// <summary>Properties that say something about the form itself and are not the user's input.</summary>
    private static readonly HashSet<string> Outputs =
        [nameof(Messages), nameof(Report), nameof(AdminHelp), nameof(KnownDatabases), nameof(KnownDatabase), nameof(KeySuggestions)];

    private static readonly HashSet<string> ConnectionFields =
        [nameof(AdminServer), nameof(AdminUser), nameof(AdminPassword), nameof(TrustServerCertificate)];

    /// <summary>Raised when the user changed something.</summary>
    public event EventHandler? Edited;

    public async Task LoadAsync(DatabaseInput input, bool isDeployed)
    {
        _isDeployed = isDeployed;
        // Restoring a backup is for the first deployment. Doing it again by default would delete everything since then.
        if (isDeployed && input.Schema == SchemaMode.RestoreBackup)
            input = input with { Schema = SchemaMode.None, SchemaSource = "" };
        _original = input;
        Mode = input.Mode;
        AdminServer = input.AdminServer;
        TrustServerCertificate = input.TrustServerCertificate;
        Name = input.Name;
        Schema = SchemaChoices.First(c => c.Mode == input.Schema);
        SchemaSource = input.SchemaSource;
        BackupFirst = input.BackupFirst;
        RuntimeServer = input.RuntimeServer;
        UsesSqlLogin = input.RuntimeAuthentication == RuntimeAuthentication.SqlLogin;
        (RuntimeLogin, RuntimeAccount) = UsesSqlLogin ? (input.RuntimeLogin, "") : ("", input.RuntimeLogin);
        AllowSchemaChanges = input.AllowSchemaChanges;
        ConnectionStringKey = input.ConnectionStringKey;
        AdminHelp = "Used only by GenixDeploy, never given to the backend. Leave both empty to sign in with your own Windows account.";
        if (input.AdminCredentialReference is { } reference)
        {
            var credential = await vault.GetAsync(reference);
            AdminUser = _savedAdminUser = credential?.UserName ?? "";
            AdminHelp = credential is null
                ? "The saved password belongs to another Windows user or computer. Enter it again."
                : "A password is saved. To change it, type a new one.";
        }
        _ready = true;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_ready || e.PropertyName is null || Outputs.Contains(e.PropertyName))
            return;
        if (ConnectionFields.Contains(e.PropertyName))
            (Report, KnownDatabases) = (null, []);
        TestConnectionCommand.NotifyCanExecuteChanged();
        Edited?.Invoke(this, EventArgs.Empty);
    }

    partial void OnKnownDatabaseChanged(string? value)
    {
        if (value is not null)
            Name = value;
    }

    /// <summary>Offers names for a project that has none yet.</summary>
    public void Suggest(string projectName, IReadOnlyList<string> keys)
    {
        KeySuggestions = keys;
        if (keys.Count > 0 && !_isDeployed && ConnectionStringKey == new DatabaseInput().ConnectionStringKey && !keys.Contains(ConnectionStringKey))
            ConnectionStringKey = keys[0];
        if (Name.Length == 0)
            Name = projectName.Trim();
        if (RuntimeLogin.Length == 0)
            RuntimeLogin = $"{projectName.Trim().Replace(' ', '_')}_app";
    }

    /// <summary>The user has been on the step, so empty fields can be marked.</summary>
    public bool IsReviewed { get; set; }

    public void Show(IEnumerable<ValidationIssue> issues, IReadOnlySet<string> untouched) =>
        Messages = new FieldMessages(issues.Where(i => !untouched.Contains(i.Field)).Select(i => i with { Field = i.Field["Database.".Length..] }));

    // ---- Sign-ins ----

    /// <summary>A saved password belongs to one server and must never go to another one.</summary>
    private bool HasNewAdminSignIn => AdminUser.Trim() != _savedAdminUser || AdminPassword.Length > 0
        || (_savedAdminUser.Length > 0 && !AdminServer.Trim().Equals(_original.AdminServer, StringComparison.OrdinalIgnoreCase));

    /// <summary>The login's saved password can be used again only for the same login.</summary>
    private bool KeepsRuntimePassword => RuntimePassword.Length == 0 && _original.RuntimeCredentialReference is not null
        && _original.RuntimeAuthentication == RuntimeAuthentication.SqlLogin && RuntimeLogin.Trim() == _original.RuntimeLogin;

    public IEnumerable<ValidationIssue> ValidateSignIn()
    {
        if (!IsUsed)
            yield break;
        if (HasNewAdminSignIn && AdminUser.Trim().Length == 0 && AdminPassword.Length > 0)
            yield return new(DatabaseInputValidator.Field(nameof(AdminUser)), IssueSeverity.Error, "Enter the user name for this password.");
        if (HasNewAdminSignIn && AdminUser.Trim().Length > 0 && AdminPassword.Length == 0)
            yield return new(DatabaseInputValidator.Field(nameof(AdminPassword)), IssueSeverity.Error, "Enter the password for this account and server.");
        if (NeedsConfirmation && ConfirmedName.Length > 0 && ConfirmedName != Name.Trim())
            yield return new(DatabaseInputValidator.Field(nameof(ConfirmedName)), IssueSeverity.Error, "This is not the name of the database.");
    }

    private async Task<DatabaseConnection> CreateAdminConnectionAsync()
    {
        DatabaseLogin? login = null;
        if (HasNewAdminSignIn)
        {
            login = AdminUser.Trim().Length > 0 ? new DatabaseLogin(AdminUser.Trim(), AdminPassword) : null;
        }
        else if (_original.AdminCredentialReference is { } reference)
        {
            var saved = await vault.GetAsync(reference)
                ?? throw new DeploymentException("The saved password for the database server belongs to another Windows user or computer. Enter it again on the Database step.");
            login = new DatabaseLogin(saved.UserName, saved.Password);
        }
        return new DatabaseConnection(AdminServer.Trim(), login, TrustServerCertificate);
    }

    private bool CanTestConnection() => AdminServer.Trim().Length > 0 && !ValidateSignIn().Any();

    [RelayCommand(CanExecute = nameof(CanTestConnection), IncludeCancelCommand = true)]
    private async Task TestConnectionAsync(CancellationToken ct)
    {
        Report = null;
        DatabaseConnection? connection = null;
        try
        {
            connection = await CreateAdminConnectionAsync();
            var server = await provider.GetServerAsync(connection, ct);
            var databases = await provider.ListDatabasesAsync(connection, ct);
            if (AdminServer.Trim() != connection.Server)
                return;
            KnownDatabases = databases;
            var mode = server.WindowsOnly ? "It accepts Windows accounts only, so the backend must use Windows authentication." : "It accepts Windows accounts and SQL logins.";
            Report = server is { CanCreateDatabases: true, CanManageLogins: true }
                ? new(CheckState.Passed, "Connected", $"{server.Name}, SQL Server {server.Version}. {mode}", [])
                : new(CheckState.Warning, "Connected, but with limited rights", $"{server.Name}. This account may not create databases or logins. {mode}", []);
        }
        catch (DatabaseException ex)
        {
            var (title, detail) = DatabaseHelp.Explain(ex, connection!);
            Report = new(CheckState.Failed, title, detail, [], ex.Message);
        }
        catch (DeploymentException ex)
        {
            Report = new(CheckState.Failed, "Password needed", ex.Message, []);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void Browse()
    {
        var filter = Schema?.Mode == SchemaMode.SqlScript ? "SQL scripts|*.sql|All files|*.*" : "Migration bundles|*.exe";
        if (files.PickOpenFile("Choose a file", filter) is { } path)
            SchemaSource = path;
    }

    // ---- Results ----

    /// <summary>What will be saved. A sign-in that is not stored yet shows as "new", so that it counts as a change.</summary>
    public DatabaseInput ToInput() => !IsUsed ? _original with { Mode = DatabaseMode.Skip } : new DatabaseInput
    {
        Mode = Mode,
        AdminServer = AdminServer,
        AdminCredentialReference = !HasNewAdminSignIn ? _original.AdminCredentialReference : AdminUser.Trim().Length > 0 ? "new" : null,
        TrustServerCertificate = TrustServerCertificate,
        Name = Name,
        Schema = Schema?.Mode ?? SchemaMode.None,
        SchemaSource = SchemaSource,
        BackupFirst = BackupFirst,
        RuntimeServer = RuntimeServer,
        RuntimeAuthentication = UsesSqlLogin ? RuntimeAuthentication.SqlLogin : RuntimeAuthentication.Windows,
        RuntimeLogin = UsesSqlLogin ? RuntimeLogin : RuntimeAccount,
        RuntimeCredentialReference = !UsesSqlLogin ? null : KeepsRuntimePassword ? _original.RuntimeCredentialReference : "new",
        AllowSchemaChanges = AllowSchemaChanges,
        ConnectionStringKey = ConnectionStringKey
    };

    /// <summary>The untouched state, for telling whether the user changed something.</summary>
    public DatabaseInput Original => _original;

    /// <summary>Stores new passwords and returns the input with their references.</summary>
    public async Task<DatabaseInput> SaveSignInsAsync()
    {
        var input = ToInput();
        if (input.AdminCredentialReference == "new")
            input = input with { AdminCredentialReference = await vault.SaveAsync(new TargetCredential(AdminUser.Trim(), AdminPassword)) };
        if (input.RuntimeCredentialReference == "new")
            input = input with { RuntimeCredentialReference = await vault.SaveValueAsync(NewRuntimePassword()) };
        return input;
    }

    /// <summary>Call after the input was saved, so that the form compares with it from now on.</summary>
    public void Accept(DatabaseInput saved)
    {
        _ready = false;
        (_original, _savedAdminUser, AdminPassword, RuntimePassword, _generatedPassword) = (saved, AdminUser.Trim(), "", "", null);
        _ready = true;
    }

    // A password that is not typed is generated once, so that the review and the deployment use the same one.
    private string NewRuntimePassword() => RuntimePassword.Length > 0 ? RuntimePassword : _generatedPassword ??= PasswordGenerator.Create();

    /// <exception cref="DeploymentException">A saved password cannot be read.</exception>
    public async Task<DatabaseRequest?> CreateRequestAsync(string environmentName)
    {
        if (!IsUsed)
            return null;
        var password = "";
        if (UsesSqlLogin)
        {
            password = !KeepsRuntimePassword ? NewRuntimePassword() : await vault.GetValueAsync(_original.RuntimeCredentialReference!)
                ?? throw new DeploymentException("The saved password of the backend's login belongs to another Windows user or computer. Enter a new one on the Database step.");
        }
        return new DatabaseRequest(Mode, Name.Trim(), await CreateAdminConnectionAsync())
        {
            Schema = Schema?.Mode ?? SchemaMode.None,
            SchemaSource = SchemaSource.Trim().Trim('"'),
            BackupFirst = BackupFirst,
            OverwriteConfirmed = NeedsConfirmation && ConfirmedName == Name.Trim(),
            RuntimeServer = RuntimeServer.Trim() is { Length: > 0 } server ? server : AdminServer.Trim(),
            RuntimeAuthentication = UsesSqlLogin ? RuntimeAuthentication.SqlLogin : RuntimeAuthentication.Windows,
            RuntimeAccount = (UsesSqlLogin ? RuntimeLogin : RuntimeAccount).Trim(),
            RuntimePassword = password,
            AllowSchemaChanges = AllowSchemaChanges,
            EnvironmentName = environmentName
        };
    }
}
