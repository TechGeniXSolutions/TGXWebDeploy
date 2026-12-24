using DeployAgent.Core.Databases;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Targets;

namespace DeployAgent.Core.Deployment;

public sealed class DeploymentPlanner(
    IPackageBuilder packages, IManagedResourceStore resources, IDatabaseProvider databases, IMigrationBundleRunner bundles) : IDeploymentPlanner
{
    public IReadOnlyList<IDeploymentStep> CreateSteps(DeploymentRequest request)
    {
        List<IDeploymentStep> steps = [new ServerAccessStep()];
        var run = new DatabaseRun();
        if (request.Database is { } check)
            steps.Add(new DatabaseServerStep(check, databases, resources, run));
        steps.Add(new FoldersStep());
        steps.Add(new CopyReleaseStep("backend", request.Backend, request.BackendInfo.TotalBytes, packages,
            request.Backend.AddedFiles.Keys.Select(name => $"{name} is added to the copy")));
        steps.Add(new CopyReleaseStep("frontend", request.Frontend, request.FrontendInfo.TotalBytes, packages, request.FrontendDetails));
        if (request.PersistentFolders.Count > 0)
            steps.Add(new PersistentFoldersStep());
        if (request.ProxyPath is not null)
            steps.Add(new ProxyStep());
        if (request.OpenFirewall)
            steps.Add(new FirewallStep(resources));
        // Schema changes cannot be undone, so they come after everything else that could fail, right before the switch.
        if (request.Database is { } database)
        {
            if (database.Schema != SchemaMode.None && database.BackupFirst)
                steps.Add(new BackupDatabaseStep(database, databases, run));
            steps.Add(new DatabaseSchemaStep(database, databases, bundles, resources, run));
            if (database.RuntimeAuthentication == RuntimeAuthentication.Windows && database.RuntimeAccount.Length == 0)
                steps.Add(new ApplicationPoolStep(resources, run));
            steps.Add(new DatabaseAccessStep(database, databases, resources, run));
            steps.Add(new DatabaseConnectionStep(database, databases));
        }
        steps.Add(new WebsitesStep(resources));
        return steps;
    }
}

/// <summary>Makes sure the server can take the deployment. It changes nothing.</summary>
public sealed class ServerAccessStep : IDeploymentStep
{
    public string Id => "server";
    public string Title => "Check the server";

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        var request = context.Request;
        var facts = await context.Executor.RunAsync<PrerequisiteFacts>(TargetScript.GetPrerequisites, ct: ct).ConfigureAwait(false);
        var results = PrerequisiteEvaluator.Evaluate(facts, request.BackendInfo.Runtime);
        var failed = results.Where(r => r.Result.State == CheckState.Failed).ToList();

        // Both packages and their extracted copies are on the server for a moment.
        var needed = 2 * (request.BackendInfo.TotalBytes + request.FrontendInfo.TotalBytes);
        var blocker = failed.FirstOrDefault(r => r.Id is "administrator" or "windows" or "disk" or "iis" or "hosting-bundle" or "url-rewrite");
        var problem = blocker is not null ? $"{blocker.Name}: {blocker.Result.Detail}. {blocker.Result.Help}"
            : request.InstallRoot.StartsWith(facts.Drive + ":", StringComparison.OrdinalIgnoreCase) && facts.FreeBytes < needed
                ? "There is not enough free disk space on the server for this release."
                : null;
        return new StepCheck(PlannedAction.NoChange, [$"{request.ServerName}: {facts.Server.WindowsName}"],
            [.. failed.Where(r => r != blocker).Select(r => $"{r.Name}: {r.Result.Detail}. The websites cannot run without it.")], problem);
    }

    public Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => Task.CompletedTask;
    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Copies one app into a new release folder. Earlier releases stay as they are.</summary>
/// <param name="part">"backend" or "frontend", which is also the folder name.</param>
/// <param name="changes">How the copy differs from the published files.</param>
public sealed class CopyReleaseStep(string part, PackageSource source, long totalBytes, IPackageBuilder packages, IEnumerable<string>? changes = null) : IDeploymentStep
{
    private sealed record ReleaseState(bool Exists, int OtherReleases);
    private sealed record Extracted(int FileCount);
    private sealed record Removed(bool Existed);

    public string Id => $"copy-{part}";
    public string Title => $"Copy the {part} files";

    private string ReleasePath(DeploymentContext context) => part == "backend" ? context.BackendRelease : context.FrontendRelease;

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        var path = ReleasePath(context);
        var state = await context.Executor.RunAsync<ReleaseState>(TargetScript.GetReleaseState, With(path), ct: ct).ConfigureAwait(false);
        List<string> details = [$"New folder {path}", $"{Size(totalBytes)} from {source.Path}"];
        details.AddRange(changes ?? []);
        if (state.OtherReleases > 0)
            details.Add(state.OtherReleases == 1 ? "1 earlier release is kept" : $"{state.OtherReleases} earlier releases are kept");
        return new StepCheck(PlannedAction.Create, details,
            Problem: state.Exists ? $"The folder {path} already exists. Wait a moment, then try again." : null);
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        var path = ReleasePath(context);
        reporter.Log($"Compressing the {part} files");
        using var package = await packages.BuildAsync(source, ct).ConfigureAwait(false);
        reporter.Log($"Copying {package.FileCount} files to {context.Request.ServerName}");
        await using var file = await context.Executor.UploadFileAsync(package.Path, new Relay(reporter), ct).ConfigureAwait(false);
        await reporter.SaveUndoStateAsync(path).ConfigureAwait(false);
        var result = await context.Executor.RunAsync<Extracted>(TargetScript.ExtractPackage,
            new Dictionary<string, object?> { ["Package"] = file.TargetPath, ["Path"] = path }, ct: ct).ConfigureAwait(false);
        if (result.FileCount != package.FileCount)
            throw new DeploymentException($"Only {result.FileCount} of {package.FileCount} files arrived on the server.");
        reporter.Log($"Created {path}");
    }

    public async Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        var path = ReleasePath(context);
        if ((await context.Executor.RunAsync<Removed>(TargetScript.RemoveRelease, With(path), ct: ct).ConfigureAwait(false)).Existed)
            reporter.Log($"Removed {path}");
    }

    private static Dictionary<string, object?> With(string path) => new() { ["Path"] = path };

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    // Progress<T> would switch threads and could report out of order.
    private sealed class Relay(IStepReporter reporter) : IProgress<double>
    {
        public void Report(double value) => reporter.Progress(value);
    }
}
