using System.Globalization;
using DeployAgent.Core.Databases;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using Microsoft.Extensions.Logging;

namespace DeployAgent.Core.Deployment;

public sealed class DeploymentEngine(
    IDeploymentPlanner planner, ITargetExecutorFactory executors, IDeploymentRecorder recorder, IDeploymentVerifier verifier, ISecretMasker masker, TimeProvider time,
    ILogger<DeploymentEngine> logger) : IDeploymentEngine
{
    private static readonly TimeSpan ReconnectPatience = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReconnectPause = TimeSpan.FromSeconds(5);

    private sealed record LockResult(bool Acquired);

    public async Task<IReadOnlyList<PlannedStep>> PreviewAsync(DeploymentRequest request, CancellationToken ct = default)
    {
        await using var executor = executors.Create(request.Connection);
        var context = new DeploymentContext(request, executor, NewVersion());
        var plan = new List<PlannedStep>();
        foreach (var step in planner.CreateSteps(request))
        {
            var check = await step.CheckAsync(context, ct).ConfigureAwait(false);
            plan.Add(new PlannedStep(step.Id, step.Title, check));
            // Later steps can depend on what is missing here, for example on IIS.
            if (check.Problem is not null)
                break;
        }
        return plan;
    }

    public async Task<DeploymentOutcome> RunAsync(DeploymentRequest request, IProgress<DeploymentUpdate> progress,
        Func<IReadOnlyList<HealthResult>, Task<bool>> keepDespiteProblems, CancellationToken ct = default)
    {
        var steps = planner.CreateSteps(request);
        var version = NewVersion();
        var id = await recorder.StartAsync(request, version, steps).ConfigureAwait(false);
        var run = new Run(id, recorder, progress, masker, time, logger);
        // One session for the whole run: it also holds the lock on the target, which ends with it.
        await using var executor = executors.Create(request.Connection);
        var context = new DeploymentContext(request, executor, version, id);
        var started = new List<IDeploymentStep>();
        IDeploymentStep? current = null;
        IReadOnlyList<HealthResult> health = [];

        try
        {
            await run.LogAsync(DeploymentLogLevel.Information, $"Deploying {request.ProjectName} to {request.ServerName} as release {version}").ConfigureAwait(false);
            if (!(await executor.RunAsync<LockResult>(TargetScript.AcquireDeploymentLock, ct: ct).ConfigureAwait(false)).Acquired)
                throw new DeploymentException("Another deployment is running on this server. Wait until it is finished, then try again.");

            // Find every problem before the first change.
            var checks = new Dictionary<IDeploymentStep, StepCheck>();
            foreach (var step in steps)
            {
                current = step;
                var check = checks[step] = await step.CheckAsync(context, ct).ConfigureAwait(false);
                if (check.Problem is not null)
                    throw new DeploymentException(check.Problem);
                foreach (var warning in check.Warnings ?? [])
                    await run.LogAsync(DeploymentLogLevel.Warning, warning).ConfigureAwait(false);
            }

            foreach (var step in steps)
            {
                ct.ThrowIfCancellationRequested();
                current = step;
                if (checks[step].Action == PlannedAction.NoChange)
                {
                    await run.SetStatusAsync(step, StepStatus.Skipped).ConfigureAwait(false);
                    continue;
                }
                var start = time.GetTimestamp();
                await run.SetStatusAsync(step, StepStatus.Running).ConfigureAwait(false);
                started.Add(step);
                await step.ExecuteAsync(context, run.ReporterFor(step), ct).ConfigureAwait(false);
                await run.SetStatusAsync(step, StepStatus.Succeeded, time.GetElapsedTime(start)).ConfigureAwait(false);
            }

            current = null;
            await run.LogAsync(DeploymentLogLevel.Information, "Testing the websites").ConfigureAwait(false);
            health = [.. (await verifier.VerifyAsync(context, run.Report, ct).ConfigureAwait(false)).Select(run.Mask)];
            foreach (var result in health)
                await run.LogAsync(result).ConfigureAwait(false);
            var broken = health.Where(h => h.State == CheckState.Failed).ToList();
            if (broken.Count > 0)
            {
                var summary = $"The websites do not work: {string.Join("; ", broken.Select(b => $"{b.Title}: {b.Detail}"))}.";
                if (!await keepDespiteProblems(health).WaitAsync(ct).ConfigureAwait(false))
                    throw new DeploymentException(summary);
                await run.LogAsync(DeploymentLogLevel.Warning, $"Release {version} was kept although the websites do not work").ConfigureAwait(false);
                await recorder.CompleteAsync(id, DeploymentStatus.NeedsAttention).ConfigureAwait(false);
                return new DeploymentOutcome(id, version, DeploymentStatus.NeedsAttention, null, summary) { Health = health };
            }

            await recorder.CompleteAsync(id, DeploymentStatus.Succeeded).ConfigureAwait(false);
            await run.LogAsync(DeploymentLogLevel.Information, $"Release {version} is deployed", success: true).ConfigureAwait(false);
            return new DeploymentOutcome(id, version, DeploymentStatus.Succeeded) { Health = health };
        }
        catch (Exception ex)
        {
            var cancelled = ex is OperationCanceledException && ct.IsCancellationRequested;
            var error = cancelled ? "The deployment was cancelled." : masker.Mask(ex.Message);
            await run.LogAsync(cancelled ? DeploymentLogLevel.Warning : DeploymentLogLevel.Error,
                current is null || cancelled ? error : $"{current.Title}: {error}").ConfigureAwait(false);
            if (ex is not (OperationCanceledException or DeploymentException or TargetException or DatabaseException))
                logger.LogError(ex, "Unexpected error in {Step}", current?.Title ?? "the deployment");
            if (current is not null)
                await run.SetStatusAsync(current, StepStatus.Failed, error: error).ConfigureAwait(false);

            var isReachable = ex is not TargetException { Problem: TargetProblem.ConnectionLost } || started.Count == 0 || await ReconnectAsync(context, run).ConfigureAwait(false);
            var clean = isReachable
                ? await RollBackAsync(context, started, current, run).ConfigureAwait(false)
                : await GiveUpAsync(started, current, run).ConfigureAwait(false);
            var status = cancelled ? DeploymentStatus.Cancelled : DeploymentStatus.Failed;
            await recorder.CompleteAsync(id, status).ConfigureAwait(false);
            return new DeploymentOutcome(id, version, status, current?.Title, error, !clean) { KeptChanges = [.. run.KeptChanges], Health = health };
        }
    }

    /// <summary>
    /// Waits until the server answers again. The lost session still holds the lock there for a few minutes, which keeps
    /// other deployments away while this one is undone.
    /// </summary>
    private async Task<bool> ReconnectAsync(DeploymentContext context, Run run)
    {
        await run.LogAsync(DeploymentLogLevel.Warning, "The connection was lost. Trying to reach the server again, to undo the changes").ConfigureAwait(false);
        var start = time.GetTimestamp();
        while (true)
        {
            try
            {
                await context.Executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo).ConfigureAwait(false);
                await run.LogAsync(DeploymentLogLevel.Information, "The server answers again").ConfigureAwait(false);
                return true;
            }
            catch (TargetException) when (time.GetElapsedTime(start) < ReconnectPatience)
            {
                await Task.Delay(ReconnectPause, time).ConfigureAwait(false);
            }
            catch (TargetException)
            {
                return false;
            }
        }
    }

    /// <summary>Records what is left behind on a server that cannot be reached.</summary>
    private static async Task<bool> GiveUpAsync(List<IDeploymentStep> started, IDeploymentStep? failed, Run run)
    {
        await run.LogAsync(DeploymentLogLevel.Error, "The server could not be reached, so nothing was undone. Started steps: "
            + string.Join(", ", started.Select(s => s.Title)) + ". Deploy again when the server answers.").ConfigureAwait(false);
        foreach (var step in started.Where(s => s != failed))
            await run.SetStatusAsync(step, StepStatus.RollbackFailed, error: "The server could not be reached").ConfigureAwait(false);
        return false;
    }

    /// <summary>Undoes the started steps, newest first. One failure does not stop the others.</summary>
    private static async Task<bool> RollBackAsync(DeploymentContext context, List<IDeploymentStep> started, IDeploymentStep? failed, Run run)
    {
        var clean = true;
        foreach (var step in started.AsEnumerable().Reverse())
        {
            try
            {
                await run.LogAsync(DeploymentLogLevel.Information, $"Undoing: {step.Title}").ConfigureAwait(false);
                // The user's cancellation must not interrupt the clean-up.
                await step.RollbackAsync(context, run.ReporterFor(step), CancellationToken.None).ConfigureAwait(false);
                // The step that failed keeps that status, so the history shows where it went wrong.
                if (step != failed)
                    await run.SetStatusAsync(step, StepStatus.RolledBack).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                clean = false;
                await run.LogAsync(DeploymentLogLevel.Error, $"Could not undo {step.Title}: {ex.Message}").ConfigureAwait(false);
                await run.SetStatusAsync(step, StepStatus.RollbackFailed, error: ex.Message).ConfigureAwait(false);
            }
        }
        return clean;
    }

    private string NewVersion() => time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    /// <summary>Sends every event of one run to the database, the log and the screen.</summary>
    private sealed class Run(
        int id, IDeploymentRecorder recorder, IProgress<DeploymentUpdate> progress, ISecretMasker masker, TimeProvider time, ILogger logger)
    {
        private readonly Lock _lock = new();
        private Task _logging = Task.CompletedTask;

        public List<string> KeptChanges { get; } = [];

        public async Task SetStatusAsync(IDeploymentStep step, StepStatus status, TimeSpan? duration = null, string? error = null)
        {
            await recorder.UpdateStepAsync(id, step.Id, status, duration, error is null ? null : masker.Mask(error)).ConfigureAwait(false);
            progress.Report(new DeploymentUpdate(step.Id, status));
        }

        public Task LogAsync(DeploymentLogLevel level, string message, bool success = false)
        {
            var entry = new DeploymentLogEntry(time.GetUtcNow().UtcDateTime, level, masker.Mask(message));
            var logLevel = level switch
            {
                DeploymentLogLevel.Error => LogLevel.Error,
                DeploymentLogLevel.Warning => LogLevel.Warning,
                _ => LogLevel.Information
            };
            logger.Log(logLevel, success ? LogEvents.Success : default, "{Message}", entry.Message);
            progress.Report(new DeploymentUpdate(null, Log: entry));
            // Steps can log from callbacks, so queue the writes to keep them in order.
            lock (_lock)
                return _logging = WriteAsync(_logging, entry);
        }

        public Task LogAsync(HealthResult result)
        {
            var text = $"{result.Title}: {result.Detail}{(result.Help is null || result.State == CheckState.Passed ? "" : $"\n{result.Help}")}";
            return LogAsync(result.State switch
            {
                CheckState.Failed => DeploymentLogLevel.Error,
                CheckState.Warning => DeploymentLogLevel.Warning,
                _ => DeploymentLogLevel.Information
            }, text, result.State == CheckState.Passed);
        }

        public void Report(HealthResult result) => progress.Report(new DeploymentUpdate(null, Health: Mask(result)));

        /// <summary>Event logs can quote connection strings.</summary>
        public HealthResult Mask(HealthResult result) =>
            result with { Detail = masker.Mask(result.Detail), Help = result.Help is null ? null : masker.Mask(result.Help) };

        private async Task WriteAsync(Task previous, DeploymentLogEntry entry)
        {
            await previous.ConfigureAwait(false);
            await recorder.LogAsync(id, entry).ConfigureAwait(false);
        }

        public IStepReporter ReporterFor(IDeploymentStep step) => new Reporter(this, step);

        private sealed class Reporter(Run run, IDeploymentStep step) : IStepReporter
        {
            public void Log(string message) => _ = run.LogAsync(DeploymentLogLevel.Information, message);
            public void Progress(double ratio) => run.Report(step, ratio);
            public void KeepsChange(string note)
            {
                run.KeptChanges.Add(note);
                _ = run.LogAsync(DeploymentLogLevel.Warning, note);
            }

            public Task SaveUndoStateAsync(string state) => run.SaveUndoStateAsync(step, state);
        }

        private void Report(IDeploymentStep step, double ratio) => progress.Report(new DeploymentUpdate(step.Id, Progress: ratio));
        private Task SaveUndoStateAsync(IDeploymentStep step, string state) => recorder.SaveUndoStateAsync(id, step.Id, state);
    }
}

/// <summary>A problem that is already explained in plain language.</summary>
public sealed class DeploymentException(string message) : Exception(message);
