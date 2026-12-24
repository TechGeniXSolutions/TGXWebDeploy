using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Monitoring;
using DeployAgent.Infrastructure.Monitoring;

namespace DeployAgent.App.ViewModels;

/// <summary>Live checks and clocks for the checks panel and the status bar. One instance for the whole app.</summary>
public sealed partial class StatusViewModel : ObservableObject, IDisposable
{
    private const int MaxVisibleServers = 1;

    private readonly StatusMonitor _monitor;
    private readonly INotifier _notifier;
    private readonly TimeProvider _time;
    private readonly long _started;
    private readonly ITimer _clock;

    public StatusViewModel(StatusMonitor monitor, INotifier notifier, IUiDispatcher dispatcher, TimeProvider time)
    {
        _monitor = monitor;
        _notifier = notifier;
        _time = time;
        _started = time.GetTimestamp();
        Tick();
        Apply(monitor.Current);
        monitor.Updated += _ => dispatcher.Post(() => Apply(monitor.Current));
        monitor.Changed += OnChanged;
        _clock = time.CreateTimer(_ => dispatcher.Post(Tick), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public ObservableCollection<CheckItem> Checks { get; } = [];

    /// <summary>The Windows services shown in the status bar.</summary>
    public ObservableCollection<CheckItem> Processes { get; } = [];
    public ObservableCollection<ClockItem> Servers { get; } = [];

    /// <summary>The clocks that fit in the status bar. The others are listed behind MoreServersText.</summary>
    public IReadOnlyList<ClockItem> VisibleServers => [.. Servers.Take(MaxVisibleServers)];
    public bool HasMoreServers => Servers.Count > MaxVisibleServers;
    public string MoreServersText => $"+{Servers.Count - MaxVisibleServers} more";

    public const string NoDeployment = "No deployment running";

    [ObservableProperty] public partial string DeploymentText { get; set; } = NoDeployment;
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial string OverallText { get; private set; } = "";
    [ObservableProperty] public partial CheckState OverallState { get; private set; }
    [ObservableProperty] public partial string LocalTime { get; private set; } = "";
    [ObservableProperty] public partial string SessionText { get; private set; } = "";
    [ObservableProperty] public partial bool HasNoServers { get; private set; }

    [RelayCommand]
    private Task RefreshAsync() => _monitor.RefreshAsync();

    private void Apply(MonitorSnapshot snapshot)
    {
        Sync(Checks, snapshot.Checks);
        Sync(Processes, [.. snapshot.Checks.Where(c => c.Id is IisCheck.CheckId or SqlServerCheck.CheckId)]);

        if (!Servers.Select(s => s.Name).SequenceEqual(snapshot.Servers.Select(s => s.Name)))
        {
            Servers.Clear();
            foreach (var server in snapshot.Servers)
                Servers.Add(new ClockItem(server.Name));
            OnPropertyChanged(nameof(VisibleServers));
            OnPropertyChanged(nameof(HasMoreServers));
            OnPropertyChanged(nameof(MoreServersText));
        }
        foreach (var (item, clock) in Servers.Zip(snapshot.Servers))
            item.Offset = clock.Offset;
        HasNoServers = Servers.Count == 0;
        UpdateServerClocks();

        int Count(CheckState state) => snapshot.Checks.Count(c => c.Result.State == state);
        var (running, warnings, failed) = (Count(CheckState.Running), Count(CheckState.Warning), Count(CheckState.Failed));
        Summary = string.Join(" · ", new[]
        {
            Part(Count(CheckState.Passed), "passed"), Part(warnings, warnings == 1 ? "warning" : "warnings"),
            Part(failed, "failed"), Part(running, "running")
        }.OfType<string>());
        (OverallState, OverallText) =
            failed > 0 ? (CheckState.Failed, failed == 1 ? "1 check failed" : $"{failed} checks failed")
            : running > 0 || snapshot.Checks.Count == 0 ? (CheckState.Running, "Checking…")
            : warnings > 0 ? (CheckState.Warning, warnings == 1 ? "1 warning" : $"{warnings} warnings")
            : (CheckState.Passed, "All checks passed");

        static string? Part(int count, string label) => count == 0 ? null : $"{count} {label}";
    }

    // Update rows in place, so the list does not flicker or lose its scroll position.
    private static void Sync(ObservableCollection<CheckItem> items, IReadOnlyList<CheckSnapshot> checks)
    {
        if (!items.Select(i => i.Id).SequenceEqual(checks.Select(c => c.Id)))
        {
            items.Clear();
            foreach (var check in checks)
                items.Add(new CheckItem(check.Id, check.Name));
        }
        foreach (var (item, check) in items.Zip(checks))
            item.Result = check.Result;
    }

    private void OnChanged(CheckChange change)
    {
        // The first results only describe the starting point. Notify about what changes after that.
        if (change.Previous is null)
            return;
        var kind = change.Check.Result.State switch
        {
            CheckState.Failed => NotificationKind.Error,
            CheckState.Warning => NotificationKind.Warning,
            CheckState.Passed => NotificationKind.Success,
            _ => NotificationKind.Info
        };
        _notifier.Notify(kind, change.Check.Name, change.Check.Result.Detail);
    }

    private void Tick()
    {
        LocalTime = Format(_time.GetLocalNow());
        var elapsed = _time.GetElapsedTime(_started);
        SessionText = "running · " + (elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}h {elapsed.Minutes:00}m"
            : $"{elapsed.Minutes}m {elapsed.Seconds:00}s");
        UpdateServerClocks();
    }

    private void UpdateServerClocks()
    {
        foreach (var server in Servers)
            server.TimeText = server.Offset is { } offset ? Format(_time.GetLocalNow() + offset) : "time unknown";
    }

    private static string Format(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm:ss");

    public void Dispose() => _clock.Dispose();
}

public sealed partial class CheckItem(string id, string name) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(State), nameof(Detail), nameof(Help), nameof(Progress), nameof(HasProgress), nameof(Glyph), nameof(AccessibleText))]
    public partial CheckResult Result { get; set; } = new(CheckState.Running, "Checking…");

    public CheckState State => Result.State;
    public string Detail => Result.Detail;
    public string? Help => Result.Help;
    public double Progress => Result.Progress ?? 0;
    public bool HasProgress => Result.Progress is not null;
    public string AccessibleText => $"{Name}: {Detail}. {State}. {Help}";

    // Segoe Fluent Icons / Segoe MDL2 Assets.
    public string Glyph => GlyphFor(State);

    public static string GlyphFor(CheckState state) => state switch
    {
        CheckState.Running => "\uE895",
        CheckState.Passed => "\uE930",
        CheckState.Warning => "\uE7BA",
        CheckState.Failed => "\uEA39",
        _ => "\uE946"
    };
}

public sealed partial class ClockItem(string name) : ObservableObject
{
    public string Name { get; } = name;
    public TimeSpan? Offset { get; set; }
    [ObservableProperty] public partial string TimeText { get; set; } = "";
}
