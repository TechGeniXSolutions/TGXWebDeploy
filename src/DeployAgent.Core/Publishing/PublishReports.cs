using DeployAgent.Core.Models;
using DeployAgent.Core.Validation;

namespace DeployAgent.Core.Publishing;

/// <param name="Command">A command that fixes the problem, when there is one.</param>
public sealed record PublishIssue(IssueSeverity Severity, string Message, string? Command = null);

/// <summary>What was found out about the published backend.</summary>
/// <param name="Root">The app's folder inside the source, with forward slashes; empty when it is the source itself.</param>
/// <param name="Runtime">The ASP.NET Core version it needs on the server, or null when it brings its own or this is unknown.</param>
/// <param name="Is32Bit">Whether it must run as a 32-bit process.</param>
/// <param name="WebConfig">The web.config to add to the deployed copy, when the published files have none.</param>
public sealed record BackendInfo(
    string Root, string EntryPoint, Version? Runtime, bool IsSelfContained, bool Is32Bit, long TotalBytes, string? WebConfig)
{
    /// <summary>Environment variables that web.config sets by itself.</summary>
    public IReadOnlyList<string> WebConfigVariables { get; init; } = [];

    /// <summary>The connection strings in appsettings.json, such as ConnectionStrings:DefaultConnection.</summary>
    public IReadOnlyList<string> ConnectionStringKeys { get; init; } = [];
}

/// <summary>What was found out about the published frontend.</summary>
/// <param name="Roots">Every folder with an index.html, best match first. Paths use forward slashes.</param>
public sealed record FrontendInfo(string Root, IReadOnlyList<string> Roots, string? BaseHref, long TotalBytes)
{
    public FrontendClues Clues { get; init; } = FrontendClues.None;

    /// <summary>The name of a script that only this build's start page mentions.</summary>
    public string? Marker { get; init; }
}

public sealed record PublishReport<T>(T? Info, IReadOnlyList<PublishIssue> Issues) where T : class
{
    public bool IsUsable => Info is not null && Issues.All(i => i.Severity != IssueSeverity.Error);
}

/// <summary>Reads publish output, a folder or a .zip, without changing or extracting it.</summary>
public interface IPublishInspector
{
    Task<PublishReport<BackendInfo>> InspectBackendAsync(string path, CancellationToken ct = default);

    /// <param name="root">The folder the user chose, or null to pick the best match.</param>
    Task<PublishReport<FrontendInfo>> InspectFrontendAsync(string path, string? root = null, CancellationToken ct = default);
}

/// <summary>Files to deploy: a folder or .zip, the app's folder inside it, and files to add to the copy.</summary>
public sealed record PackageSource(string Path, string Root, IReadOnlyDictionary<string, string> AddedFiles)
{
    /// <summary>Published files that are left out of the copy.</summary>
    public IReadOnlyList<string> RemovedFiles { get; init; } = [];
}

/// <summary>How the frontend finds its backend, with everything decided.</summary>
public sealed record FrontendConnection(ApiUrlStrategy Strategy, string BackendOrigin)
{
    public string ApiPath { get; init; } = "";
    public string ConfigFile { get; init; } = "";
    public string ConfigKey { get; init; } = "";
    public IReadOnlyList<string> Origins { get; init; } = [];
    public string ProxyPath { get; init; } = "";
    /// <summary>The backend's address as the web server itself reaches it.</summary>
    public string ProxyTarget { get; init; } = "";
    public string ApiUrl => BackendOrigin + ApiPath;
}

/// <summary>A deployed file that must contain a text.</summary>
public sealed record ContentCheck(string File, string Text);

/// <param name="Details">What is changed in the copy, for the review.</param>
public sealed record ConnectedFrontend(PackageSource Package, IReadOnlyList<string> Details, ContentCheck? Check);

public interface IFrontendConnector
{
    /// <summary>Works out which files of the deployed copy change. The published files stay as they are.</summary>
    /// <exception cref="Deployment.DeploymentException">The published files no longer fit the chosen way.</exception>
    Task<ConnectedFrontend> ConnectAsync(string path, FrontendInfo info, FrontendConnection connection, CancellationToken ct = default);
}

public interface IPackageBuilder
{
    /// <summary>Compresses the files into a private temporary .zip. Dispose the result to delete it.</summary>
    Task<IPackage> BuildAsync(PackageSource source, CancellationToken ct = default);

    /// <summary>Deletes packages that a crash left behind. Call this at startup only.</summary>
    void RemoveLeftovers();
}

public interface IPackage : IDisposable
{
    string Path { get; }
    int FileCount { get; }
}
