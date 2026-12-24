using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using Microsoft.Extensions.Logging;

namespace DeployAgent.App.ViewModels;

/// <param name="ServerId">The saved server, or null for this computer.</param>
public sealed record ServerParameter(int? ServerId, string Name);

/// <summary>Checks whether a server is ready, and helps to install what is missing.</summary>
public sealed partial class ServerViewModel(
    ConnectionResolver connections, IServerService servers, StatusMonitor monitor, IDialogService dialogs, IFilePicker files,
    ILinkOpener links, INotifier notifier, TimeProvider time, ILogger<ServerViewModel> logger) : PageViewModel
{
    private ServerParameter _server = new(null, "");
    private PrerequisiteFacts? _facts;
    private bool _isChanging;

    public override string Title => $"Server check: {ServerName}";
    public string ServerName => _server.Name;
    public override PageAction Action => new("Check _again", CheckCommand);

    [ObservableProperty] public partial IReadOnlyList<PrerequisiteItem> Results { get; private set; } = [];

    /// <summary>Why the server could not be checked, or null.</summary>
    [ObservableProperty] public partial ConnectionReport? Problem { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(FixCommand))]
    public partial string BusyText { get; private set; } = "";

    /// <summary>The upload ratio, or 0 while the length of the work is unknown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoProgress))]
    public partial double Progress { get; private set; }

    /// <summary>Whether the last check reached the server.</summary>
    public bool HasFacts => _facts is not null && Problem is null;
    public bool IsBusy => BusyText.Length > 0;
    public bool HasNoProgress => Progress is 0 or >= 1;
    private bool IsIdle => !IsBusy;

    public override Task OnNavigatedToAsync(object? parameter)
    {
        _server = (ServerParameter)parameter!;
        // Show the page at once; the check reports its own progress.
        CheckCommand.Execute(null);
        return Task.CompletedTask;
    }

    public override async Task<bool> CanLeaveAsync()
    {
        if (_isChanging)
        {
            await dialogs.ShowErrorAsync("Please wait", "The server is being changed. Wait until this step is finished.");
            return false;
        }
        CheckCancelCommand.Execute(null);
        return true;
    }

    [RelayCommand(CanExecute = nameof(IsIdle), IncludeCancelCommand = true)]
    private Task CheckAsync(CancellationToken ct) => RunAsync("Checking the server…", connection => LoadAsync(connection, ct));

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task FixAsync(PrerequisiteItem item)
    {
        if (item.Fix == PrerequisiteFix.EnableIisFeatures)
            await EnableIisAsync();
        else if (item.Fix != PrerequisiteFix.None)
            await InstallAsync(item);
    }

    [RelayCommand]
    private void OpenDownloadPage(PrerequisiteItem item) => links.Open(item.DownloadPage!);

    /// <summary>Says how many websites a change of the whole server can interrupt.</summary>
    private async Task<string> DescribeInterruptionAsync()
    {
        try
        {
            var count = await servers.CountWebsitesAsync(await connections.ResolveAsync(_server.ServerId));
            return count == 0 ? "" : $"\n\nWarning: {(count == 1 ? "The website that runs" : $"All {count} websites that run")} on this server can stop for a moment. Choose a quiet time.";
        }
        catch (Exception ex) when (ex is TargetException or CredentialUnavailableException)
        {
            return "\n\nWarning: Websites on this server can stop for a moment. Choose a quiet time.";
        }
    }

    private async Task EnableIisAsync()
    {
        if (_facts is null)
            return;
        var missing = PrerequisiteEvaluator.MissingFeatures(_facts);
        if (!await dialogs.ConfirmAsync("Enable IIS features",
            $"Enable these Windows features on {ServerName}?\n\n{string.Join("\n", missing)}\n\n"
            + "Windows also enables the features they depend on. This can take several minutes." + await DescribeInterruptionAsync()))
            return;

        await ChangeAsync("Enabling IIS features. This can take several minutes…", async connection =>
        {
            var change = await servers.EnableIisFeaturesAsync(connection, missing);
            NotifyDone("IIS features enabled", change.RestartNeeded);
        });
    }

    private async Task InstallAsync(PrerequisiteItem item)
    {
        var filter = item.Fix == PrerequisiteFix.InstallUrlRewrite ? "Installer|*.msi" : "Installer|*.exe";
        if (files.PickOpenFile($"Choose the {item.Name} installer", filter) is not { } path)
            return;
        if (!await dialogs.ConfirmAsync("Run installer",
            $"Run this installer on {ServerName}?\n\n{System.IO.Path.GetFileName(path)}\n\n"
            + "It runs with administrator rights, and only if Microsoft signed it."
            + await DescribeInterruptionAsync()))
            return;

        await ChangeAsync("Copying the installer…", async connection =>
        {
            var upload = new Progress<double>(ratio =>
            {
                Progress = ratio;
                if (ratio >= 1)
                    BusyText = "Installing. This can take a few minutes…";
            });
            var result = await servers.InstallAsync(connection, item.Fix, path, upload);
            NotifyDone($"{item.Name} installed", result.RestartNeeded);
        });
    }

    private void NotifyDone(string title, bool restartNeeded) => notifier.Notify(
        restartNeeded ? NotificationKind.Warning : NotificationKind.Success, title,
        restartNeeded ? $"Restart {ServerName} to finish." : ServerName);

    /// <summary>Changes the server, then checks it again.</summary>
    private Task ChangeAsync(string busyText, Func<TargetConnection, Task> change) => RunAsync(busyText, async connection =>
    {
        _isChanging = true;
        try
        {
            await change(connection);
        }
        finally
        {
            _isChanging = false;
        }
        (BusyText, Progress) = ("Checking the server…", 0);
        await LoadAsync(connection, CancellationToken.None);
    });

    private async Task RunAsync(string busyText, Func<TargetConnection, Task> work)
    {
        (_facts, BusyText, Progress, Problem) = (null, busyText, 0, null);
        TargetConnection? connection = null;
        try
        {
            connection = await connections.ResolveAsync(_server.ServerId);
            await work(connection);
        }
        catch (OperationCanceledException)
        {
        }
        catch (CredentialUnavailableException ex)
        {
            Problem = new ConnectionReport(CheckState.Failed, "Password needed", ex.Message, []);
        }
        catch (TargetException ex) when (ex.Problem == TargetProblem.ScriptFailed)
        {
            logger.LogError("{Server}: {Error}", ServerName, ex.Message);
            Problem = new ConnectionReport(CheckState.Failed, "That did not work", ex.Message, []);
        }
        catch (TargetException ex)
        {
            logger.LogError("{Server}: {Error}", ServerName, ex.Message);
            Problem = ConnectionHelp.Explain(connection!, ex);
        }
        finally
        {
            (BusyText, Progress) = ("", 0);
        }
    }

    private async Task LoadAsync(TargetConnection connection, CancellationToken ct)
    {
        _facts = await servers.GetFactsAsync(connection, ct);
        var results = PrerequisiteEvaluator.Evaluate(_facts);
        Results = [.. results.Select(r => new PrerequisiteItem(r))];

        var failed = results.Count(r => r.Result.State == CheckState.Failed);
        if (failed == 0)
            logger.LogInformation(Core.LogEvents.Success, "{Server} is ready for deployments", ServerName);
        else
            logger.LogWarning("{Server} needs attention: {Names}", ServerName,
                string.Join(", ", results.Where(r => r.Result.State == CheckState.Failed).Select(r => r.Name)));

        var checkedAt = $"Checked at {time.GetLocalNow():t}.";
        monitor.Report([.. results.Select(r => new CheckSnapshot($"prerequisite:{r.Id}", $"{ServerName} · {r.Name}",
            r.Result with { Help = $"{checkedAt} {r.Result.Help}".TrimEnd() }))]);
    }
}

public sealed class PrerequisiteItem(PrerequisiteResult result)
{
    public string Name => result.Name;
    public CheckState State => result.Result.State;
    public string Detail => result.Result.Detail;
    public string? Help => result.Result.Help;
    public string Glyph => CheckItem.GlyphFor(State);
    public string AccessibleText => $"{Name}: {Detail}. {State}. {Help}";
    public PrerequisiteFix Fix => result.Fix;
    public string? DownloadPage => result.DownloadPage;
    public bool HasFix => Fix != PrerequisiteFix.None;
    public bool HasDownloadPage => DownloadPage is not null && HasFix;
    public string FixText => Fix == PrerequisiteFix.EnableIisFeatures ? "Enable features…" : "Choose installer…";
}
