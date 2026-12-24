using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;

namespace DeployAgent.App.ViewModels;

public enum LogFilter { All, Errors, Warnings }

/// <summary>Registered as a singleton, because it listens to the log for as long as the app runs.</summary>
public sealed partial class LogViewModel : PageViewModel
{
    private readonly List<LogEntry> _all;
    private readonly IFilePicker _files;
    private readonly ITextFileWriter _writer;
    private readonly INotifier _notifier;
    private readonly TimeProvider _time;

    public LogViewModel(InMemoryLogSink sink, IUiDispatcher dispatcher, StatusViewModel status,
        IFilePicker files, ITextFileWriter writer, INotifier notifier, TimeProvider time)
    {
        (Status, _files, _writer, _notifier, _time) = (status, files, writer, notifier, time);
        _all = [.. sink.Subscribe(entry => dispatcher.Post(() => Add(entry)))];
        Entries = [.. _all];
    }

    public override string Title => "Activity log";
    public override bool IsTopLevel => true;
    public override bool ShowsHeading => false;

    public StatusViewModel Status { get; }

    /// <summary>The entries that match the filter.</summary>
    public ObservableCollection<LogEntry> Entries { get; }

    public bool IsEmpty => Entries.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsAll), nameof(ShowsErrors), nameof(ShowsWarnings))]
    public partial LogFilter Filter { get; private set; }

    /// <summary>Keep the newest entry in view.</summary>
    [ObservableProperty]
    public partial bool Follow { get; set; } = true;

    public bool ShowsAll => Filter == LogFilter.All;
    public bool ShowsErrors => Filter == LogFilter.Errors;
    public bool ShowsWarnings => Filter == LogFilter.Warnings;

    [RelayCommand]
    private void SetFilter(LogFilter filter)
    {
        Filter = filter;
        Entries.Clear();
        foreach (var entry in _all.Where(Matches))
            Entries.Add(entry);
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        // Take the lines first: entries can still arrive while the file dialog is open.
        var lines = Entries.Select(e => e.ExportText).ToList();
        var path = _files.PickSaveFile("Export log", $"genixdeploy-{_time.GetLocalNow():yyyyMMdd-HHmmss}.log", "Log files|*.log|All files|*.*");
        if (path is null)
            return;
        try
        {
            await _writer.WriteAsync(path, lines);
            _notifier.Notify(NotificationKind.Success, "Log exported", path);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _notifier.Notify(NotificationKind.Error, "Log not exported", ex.Message);
        }
    }

    private bool Matches(LogEntry entry) => Filter switch
    {
        LogFilter.Errors => entry.Kind == LogKind.Error,
        LogFilter.Warnings => entry.Kind == LogKind.Warning,
        _ => true
    };

    private void Add(LogEntry entry)
    {
        _all.Add(entry);
        if (_all.Count > InMemoryLogSink.Capacity)
        {
            var oldest = _all[0];
            _all.RemoveAt(0);
            if (Entries.Count > 0 && ReferenceEquals(Entries[0], oldest))
                Entries.RemoveAt(0);
        }
        if (!Matches(entry))
            return;
        Entries.Add(entry);
        OnPropertyChanged(nameof(IsEmpty));
    }
}
