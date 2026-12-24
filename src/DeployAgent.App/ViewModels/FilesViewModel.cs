using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Validation;

namespace DeployAgent.App.ViewModels;

/// <summary>Asks for the publish output of both apps.</summary>
public sealed class FilesViewModel(IPublishInspector inspector, IFilePicker files, TimeProvider time)
{
    public BackendSourceViewModel Backend { get; } = new(inspector, files, time);
    public FrontendSourceViewModel Frontend { get; } = new(inspector, files, time);

    public string BlockedReason => Backend.BlockedReason is { Length: > 0 } reason ? reason : Frontend.BlockedReason;
}

/// <summary>One folder or .zip that is checked as soon as it is chosen.</summary>
public abstract partial class SourceViewModel(IFilePicker files, TimeProvider time) : ObservableObject
{
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(300);
    private CancellationTokenSource? _running;

    public abstract string Title { get; }
    public abstract string Help { get; }

    [ObservableProperty] public partial string Path { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlockedReason))]
    public partial bool IsChecking { get; private set; }

    [ObservableProperty] public partial IReadOnlyList<PublishIssue> Issues { get; private set; } = [];

    /// <summary>What was found, in one line.</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    /// <summary>Completes when the latest check is finished.</summary>
    public Task Checked { get; private set; } = Task.CompletedTask;

    protected abstract bool IsUsable { get; }

    public virtual string BlockedReason =>
        Path.Trim().Length == 0 ? $"To continue, choose the {Title.ToLowerInvariant()}."
        : IsChecking ? $"Checking the {Title.ToLowerInvariant()}…"
        : IsUsable ? ""
        : $"To continue, fix the problem with the {Title.ToLowerInvariant()}.";

    /// <summary>Checks the files and returns the issues and the summary.</summary>
    protected abstract Task<(IReadOnlyList<PublishIssue> Issues, string Summary)> InspectAsync(string path, CancellationToken ct);

    protected abstract void Reset();

    partial void OnPathChanged(string value) => Checked = CheckAsync(TypingPause);

    /// <summary>Checks again now, because files can change after they were chosen.</summary>
    public Task RefreshAsync() => Checked = CheckAsync(TimeSpan.Zero);

    protected async Task CheckAsync(TimeSpan delay)
    {
        _running?.Cancel();
        var path = Path.Trim().Trim('"');
        if (path.Length == 0)
        {
            Reset();
            (Issues, Summary, IsChecking) = ([], "", false);
            OnPropertyChanged(nameof(BlockedReason));
            return;
        }
        var running = _running = new CancellationTokenSource();
        IsChecking = true;
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, time, running.Token);
            var (issues, summary) = await InspectAsync(path, running.Token);
            // A newer check may have started meanwhile; its result counts.
            if (_running == running)
                (Issues, Summary) = (issues, summary);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_running == running)
            {
                IsChecking = false;
                OnPropertyChanged(nameof(BlockedReason));
            }
        }
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        if (files.PickFolder($"Choose the {Title.ToLowerInvariant()}") is { } path)
            Path = path;
    }

    [RelayCommand]
    private void BrowseZip()
    {
        if (files.PickOpenFile($"Choose the {Title.ToLowerInvariant()}", "Zip files|*.zip") is { } path)
            Path = path;
    }

    protected static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";
}

public sealed partial class BackendSourceViewModel(IPublishInspector inspector, IFilePicker files, TimeProvider time) : SourceViewModel(files, time)
{
    private PublishReport<BackendInfo>? _report;

    public override string Title => "Backend files";
    public override string Help => "The output of \"dotnet publish\", as a folder or .zip.";
    public BackendInfo? Info => _report?.Info;
    protected override bool IsUsable => _report?.IsUsable == true;

    public bool NeedsWebConfig => Info?.WebConfig is not null;

    /// <summary>The user's permission to add a web.config to the deployed copy.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlockedReason))]
    public partial bool AddWebConfig { get; set; }

    public override string BlockedReason => base.BlockedReason is { Length: > 0 } reason ? reason
        : NeedsWebConfig && !AddWebConfig ? "To continue, allow GenixDeploy to add web.config, or publish the backend again." : "";

    protected override async Task<(IReadOnlyList<PublishIssue>, string)> InspectAsync(string path, CancellationToken ct)
    {
        var report = await inspector.InspectBackendAsync(path, ct);
        ct.ThrowIfCancellationRequested();
        _report = report;
        OnPropertyChanged(nameof(NeedsWebConfig));
        return (report.Issues, report.Info is not { } info ? "" : string.Join(" · ", new[]
        {
            info.EntryPoint,
            info.IsSelfContained ? "brings its own .NET" : info.Runtime is null ? null : $"needs ASP.NET Core {info.Runtime.ToString(2)}",
            info.Is32Bit ? "32-bit" : null,
            Size(info.TotalBytes)
        }.OfType<string>()));
    }

    protected override void Reset()
    {
        _report = null;
        OnPropertyChanged(nameof(NeedsWebConfig));
    }

    public PackageSource ToPackage() => new(Path.Trim().Trim('"'), Info!.Root,
        Info.WebConfig is { } config ? new Dictionary<string, string> { ["web.config"] = config } : new Dictionary<string, string>());
}

public sealed partial class FrontendSourceViewModel(IPublishInspector inspector, IFilePicker files, TimeProvider time) : SourceViewModel(files, time)
{
    private PublishReport<FrontendInfo>? _report;
    private bool _updating;

    public override string Title => "Frontend files";
    public override string Help => "The output of \"ng build\", which is inside the \"dist\" folder, as a folder or .zip.";
    public FrontendInfo? Info => _report?.Info;
    protected override bool IsUsable => _report?.IsUsable == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRootChoice))]
    public partial IReadOnlyList<string> Roots { get; private set; } = [];

    /// <summary>The folder with index.html that becomes the website.</summary>
    [ObservableProperty] public partial string? SelectedRoot { get; set; }

    public bool HasRootChoice => Roots.Count > 1;

    partial void OnSelectedRootChanged(string? value)
    {
        if (!_updating && value is not null)
            _ = RefreshAsync();
    }

    protected override async Task<(IReadOnlyList<PublishIssue>, string)> InspectAsync(string path, CancellationToken ct)
    {
        var report = await inspector.InspectFrontendAsync(path, SelectedRoot == "(top folder)" ? "" : SelectedRoot, ct);
        ct.ThrowIfCancellationRequested();
        _report = report;
        SetRoots(report.Info);
        return (report.Issues, report.Info is not { } info ? ""
            : $"index.html in {Display(info.Root)} · {Size(info.TotalBytes)}");
    }

    protected override void Reset()
    {
        _report = null;
        SetRoots(null);
    }

    private void SetRoots(FrontendInfo? info)
    {
        _updating = true;
        Roots = info is null ? [] : [.. info.Roots.Select(Display)];
        SelectedRoot = info is null ? null : Display(info.Root);
        _updating = false;
    }

    private static string Display(string root) => root.Length == 0 ? "(top folder)" : root;

    public PackageSource ToPackage() => new(Path.Trim().Trim('"'), Info!.Root, new Dictionary<string, string>());
}
