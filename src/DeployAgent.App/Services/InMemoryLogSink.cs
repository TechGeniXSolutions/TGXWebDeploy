using System.IO;
using DeployAgent.Core;
using DeployAgent.Core.Secrets;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace DeployAgent.App.Services;

public enum LogKind { Info, Success, Warning, Error }

public sealed record LogEntry(DateTimeOffset Timestamp, LogKind Kind, string Message)
{
    public string TimeText => Timestamp.ToString("HH:mm:ss.fff");

    /// <summary>The message with a symbol or word for its kind, so that color is never the only signal.</summary>
    public string Text => Kind switch
    {
        LogKind.Success => $"✓ {Message}",
        LogKind.Warning => $"Warning: {Message}",
        LogKind.Error => $"Error: {Message}",
        _ => Message
    };

    public string ExportText => $"{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz}  {Kind,-7}  {Message}";

    // Screen readers announce list items by their text form.
    public override string ToString() => $"{TimeText} {Text}";
}

/// <summary>Keeps recent log entries for the in-app log.</summary>
public sealed class InMemoryLogSink(ISecretMasker masker) : ILogEventSink
{
    public const int Capacity = 2000;

    // "lj" writes text values without quotes.
    private static readonly MessageTemplateTextFormatter Formatter = new("{Message:lj}");

    private readonly Lock _lock = new();
    private readonly Queue<LogEntry> _entries = new();
    private Action<LogEntry>? _listeners;

    public void Emit(LogEvent logEvent)
    {
        using var writer = new StringWriter();
        Formatter.Format(logEvent, writer);
        var message = writer.ToString();
        if (logEvent.Exception is { } exception)
            message += $" ({exception.GetType().Name}: {exception.Message})";
        var entry = new LogEntry(logEvent.Timestamp, GetKind(logEvent), masker.Mask(message));

        lock (_lock)
        {
            _entries.Enqueue(entry);
            if (_entries.Count > Capacity)
                _entries.Dequeue();
            _listeners?.Invoke(entry);
        }
    }

    private static LogKind GetKind(LogEvent logEvent) => logEvent.Level switch
    {
        >= LogEventLevel.Error => LogKind.Error,
        LogEventLevel.Warning => LogKind.Warning,
        _ => logEvent.Properties.GetValueOrDefault("EventId") is StructureValue id
            && id.Properties.Any(p => p is { Name: "Id", Value: ScalarValue { Value: int value } } && value == LogEvents.Success.Id)
                ? LogKind.Success : LogKind.Info
    };

    /// <summary>
    /// Returns the current entries and reports each later one. The listener runs under the sink's lock, which keeps
    /// entries in order, so it must only queue work.
    /// </summary>
    public IReadOnlyList<LogEntry> Subscribe(Action<LogEntry> listener)
    {
        lock (_lock)
        {
            _listeners += listener;
            return [.. _entries];
        }
    }
}
