using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;

namespace DeployAgent.App.ViewModels;

/// <summary>Shows every change before anything happens.</summary>
public sealed partial class ReviewViewModel(IDeploymentEngine engine) : ObservableObject
{
    private CancellationTokenSource? _running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlockedReason))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlockedReason))]
    public partial IReadOnlyList<PlannedItem> Items { get; private set; } = [];

    /// <summary>Why the plan could not be made, or null.</summary>
    [ObservableProperty] public partial ConnectionReport? Problem { get; private set; }

    public string BlockedReason => IsBusy ? "Comparing with the server…"
        : Problem is not null || Items.Count == 0 ? "The server could not be compared. See above."
        : Items.Any(i => i.HasProblem) ? "To deploy, solve the problem shown above."
        : "";

    /// <param name="createRequest">Builds the request; this can fail when a saved password cannot be read.</param>
    public async Task LoadAsync(Func<Task<DeploymentRequest>> createRequest)
    {
        _running?.Cancel();
        var running = _running = new CancellationTokenSource();
        (Items, Problem, IsBusy) = ([], null, true);
        TargetConnection? connection = null;
        try
        {
            var request = await createRequest();
            connection = request.Connection;
            var plan = await engine.PreviewAsync(request, running.Token);
            Items = [.. plan.Select(s => new PlannedItem(s))];
        }
        catch (OperationCanceledException)
        {
        }
        catch (CredentialUnavailableException ex)
        {
            Problem = new ConnectionReport(CheckState.Failed, "Password needed", ex.Message, []);
        }
        catch (DeploymentException ex)
        {
            Problem = new ConnectionReport(CheckState.Failed, "The deployment cannot be prepared", ex.Message, []);
        }
        catch (TargetException ex)
        {
            Problem = ex.Problem == TargetProblem.ScriptFailed
                ? new ConnectionReport(CheckState.Failed, "That did not work", ex.Message, [])
                : ConnectionHelp.Explain(connection!, ex);
        }
        finally
        {
            if (_running == running)
                IsBusy = false;
        }
    }

    public void Cancel() => _running?.Cancel();
}

public sealed class PlannedItem(PlannedStep step)
{
    public string Title => step.Title;
    public string Action => HasProblem ? "Blocked" : step.Check.Action switch
    {
        PlannedAction.Create => "Create",
        PlannedAction.Update => "Update",
        PlannedAction.Check => "Check",
        _ => "No change"
    };
    public IReadOnlyList<string> Details => step.Check.Details;
    public IReadOnlyList<string> Warnings => step.Check.Warnings ?? [];
    public string? Problem => step.Check.Problem;
    public bool HasProblem => Problem is not null;
    public CheckState State => HasProblem ? CheckState.Failed : Warnings.Count > 0 ? CheckState.Warning
        : step.Check.Action == PlannedAction.NoChange ? CheckState.Passed : CheckState.Info;
    public string Glyph => State == CheckState.Info ? "\uE710" : CheckItem.GlyphFor(State);
}

/// <summary>Runs a deployment and shows it live.</summary>
public sealed partial class DeployViewModel(
    IDeploymentEngine engine, IDeploymentPlanner planner, StatusMonitor monitor, StatusViewModel status, INotifier notifier,
    IUiDispatcher dispatcher, ILinkOpener links) : ObservableObject
{
    private CancellationTokenSource? _running;
    private TaskCompletionSource<bool>? _decision;

    public ObservableCollection<HealthItem> Health { get; } = [];
    public ObservableCollection<DeployStepItem> Steps { get; } = [];
    public ObservableCollection<LogEntry> Log { get; } = [];

    [ObservableProperty] public partial bool IsRunning { get; private set; }

    /// <summary>The result, or null while running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogText))]
    public partial ConnectionReport? Result { get; private set; }

    [ObservableProperty] public partial bool HasFailed { get; private set; }

    /// <summary>The new release is in place, whether or not it works.</summary>
    [ObservableProperty] public partial bool IsDeployed { get; private set; }
    [ObservableProperty] public partial bool HasHealth { get; private set; }

    /// <summary>The websites do not work, and the user has to choose between keeping and undoing the deployment.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(KeepCommand), nameof(UndoCommand))]
    public partial bool IsDeciding { get; private set; }
    [ObservableProperty] public partial string FrontendUrl { get; private set; } = "";
    [ObservableProperty] public partial string BackendUrl { get; private set; } = "";

    [RelayCommand]
    private void Open(string url) => links.Open(url);

    /// <summary>The whole log, for the clipboard.</summary>
    public string LogText => string.Join(Environment.NewLine, Log.Select(e => e.ExportText));

    public async Task RunAsync(DeploymentRequest request)
    {
        _running = new CancellationTokenSource();
        Steps.Clear();
        Log.Clear();
        Health.Clear();
        (HasHealth, IsDeciding) = (false, false);
        foreach (var step in planner.CreateSteps(request))
            Steps.Add(new DeployStepItem(step.Id, step.Title));
        (IsRunning, HasFailed, IsDeployed, Result) = (true, false, false, null);
        (FrontendUrl, BackendUrl) = (request.FrontendUrl, request.BackendUrl);
        status.DeploymentText = $"Deploying {request.ProjectName}";
        try
        {
            var outcome = await engine.RunAsync(request, new Updates(this, dispatcher), _ => AskWhetherToKeepAsync(), _running.Token);
            // Let updates that are still queued arrive before the result is shown.
            var drained = new TaskCompletionSource();
            dispatcher.Post(drained.SetResult);
            await drained.Task;
            Finish(request, outcome);
        }
        finally
        {
            // Without a result something unexpected went wrong, which can be tried again.
            HasFailed |= Result is null;
            (IsRunning, IsDeciding) = (false, false);
            status.DeploymentText = StatusViewModel.NoDeployment;
        }
    }

    private Task<bool> AskWhetherToKeepAsync()
    {
        // The engine asks from a background thread. Continuations must not run inside the button's click.
        var decision = _decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() => IsDeciding = true);
        return decision.Task;
    }

    [RelayCommand(CanExecute = nameof(IsDeciding))]
    private void Keep() => Decide(true);

    [RelayCommand(CanExecute = nameof(IsDeciding))]
    private void Undo() => Decide(false);

    private void Decide(bool keep)
    {
        IsDeciding = false;
        _decision?.TrySetResult(keep);
    }

    [RelayCommand]
    public void Cancel()
    {
        IsDeciding = false;
        _running?.Cancel();
    }

    private void Finish(DeploymentRequest request, DeploymentOutcome outcome)
    {
        IsDeployed = outcome.Status is DeploymentStatus.Succeeded or DeploymentStatus.NeedsAttention;
        HasFailed = !IsDeployed;
        var warnings = outcome.Health.Count(h => h.State == CheckState.Warning);
        var undone = outcome.RollbackIncomplete
            ? "Not everything could be undone; the log shows what is left."
            : outcome.KeptChanges.Count > 0 ? $"All other changes were undone. {string.Join(" ", outcome.KeptChanges)}"
            : "Everything this deployment had changed was undone.";
        Result = outcome.Status switch
        {
            DeploymentStatus.Succeeded => new ConnectionReport(CheckState.Passed, $"Release {outcome.Version} is deployed",
                warnings == 0 ? $"Both websites run on {request.ServerName}, and all tests passed."
                    : $"Both websites work on {request.ServerName} itself, but {(warnings == 1 ? "one test needs" : $"{warnings} tests need")} your attention. See below.", []),
            DeploymentStatus.NeedsAttention => new ConnectionReport(CheckState.Warning, $"Release {outcome.Version} was kept, but does not work",
                "The tests below show what is wrong. After fixing the cause, deploy again.", []),
            DeploymentStatus.Cancelled => new ConnectionReport(CheckState.Warning, "The deployment was cancelled", undone, []),
            _ => new ConnectionReport(CheckState.Failed,
                outcome.FailedStep is null ? "The deployment failed" : $"The deployment failed at \"{outcome.FailedStep}\"", $"{outcome.Error} {undone}", [])
        };
        notifier.Notify(outcome.Status switch
        {
            DeploymentStatus.Succeeded => NotificationKind.Success,
            DeploymentStatus.Cancelled or DeploymentStatus.NeedsAttention => NotificationKind.Warning,
            _ => NotificationKind.Error
        }, Result.Title, request.ProjectName);
        if (IsDeployed)
            monitor.RequestRefresh();
    }

    private void Apply(DeploymentUpdate update)
    {
        if (update.Log is { } log)
        {
            Log.Add(new LogEntry(new DateTimeOffset(log.TimestampUtc).ToLocalTime(), log.Level switch
            {
                DeploymentLogLevel.Error => LogKind.Error,
                DeploymentLogLevel.Warning => LogKind.Warning,
                _ => LogKind.Info
            }, log.Message));
        }
        if (update.Health is { } health)
        {
            HasHealth = true;
            var item = new HealthItem(health);
            if (Health.ToList().FindIndex(h => h.Id == health.Id) is >= 0 and var index)
                Health[index] = item;
            else
                Health.Add(item);
        }
        else if (Steps.FirstOrDefault(s => s.Id == update.StepId) is { } step)
        {
            if (update.Status is { } state)
                (step.Status, step.Progress) = (state, 0);
            if (update.Progress is { } ratio)
                step.Progress = ratio;
        }
        else
        {
            return;
        }
        monitor.Report([.. Steps.Select(s => new CheckSnapshot($"deploy:{s.Id}", $"Deploy · {s.Title}",
            new CheckResult(s.State, s.StatusText, s.IsUploading ? s.Progress : null))),
            .. Health.Select(h => new CheckSnapshot($"test:{h.Id}", $"Test · {h.Title}", new CheckResult(h.State, h.Detail)))]);
    }

    private sealed class Updates(DeployViewModel owner, IUiDispatcher dispatcher) : IProgress<DeploymentUpdate>
    {
        public void Report(DeploymentUpdate value) => dispatcher.Post(() => owner.Apply(value));
    }
}

public sealed class HealthItem(HealthResult result)
{
    public string Id => result.Id;
    public string Title => result.Title;
    public string Detail => result.Detail;
    public CheckState State => result.State;
    public string? Help => result.Help;
    public bool HasHelp => Help is not null && State is CheckState.Failed or CheckState.Warning;
    public string Glyph => CheckItem.GlyphFor(State);
}

public sealed partial class DeployStepItem(string id, string title) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(State), nameof(StatusText), nameof(Glyph), nameof(IsUploading))]
    public partial StepStatus Status { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUploading))]
    public partial double Progress { get; set; }

    public bool IsUploading => Status == StepStatus.Running && Progress is > 0 and < 1;

    public CheckState State => Status switch
    {
        StepStatus.Running => CheckState.Running,
        StepStatus.Succeeded or StepStatus.Skipped => CheckState.Passed,
        StepStatus.Failed or StepStatus.RollbackFailed => CheckState.Failed,
        StepStatus.RolledBack => CheckState.Warning,
        _ => CheckState.Info
    };

    public string StatusText => Status switch
    {
        StepStatus.Pending => "Waiting",
        StepStatus.Running => "Running",
        StepStatus.Succeeded => "Done",
        StepStatus.Skipped => "No change needed",
        StepStatus.Failed => "Failed",
        StepStatus.RolledBack => "Undone",
        _ => "Could not be undone"
    };

    public string Glyph => Status == StepStatus.Pending ? "\uE823" : CheckItem.GlyphFor(State);
}
