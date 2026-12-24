using DeployAgent.Core.Databases;
using DeployAgent.Core.Models;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Targets;

namespace DeployAgent.Core.Deployment;

/// <summary>Everything a deployment needs, fixed before it starts.</summary>
public sealed record DeploymentRequest(
    int ProjectId, string ProjectName, string ServerName, TargetConnection Connection, string InstallRoot,
    PackageSource Backend, BackendInfo BackendInfo, PackageSource Frontend, FrontendInfo FrontendInfo)
{
    public required SiteSettings BackendSite { get; init; }
    public required SiteSettings FrontendSite { get; init; }

    /// <summary>The backend's settings, as environment variables of its application pool. Values can be secret.</summary>
    public IReadOnlyList<IisVariable> Variables { get; init; } = [];

    /// <summary>Folders of the backend whose files survive new releases, such as "uploads".</summary>
    public IReadOnlyList<string> PersistentFolders { get; init; } = [];
    public bool OpenFirewall { get; init; }

    /// <summary>The database part, or null when the project has none.</summary>
    public DatabaseRequest? Database { get; init; }

    /// <summary>What changes in the deployed copy of the frontend.</summary>
    public IReadOnlyList<string> FrontendDetails { get; init; } = [];
    public ContentCheck? ContentCheck { get; init; }

    /// <summary>The backend's own address for health checks, or empty.</summary>
    public string HealthPath { get; init; } = "";

    /// <summary>The frontend's address, when browsers call the backend directly; null when the web server passes calls on.</summary>
    public string? CorsOrigin { get; init; }
    public string CorsKey { get; init; } = "";
    public string CorsTestPath { get; init; } = "/";

    /// <summary>The path that the frontend's website passes on to the backend, or null.</summary>
    public string? ProxyPath { get; init; }
    public bool AllowServerProxy { get; init; }

    // The addresses that browsers use.
    public string BackendUrl { get; init; } = "";
    public string FrontendUrl { get; init; } = "";

    // The generated text would show the values of the settings.
    public override string ToString() => $"{ProjectName} to {ServerName}";
}

/// <param name="Name">The name of the website and of its application pool.</param>
/// <param name="HostName">Limits the website to this host name; empty accepts every name.</param>
public sealed record SiteSettings(string Name, WebProtocol Protocol, int Port, string HostName = "", string? CertificateThumbprint = null);

public enum PlannedAction { Create, Update, NoChange, Check }

/// <param name="Details">What will change, in plain language.</param>
/// <param name="Warnings">Things the user should know that do not stop the deployment.</param>
/// <param name="Problem">Why the step cannot run, or null.</param>
public sealed record StepCheck(
    PlannedAction Action, IReadOnlyList<string> Details, IReadOnlyList<string>? Warnings = null, string? Problem = null);

public sealed record PlannedStep(string Id, string Title, StepCheck Check);

/// <summary>What the steps of one deployment share.</summary>
public sealed class DeploymentContext(DeploymentRequest request, ITargetExecutor executor, string version, int deploymentId = 0)
{
    public DeploymentRequest Request => request;
    public ITargetExecutor Executor => executor;

    /// <summary>The name of the new release folders, such as 20260102-030405.</summary>
    public string Version => version;

    /// <summary>The record of this deployment, or 0 during a preview.</summary>
    public int DeploymentId => deploymentId;

    /// <summary>The server's other websites as they were before the first change.</summary>
    public IReadOnlyList<OtherSite> OtherSites { get; set; } = [];

    public string BackendRelease => $@"{request.InstallRoot}\backend\releases\{version}";
    public string FrontendRelease => $@"{request.InstallRoot}\frontend\releases\{version}";
}

public interface IStepReporter
{
    void Log(string message);

    /// <param name="ratio">From 0 to 1.</param>
    void Progress(double ratio);

    /// <summary>
    /// Saves what is needed to undo the step. Call this before making the change, so that the record is right even if the
    /// app is closed in the middle. It must not contain secrets.
    /// </summary>
    Task SaveUndoStateAsync(string state);

    /// <summary>Tells the user about a change that a rollback cannot undo.</summary>
    void KeepsChange(string note);
}

/// <summary>One change on the target. A new instance is used for every run.</summary>
public interface IDeploymentStep
{
    string Id { get; }
    string Title { get; }

    /// <summary>
    /// Compares the target with the wanted state. Must not change anything. All steps are checked before the first one
    /// executes, so a step can keep what it found for its execution and rollback.
    /// </summary>
    Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct);

    Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct);

    /// <summary>Undoes only what this step changed in this run. Also called when the step itself failed halfway.</summary>
    Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct);
}

/// <summary>Decides which steps a deployment has, in order.</summary>
public interface IDeploymentPlanner
{
    IReadOnlyList<IDeploymentStep> CreateSteps(DeploymentRequest request);
}

/// <summary>News about a running deployment. Only the values that changed are set.</summary>
public sealed record DeploymentUpdate(
    string? StepId, StepStatus? Status = null, double? Progress = null, DeploymentLogEntry? Log = null, HealthResult? Health = null);

public sealed record DeploymentLogEntry(DateTime TimestampUtc, DeploymentLogLevel Level, string Message);

public sealed record DeploymentOutcome(
    int DeploymentId, string Version, DeploymentStatus Status, string? FailedStep = null, string? Error = null, bool RollbackIncomplete = false)
{
    /// <summary>Changes that stay although the deployment was undone.</summary>
    public IReadOnlyList<string> KeptChanges { get; init; } = [];

    /// <summary>The results of the tests after the deployment.</summary>
    public IReadOnlyList<HealthResult> Health { get; init; } = [];
}

public interface IDeploymentEngine
{
    /// <summary>Lists what a deployment would change, without changing anything. The list ends at the first problem.</summary>
    Task<IReadOnlyList<PlannedStep>> PreviewAsync(DeploymentRequest request, CancellationToken ct = default);

    /// <summary>
    /// Runs all steps. When one fails or the run is cancelled, undoes the completed ones in reverse order. The outcome is
    /// returned, not thrown.
    /// </summary>
    /// <param name="keepDespiteProblems">Asks the user whether to keep a deployment whose websites do not work. False undoes it.</param>
    Task<DeploymentOutcome> RunAsync(DeploymentRequest request, IProgress<DeploymentUpdate> progress,
        Func<IReadOnlyList<HealthResult>, Task<bool>> keepDespiteProblems, CancellationToken ct = default);
}

/// <summary>Keeps the record of a deployment up to date while it runs.</summary>
public interface IDeploymentRecorder
{
    /// <returns>The id of the new record.</returns>
    Task<int> StartAsync(DeploymentRequest request, string version, IReadOnlyList<IDeploymentStep> steps);
    Task UpdateStepAsync(int deploymentId, string stepId, StepStatus status, TimeSpan? duration = null, string? error = null);
    Task SaveUndoStateAsync(int deploymentId, string stepId, string state);
    Task LogAsync(int deploymentId, DeploymentLogEntry entry);
    Task CompleteAsync(int deploymentId, DeploymentStatus status);

    /// <summary>Marks deployments that were still running when the app was closed or crashed.</summary>
    Task<int> MarkInterruptedAsync();
}
