using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using Microsoft.Extensions.Logging;

namespace DeployAgent.Core.Targets;

/// <param name="Where">Which computer to run the command on.</param>
public sealed record CommandHelp(string Where, string Command);

/// <summary>The outcome of a connection test, with what to do about a failure.</summary>
public sealed record ConnectionReport(
    CheckState State, string Title, string Detail, IReadOnlyList<CommandHelp> Commands, string? Technical = null)
{
    public bool IsConnected => State != CheckState.Failed;
    public bool HasCommands => Commands.Count > 0;
    public bool HasTechnical => !string.IsNullOrEmpty(Technical);

    /// <summary>Thumbprint of the certificate that the server showed, when the user can choose to accept it.</summary>
    public string? AcceptableCertificate { get; init; }
}

public sealed record FeatureChange(bool RestartNeeded);

public sealed record PackageInstall(int ExitCode)
{
    public bool RestartNeeded => ExitCode is 3010 or 1641;
}

public interface IServerService
{
    Task<ConnectionReport> TestConnectionAsync(TargetConnection connection, CancellationToken ct = default);
    Task<PrerequisiteFacts> GetFactsAsync(TargetConnection connection, CancellationToken ct = default);
    Task<FeatureChange> EnableIisFeaturesAsync(TargetConnection connection, IReadOnlyList<string> features, CancellationToken ct = default);

    Task<IReadOnlyList<ServerCertificate>> GetCertificatesAsync(TargetConnection connection, CancellationToken ct = default);

    /// <summary>Counts the websites that run on the server, or returns 0 without IIS.</summary>
    Task<int> CountWebsitesAsync(TargetConnection connection, CancellationToken ct = default);

    /// <summary>Adds a .pfx file to the server's certificates and returns its thumbprint.</summary>
    Task<string> ImportCertificateAsync(TargetConnection connection, string path, string password, CancellationToken ct = default);

    /// <summary>Copies an installer that the user downloaded to the target and runs it there.</summary>
    /// <param name="upload">Reports the copy as a ratio from 0 to 1.</param>
    Task<PackageInstall> InstallAsync(TargetConnection connection, PrerequisiteFix package, string installerPath,
        IProgress<double>? upload = null, CancellationToken ct = default);
}

/// <summary>A certificate that a website on the server can use.</summary>
public sealed record ServerCertificate(string Thumbprint, string Name, IReadOnlyList<string> DnsNames, string Expires, bool IsSelfSigned);

public sealed class ServerService(ITargetExecutorFactory executors, ILogger<ServerService> logger) : IServerService
{
    public async Task<ConnectionReport> TestConnectionAsync(TargetConnection connection, CancellationToken ct = default)
    {
        try
        {
            await using var executor = executors.Create(connection);
            var server = await executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo, ct: ct);
            logger.LogInformation(LogEvents.Success, "Connected to {Server} ({Windows})", server.ComputerName, server.WindowsName);
            var detail = $"{server.ComputerName}: {server.WindowsName}, PowerShell {server.PowerShellVersion}.";
            return server.IsAdministrator
                ? new(CheckState.Passed, "Connected", $"{detail} The account has administrator rights.", [])
                : new(CheckState.Warning, "Connected, but not as an administrator", $"{detail} Deploying needs an administrator account.", []);
        }
        catch (TargetException ex)
        {
            logger.LogWarning("Could not connect to {Server}: {Reason}", connection.DisplayName, ex.Message);
            return ConnectionHelp.Explain(connection, ex);
        }
    }

    public async Task<PrerequisiteFacts> GetFactsAsync(TargetConnection connection, CancellationToken ct = default)
    {
        await using var executor = executors.Create(connection);
        return await executor.RunAsync<PrerequisiteFacts>(TargetScript.GetPrerequisites, ct: ct);
    }

    public async Task<FeatureChange> EnableIisFeaturesAsync(
        TargetConnection connection, IReadOnlyList<string> features, CancellationToken ct = default)
    {
        logger.LogInformation("Enabling IIS features on {Server}: {Features}", connection.DisplayName, string.Join(", ", features));
        await using var executor = executors.Create(connection);
        var change = await executor.RunAsync<FeatureChange>(TargetScript.EnableIisFeatures,
            new Dictionary<string, object?> { ["FeatureNames"] = features.ToArray() }, ct: ct);
        logger.LogInformation(LogEvents.Success, "Enabled IIS features on {Server}", connection.DisplayName);
        return change;
    }

    private sealed record CertificateList(IReadOnlyList<ServerCertificate> Certificates);
    private sealed record ImportedCertificate(string Thumbprint);

    public async Task<IReadOnlyList<ServerCertificate>> GetCertificatesAsync(TargetConnection connection, CancellationToken ct = default)
    {
        await using var executor = executors.Create(connection);
        return (await executor.RunAsync<CertificateList>(TargetScript.GetCertificates, ct: ct)).Certificates;
    }

    public async Task<int> CountWebsitesAsync(TargetConnection connection, CancellationToken ct = default)
    {
        await using var executor = executors.Create(connection);
        return (await OtherSites.ReadAsync(executor, [], ct)).Count(s => s.IsRunning);
    }

    public async Task<string> ImportCertificateAsync(TargetConnection connection, string path, string password, CancellationToken ct = default)
    {
        await using var executor = executors.Create(connection);
        await using var file = await executor.UploadFileAsync(path, ct: ct);
        var result = await executor.RunAsync<ImportedCertificate>(TargetScript.ImportCertificate,
            new Dictionary<string, object?> { ["Path"] = file.TargetPath, ["Password"] = password }, ct: ct);
        logger.LogInformation(LogEvents.Success, "Added a certificate to {Server}", connection.DisplayName);
        return result.Thumbprint;
    }

    public async Task<PackageInstall> InstallAsync(TargetConnection connection, PrerequisiteFix package, string installerPath,
        IProgress<double>? upload = null, CancellationToken ct = default)
    {
        var (kind, repair) = package switch
        {
            PrerequisiteFix.InstallHostingBundle => ("HostingBundle", false),
            PrerequisiteFix.RepairHostingBundle => ("HostingBundle", true),
            PrerequisiteFix.InstallUrlRewrite => ("UrlRewrite", false),
            _ => throw new ArgumentOutOfRangeException(nameof(package))
        };
        await using var executor = executors.Create(connection);
        await using var file = await executor.UploadFileAsync(installerPath, upload, ct);
        logger.LogInformation("Running {Installer} on {Server}", Path.GetFileName(installerPath), connection.DisplayName);
        var result = await executor.RunAsync<PackageInstall>(TargetScript.InstallPackage,
            new Dictionary<string, object?> { ["Path"] = file.TargetPath, ["Kind"] = kind, ["Repair"] = repair }, ct: ct);
        logger.LogInformation(LogEvents.Success, "Installed {Installer} on {Server}", Path.GetFileName(installerPath), connection.DisplayName);
        return result;
    }
}

/// <summary>A website that does not belong to the deployment.</summary>
public sealed record OtherSite(string Name, string State, string PoolState)
{
    public bool IsRunning => State == "Started" && PoolState == "Started";
}

public static class OtherSites
{
    private sealed record SiteList(IReadOnlyList<OtherSite> Sites);

    public static async Task<IReadOnlyList<OtherSite>> ReadAsync(ITargetExecutor executor, IReadOnlyList<string> own, CancellationToken ct) =>
        (await executor.RunAsync<SiteList>(TargetScript.GetOtherSites, new Dictionary<string, object?> { ["Names"] = own.ToArray() }, ct: ct).ConfigureAwait(false)).Sites;
}

/// <summary>Plain-language explanations for connection failures, with the exact commands to fix them.</summary>
public static class ConnectionHelp
{
    public static ConnectionReport Explain(TargetConnection connection, TargetException error)
    {
        var host = connection.Host;
        ConnectionReport Failed(string title, string detail, params CommandHelp[] commands) =>
            new(CheckState.Failed, title, detail, commands, error.Message) { AcceptableCertificate = error.Certificate };

        return error.Problem switch
        {
            _ when connection.Kind == TargetKind.Local =>
                Failed("Windows PowerShell did not work on this computer", "The technical details below say why."),
            TargetProblem.NameNotFound =>
                Failed("Server name not found", $"This computer cannot find \"{host}\" on the network. Check the spelling, or use the IP address."),
            TargetProblem.Unreachable =>
                Failed("The server does not answer",
                    $"Nothing answers on port {connection.Port}. Remote management may be off, or a firewall may block the port. "
                    + "To turn it on, run this in PowerShell as administrator.", EnableRemoting(connection)),
            TargetProblem.CertificateNotTrusted =>
                Failed("The server's certificate is not trusted",
                    "The connection is encrypted, but this computer cannot confirm that it reached the right server. Install a trusted certificate on "
                    + "the server. Or compare the thumbprint in the technical details with the one that this command shows on the server. Only if they are the same, "
                    + "accept the certificate when you edit the server.", ShowThumbprints),
            TargetProblem.CertificateChanged =>
                Failed("The server has another certificate than the accepted one",
                    "Nothing was sent. The certificate may have been renewed, but someone could also be posing as your server. Compare the thumbprint in the "
                    + "technical details with the one that this command shows on the server before you accept the new certificate.", ShowThumbprints),
            TargetProblem.ConnectionLost =>
                Failed("The connection to the server was lost", "Check the network, and whether the server is running. Then try again."),
            TargetProblem.HostNotTrusted =>
                Failed("Windows does not allow this connection yet",
                    "Outside a domain, a plain HTTP connection cannot verify the server. HTTPS is the safer choice. To use HTTP anyway, allow this one "
                    + "server by running this in PowerShell as administrator.",
                    new CommandHelp("On this computer",
                        $"Start-Service WinRM\nSet-Item WSMan:\\localhost\\Client\\TrustedHosts -Value {Quote(host)} -Concatenate -Force")),
            TargetProblem.AccessDenied =>
                Failed("Sign-in was refused",
                    "Check the user name and password. Use SERVER\\name for an account on that server, or DOMAIN\\name for a domain account. "
                    + "The account must be an administrator there."),
            _ => Failed("The connection failed", "The technical details below say why.")
        };
    }

    private static readonly CommandHelp ShowThumbprints = new("On the server", @"Get-ChildItem Cert:\LocalMachine\My | Format-List Subject, NotAfter, Thumbprint");

    private static CommandHelp EnableRemoting(TargetConnection connection)
    {
        if (!connection.UseHttps)
            return new("On the server", "Enable-PSRemoting -Force");
        var port = connection.Port;
        return new("On the server",
            $"""
            Enable-PSRemoting -Force
            $cert = New-SelfSignedCertificate -DnsName {Quote(connection.Host)} -CertStoreLocation Cert:\LocalMachine\My
            New-Item -Path WSMan:\localhost\Listener -Transport HTTPS -Address * -Port {port} -CertificateThumbPrint $cert.Thumbprint -Force
            New-NetFirewallRule -DisplayName 'WinRM over HTTPS ({port})' -Direction Inbound -Protocol TCP -LocalPort {port} -Action Allow
            """);
    }

    private static string Quote(string value) => $"'{value.Replace("'", "''")}'";
}
