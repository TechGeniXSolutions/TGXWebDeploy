using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;

namespace DeployAgent.App.ViewModels;

/// <summary>Lets the user choose one of the server's certificates, or add a .pfx file to them.</summary>
public sealed partial class CertificatesViewModel(
    ConnectionResolver connections, IServerService servers, IFilePicker files, INotifier notifier, ProjectFormViewModel form) : ObservableObject
{
    private ServerParameter? _server;

    [ObservableProperty] public partial IReadOnlyList<CertificateChoice> Items { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Warning))]
    public partial CertificateChoice? Selected { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand), nameof(ReloadCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty] public partial string Error { get; private set; } = "";

    /// <summary>The password of the .pfx file to import. It is used once and not saved.</summary>
    [ObservableProperty] public partial string ImportPassword { get; set; } = "";

    public string Warning => Selected is not { } choice ? ""
        : choice.IsSelfSigned ? "Warning: This certificate is self-signed. Browsers show a security warning, and the frontend cannot reach the backend until each visitor's computer trusts it."
        : !choice.Matches(form.PublicHost) ? $"Warning: This certificate was not issued for {form.PublicHost}. Browsers will show a security warning."
        : "";

    private bool IsIdle => !IsBusy;

    /// <summary>Loads the certificates unless they are already known for this server.</summary>
    public Task EnsureLoadedAsync()
    {
        if (IsBusy || _server == form.Server)
            return Task.CompletedTask;
        return ReloadAsync();
    }

    /// <summary>Updates the warning after the public host changed.</summary>
    public void Refresh() => OnPropertyChanged(nameof(Warning));

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task ReloadAsync() => RunAsync(LoadAsync);

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ImportAsync()
    {
        if (files.PickOpenFile("Choose a certificate file", "Certificates with private key|*.pfx;*.p12") is not { } path)
            return;
        await RunAsync(async connection =>
        {
            form.CertificateThumbprint = await servers.ImportCertificateAsync(connection, path, ImportPassword);
            await LoadAsync(connection);
            notifier.Notify(NotificationKind.Success, "Certificate added", form.Server.Name);
        });
    }

    private async Task LoadAsync(TargetConnection connection)
    {
        Items = [.. (await servers.GetCertificatesAsync(connection)).Select(c => new CertificateChoice(c))];
        Selected = Items.FirstOrDefault(i => i.Thumbprint.Equals(form.CertificateThumbprint, StringComparison.OrdinalIgnoreCase));
        if (Selected is null && form.CertificateThumbprint.Length > 0)
        {
            Error = "The certificate used before is no longer on the server, or it has expired. Choose another one.";
            form.CertificateThumbprint = "";
        }
        else if (Items.Count == 0)
        {
            Error = "This server has no certificate that a website can use. Add a .pfx file below.";
        }
    }

    private async Task RunAsync(Func<TargetConnection, Task> work)
    {
        (IsBusy, Error, _server) = (true, "", form.Server);
        try
        {
            await work(await connections.ResolveAsync(form.Server.ServerId));
        }
        catch (Exception ex) when (ex is TargetException or CredentialUnavailableException or System.IO.IOException)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedChanged(CertificateChoice? value)
    {
        if (value is not null)
            form.CertificateThumbprint = value.Thumbprint;
    }
}

public sealed class CertificateChoice(ServerCertificate certificate)
{
    public string Thumbprint => certificate.Thumbprint;
    public bool IsSelfSigned => certificate.IsSelfSigned;

    /// <summary>Whether browsers accept the certificate for a host. A wildcard covers exactly one level.</summary>
    public bool Matches(string host) => certificate.DnsNames.Any(name => name.Equals(host.Trim(), StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("*.") && host.Contains('.') && host.Trim()[host.Trim().IndexOf('.')..].Equals(name[1..], StringComparison.OrdinalIgnoreCase)));

    // The list shows this text, and screen readers announce it.
    public override string ToString() => $"{certificate.Name} (until {certificate.Expires}{(IsSelfSigned ? ", self-signed" : "")})";
}
