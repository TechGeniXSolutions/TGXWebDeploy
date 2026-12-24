using DeployAgent.Core.Models;

namespace DeployAgent.Core.Targets;

public sealed record TargetCredential(string UserName, string Password)
{
    // Keep the password out of logs and error messages.
    public override string ToString() => UserName;
}

/// <summary>Everything needed to reach a target. Without a credential, the current Windows account signs in.</summary>
/// <param name="AcceptedCertificate">Thumbprint of the one certificate to accept although it cannot be verified, or empty.</param>
public sealed record TargetConnection(
    TargetKind Kind, string Host, int Port, bool UseHttps, string AcceptedCertificate = "", TargetCredential? Credential = null)
{
    public static readonly TargetConnection Local = new(TargetKind.Local, "localhost", 0, false);
    public string DisplayName => Kind == TargetKind.Local ? "This computer" : Host;
}

/// <summary>The scripts that can run on a target. Each is an embedded .ps1 file with the same name.</summary>
public enum TargetScript
{
    GetServerInfo, GetPrerequisites, EnableIisFeatures, InstallPackage, StartUpload, AddUploadChunk, CompleteUpload, RemoveUpload,
    AcquireDeploymentLock, GetReleaseState, ExtractPackage, RemoveRelease,
    GetIisState, SetIisState, TestPorts, SetFolders, RestoreFolders, LinkFolders, GetFirewallRules, SetFirewallRules,
    GetCertificates, ImportCertificate, GetMachineAccount, TestDatabaseConnection,
    RequestUrl, GetHostingEvents, GetProxyState, SetProxyState, GetOtherSites
}

/// <summary>Runs scripts on a target. Local and remote targets behave the same.</summary>
public interface ITargetExecutor : IAsyncDisposable
{
    /// <summary>Runs a script and returns its result object.</summary>
    /// <param name="parameters">Bound as script parameters; never inserted into script text.</param>
    /// <param name="log">Receives progress messages from the script.</param>
    /// <exception cref="TargetException">The target could not be reached or the script failed.</exception>
    Task<T> RunAsync<T>(TargetScript script, IReadOnlyDictionary<string, object?>? parameters = null,
        IProgress<string>? log = null, CancellationToken ct = default);

    /// <summary>Copies a file to a private folder on the target and verifies it. Dispose the result to delete the copy.</summary>
    Task<IUploadedFile> UploadFileAsync(string localPath, IProgress<double>? progress = null, CancellationToken ct = default);
}

public interface IUploadedFile : IAsyncDisposable
{
    /// <summary>The path as seen on the target.</summary>
    string TargetPath { get; }
}

public interface ITargetExecutorFactory
{
    ITargetExecutor Create(TargetConnection connection);
}

public enum TargetProblem { ScriptFailed, NameNotFound, Unreachable, ConnectionLost, CertificateNotTrusted, CertificateChanged, HostNotTrusted, AccessDenied, ConnectionFailed }

public sealed class TargetException(TargetProblem problem, string message, Exception? inner = null) : Exception(message, inner)
{
    public TargetProblem Problem { get; } = problem;

    /// <summary>Thumbprint of a certificate that was refused, but that the user may choose to accept.</summary>
    public string? Certificate { get; init; }
}
