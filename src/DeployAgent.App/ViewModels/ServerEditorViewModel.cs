using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Core.Validation;
using Microsoft.Extensions.Logging;

namespace DeployAgent.App.ViewModels;

/// <summary>The form behind the New server and Edit server dialog.</summary>
public sealed partial class ServerEditorViewModel(
    IServerRepository serverStore, CredentialVault vault, IServerService servers, IDialogService dialogs, INotifier notifier,
    StatusMonitor monitor, ILogger<ServerEditorViewModel> logger) : ObservableObject, IDialogViewModel
{
    private const string HttpPort = "5985";
    private const string HttpsPort = "5986";

    private static readonly IReadOnlyDictionary<string, string> FieldLabels = new Dictionary<string, string>
    {
        [nameof(Name)] = "Name",
        [nameof(Host)] = "Network name or IP address",
        [nameof(Port)] = "WinRM port",
        [nameof(UserName)] = "User name",
        [nameof(Password)] = "Password"
    };

    private readonly HashSet<string> _touched = [];
    private List<string> _otherNames = [];
    private ServerInput _original = new();
    private string _savedUserName = "";
    private bool _ready;

    public event EventHandler? CloseRequested;

    /// <summary>The id of the saved server, or null while nothing was saved.</summary>
    public int? SavedId { get; private set; }

    public string Title => _original.Id is null ? "New server" : $"Edit {_original.Name}";

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Host { get; set; } = "";
    [ObservableProperty] public partial string Port { get; set; } = "";
    [ObservableProperty] public partial bool UseHttps { get; set; }

    /// <summary>Thumbprint of the certificate that the user accepted, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAcceptedCertificate))]
    public partial string AcceptedCertificate { get; private set; } = "";
    public bool HasAcceptedCertificate => AcceptedCertificate.Length > 0;
    [ObservableProperty] public partial string UserName { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";

    [ObservableProperty] public partial string SignInHelp { get; private set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAcceptCertificate))]
    public partial ConnectionReport? Report { get; private set; }
    public bool CanAcceptCertificate => Report?.AcceptableCertificate is not null;
    [ObservableProperty] public partial FieldMessages Messages { get; private set; } = new([]);

    /// <summary>Why Save is disabled, or empty when it is available.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string SaveBlockedReason { get; private set; } = "";

    /// <summary>Fills the form. Pass null to create a server.</summary>
    public async Task LoadAsync(int? serverId)
    {
        _otherNames = [.. (await serverStore.ListAsync()).Where(s => s.Id != serverId).Select(s => s.Name)];
        _original = serverId is { } id
            ? await serverStore.GetInputAsync(id) ?? throw new InvalidOperationException("This server no longer exists.")
            : new ServerInput();

        Name = _original.Name;
        Host = _original.Host;
        UseHttps = _original.UseHttps;
        Port = _original.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        AcceptedCertificate = _original.AcceptedCertificate;
        SignInHelp = "Leave both empty to sign in with your own Windows account.";
        if (serverId is { } saved && await serverStore.GetCredentialReferenceAsync(saved) is { } reference)
        {
            var credential = await vault.GetAsync(reference);
            UserName = _savedUserName = credential?.UserName ?? "";
            SignInHelp = credential is null
                ? "The saved password belongs to another Windows user or computer. Enter it again."
                : "A password is saved. To change it, type a new one.";
        }
        _ready = true;
        Validate();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_ready || e.PropertyName is null or nameof(Messages) or nameof(SaveBlockedReason) or nameof(SignInHelp) or nameof(Report) or nameof(CanAcceptCertificate))
            return;
        _touched.Add(e.PropertyName);
        // Any change except the name makes an earlier connection test meaningless.
        if (e.PropertyName != nameof(Name))
            Report = null;
        Validate();
    }

    // The certificate belongs to one server. Another address needs a new decision.
    partial void OnHostChanged(string value) => ForgetCertificateOfOtherServer();
    partial void OnPortChanged(string value) => ForgetCertificateOfOtherServer();

    private void ForgetCertificateOfOtherServer()
    {
        if (_ready)
            AcceptedCertificate = "";
    }

    /// <summary>Accepts exactly the certificate that the last test showed, and tests again.</summary>
    [RelayCommand]
    private async Task AcceptCertificateAsync()
    {
        if (Report?.AcceptableCertificate is not { } thumbprint)
            return;
        AcceptedCertificate = thumbprint;
        await TestConnectionCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void ForgetCertificate() => AcceptedCertificate = "";

    partial void OnUseHttpsChanged(bool value)
    {
        // Follow the standard port for the chosen transport unless the user typed their own.
        if (_ready && Port == (value ? HttpPort : HttpsPort))
            Port = value ? HttpsPort : HttpPort;
    }

    /// <summary>
    /// Whether the user gave a sign-in that differs from the saved one. A changed address counts too: a saved password
    /// must never go to a server it was not typed for.
    /// </summary>
    private bool HasNewSignIn
    {
        get
        {
            var input = ToInput();
            var moved = (input.Host.Trim(), input.Port, input.UseHttps) != (_original.Host, _original.Port, _original.UseHttps);
            return UserName.Trim() != _savedUserName || Password.Length > 0 || (moved && _savedUserName.Length > 0);
        }
    }

    private void Validate()
    {
        List<ValidationIssue> issues = [.. ServerInputValidator.Validate(ToInput(), _otherNames), .. ValidateSignIn()];
        // Do not greet the user with errors about fields they have not reached yet.
        Messages = new FieldMessages(issues.Where(i => _touched.Contains(i.Field)
            || !(i.Field == nameof(Name) && Name.Length == 0 || i.Field == nameof(Host) && Host.Length == 0)));
        SaveBlockedReason = issues.FirstOrDefault(i => i.Severity == IssueSeverity.Error) is { } error
            ? $"To save, complete \"{FieldLabels[error.Field]}\": {error.Message}"
            : "";
        TestConnectionCommand.NotifyCanExecuteChanged();
    }

    private IEnumerable<ValidationIssue> ValidateSignIn()
    {
        if (!HasNewSignIn)
            yield break;
        if (UserName.Trim().Length == 0 && Password.Length > 0)
            yield return new(nameof(UserName), IssueSeverity.Error, "Enter the user name for this password.");
        if (UserName.Trim().Length > 0 && Password.Length == 0)
            yield return new(nameof(Password), IssueSeverity.Error, "Enter the password for this account and server.");
    }

    private bool CanTestConnection() => !ServerInputValidator.Validate(ToInput(), []).Concat(ValidateSignIn())
        .Any(i => i.Severity == IssueSeverity.Error && i.Field != nameof(Name));

    /// <summary>Tests what is in the form, before anything is saved.</summary>
    [RelayCommand(CanExecute = nameof(CanTestConnection), IncludeCancelCommand = true)]
    private async Task TestConnectionAsync(CancellationToken ct)
    {
        Report = null;
        try
        {
            var input = ToInput();
            TargetCredential? credential = null;
            if (HasNewSignIn)
                credential = NewCredential();
            else if (_original.Id is { } id && await serverStore.GetCredentialReferenceAsync(id, ct) is { } reference)
                credential = await vault.GetAsync(reference, ct) ?? throw new CredentialUnavailableException();
            var report = await servers.TestConnectionAsync(new TargetConnection(
                TargetKind.Remote, input.Host.Trim(), input.Port!.Value, input.UseHttps, input.AcceptedCertificate, credential), ct);
            // The user may have changed the form while the test ran.
            if (ToInput() with { Name = "" } == input with { Name = "" })
                Report = report;
        }
        catch (CredentialUnavailableException)
        {
            Report = new ConnectionReport(CheckState.Failed, "Password needed", SignInHelp, []);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool CanSave() => SaveBlockedReason.Length == 0;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        try
        {
            CredentialChange? change = null;
            if (HasNewSignIn)
                change = new(NewCredential() is { } credential ? await vault.SaveAsync(credential) : null);
            SavedId = await serverStore.SaveAsync(ToInput(), change);
        }
        catch (DuplicateServerException ex)
        {
            await vault.CleanUpAsync();
            await dialogs.ShowErrorAsync("Server not saved", ex.Message);
            return;
        }
        await vault.CleanUpAsync();
        logger.LogInformation(LogEvents.Success, "Saved server {Server}", Name.Trim());
        notifier.Notify(NotificationKind.Success, "Server saved", Name.Trim());
        monitor.RequestRefresh();
        Close();
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (SaveCommand.IsRunning)
            return;
        if ((ToInput() == _original && !HasNewSignIn) || await dialogs.ConfirmAsync("Unsaved changes", "Close this window and lose your changes?"))
            Close();
    }

    private void Close()
    {
        TestConnectionCancelCommand.Execute(null);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private TargetCredential? NewCredential() => UserName.Trim() is { Length: > 0 } user ? new TargetCredential(user, Password) : null;

    private ServerInput ToInput() => new()
    {
        Id = _original.Id,
        Name = Name,
        Host = Host,
        Port = int.TryParse(Port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null,
        UseHttps = UseHttps,
        AcceptedCertificate = UseHttps ? AcceptedCertificate : ""
    };
}
