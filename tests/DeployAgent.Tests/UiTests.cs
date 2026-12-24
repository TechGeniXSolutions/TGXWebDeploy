using System.Runtime.CompilerServices;
using System.Xml.Linq;
using DeployAgent.App.Services;
using DeployAgent.App.ViewModels;
using DeployAgent.Core;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Serilog;

namespace DeployAgent.Tests;

public class NotificationCenterTests
{
    private readonly FakeTimeProvider _time = new();

    private NotificationCenter Create() => new(new InlineDispatcher(), _time);

    [Fact]
    public void Opening_the_list_clears_the_unread_count()
    {
        var center = Create();
        center.Notify(NotificationKind.Info, "a", "");
        center.Notify(NotificationKind.Info, "b", "");
        Assert.Equal("Notifications, 2 new", center.BellText);
        Assert.Equal(["b", "a"], center.Items.Select(i => i.Title));

        center.IsOpen = true;
        center.Notify(NotificationKind.Info, "c", "");
        Assert.False(center.HasUnread);
    }

    [Fact]
    public async Task Toasts_expire_except_errors()
    {
        var center = Create();
        center.Notify(NotificationKind.Error, "bad", "");
        center.Notify(NotificationKind.Success, "good", "");
        _time.Advance(NotificationCenter.ToastDuration);
        for (var i = 0; i < 200 && center.Toasts.Count > 1; i++)
            await Task.Delay(10);

        var left = Assert.Single(center.Toasts);
        Assert.Equal("bad", left.Title);
        center.DismissCommand.Execute(left);
        Assert.Empty(center.Toasts);
        Assert.Equal(2, center.Items.Count);
    }

    [Fact]
    public void Toasts_and_history_are_limited_and_errors_are_dropped_last()
    {
        var center = Create();
        center.Notify(NotificationKind.Error, "bad", "");
        for (var i = 0; i < NotificationCenter.Capacity + 5; i++)
            center.Notify(NotificationKind.Info, $"n{i}", "");
        Assert.Equal(NotificationCenter.MaxToasts, center.Toasts.Count);
        Assert.Equal("bad", center.Toasts[0].Title);
        Assert.Equal(NotificationCenter.Capacity, center.Items.Count);
    }
}

public class LogViewModelTests
{
    private sealed class FakeFiles : IFilePicker, ITextFileWriter
    {
        public string? Path { get; set; }
        public bool Fail { get; set; }
        public IReadOnlyList<string>? Written { get; private set; }
        public string? PickSaveFile(string title, string fileName, string filter) => Path;
        public string? PickOpenFile(string title, string filter) => null;
        public string? PickFolder(string title) => null;

        public Task WriteAsync(string path, IReadOnlyList<string> lines)
        {
            if (Fail)
                throw new UnauthorizedAccessException("denied");
            Written = lines;
            return Task.CompletedTask;
        }
    }

    private readonly InMemoryLogSink _sink = new(new SecretMasker());
    private readonly FakeFiles _files = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly Microsoft.Extensions.Logging.ILogger _log;

    public LogViewModelTests() => _log = new Serilog.Extensions.Logging.SerilogLoggerFactory(
        new LoggerConfiguration().WriteTo.Sink(_sink).CreateLogger()).CreateLogger("test");

    private LogViewModel Create()
    {
        var time = new FakeTimeProvider();
        var monitor = new StatusMonitor([], new FakeProbe(), new FakeServerStore(), time, NullLogger<StatusMonitor>.Instance);
        return new LogViewModel(_sink, new InlineDispatcher(), new StatusViewModel(monitor, _notifier, new InlineDispatcher(), time),
            _files, _files, _notifier, time);
    }

    private void WriteOneOfEach()
    {
        _log.LogInformation("Opened {Name}", "Shop");
        _log.LogInformation(LogEvents.Success, "Saved");
        _log.LogWarning("Careful");
        _log.LogError(new InvalidOperationException("boom"), "Broken");
    }

    [Fact]
    public void Shows_earlier_and_later_entries_with_their_kind_in_words_or_symbols()
    {
        _log.LogInformation("before");
        var page = Create();
        WriteOneOfEach();
        Assert.Equal(["before", "Opened Shop", "✓ Saved", "Warning: Careful", "Error: Broken (InvalidOperationException: boom)"],
            page.Entries.Select(e => e.Text));
    }

    [Fact]
    public void Filters_existing_and_new_entries()
    {
        var page = Create();
        WriteOneOfEach();
        page.SetFilterCommand.Execute(LogFilter.Errors);
        WriteOneOfEach();
        Assert.All(page.Entries, e => Assert.Equal(LogKind.Error, e.Kind));
        Assert.Equal(2, page.Entries.Count);

        page.SetFilterCommand.Execute(LogFilter.Warnings);
        Assert.Equal(2, page.Entries.Count);
        page.SetFilterCommand.Execute(LogFilter.All);
        Assert.Equal(8, page.Entries.Count);
    }

    [Fact]
    public void Keeps_a_limited_number_of_entries()
    {
        var page = Create();
        for (var i = 0; i < InMemoryLogSink.Capacity + 3; i++)
            _log.LogInformation("{Number}", i);
        Assert.Equal(InMemoryLogSink.Capacity, page.Entries.Count);
        Assert.Equal("3", page.Entries[0].Message);
    }

    [Fact]
    public async Task Exports_the_entries_shown()
    {
        var page = Create();
        WriteOneOfEach();
        page.SetFilterCommand.Execute(LogFilter.Warnings);

        await page.ExportCommand.ExecuteAsync(null);
        Assert.Null(_files.Written);
        Assert.Empty(_notifier.Sent);

        _files.Path = "log.txt";
        await page.ExportCommand.ExecuteAsync(null);
        Assert.EndsWith("Careful", Assert.Single(_files.Written!));

        _files.Fail = true;
        await page.ExportCommand.ExecuteAsync(null);
        Assert.Equal([NotificationKind.Success, NotificationKind.Error], _notifier.Sent.Select(n => n.Kind));
    }
}

public class PaletteTests
{
    private static Dictionary<string, string> Load(string theme, [CallerFilePath] string here = "")
    {
        var path = Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "DeployAgent.App", "Themes", $"Palette.{theme}.xaml");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(path).Root!.Elements().ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Attribute("Color")?.Value ?? "");
    }

    private static double[] Rgb(string color, double[]? behind = null)
    {
        var hex = color.TrimStart('#');
        var alpha = hex.Length == 8 ? Convert.ToInt32(hex[..2], 16) / 255.0 : 1;
        hex = hex[^6..];
        return [.. Enumerable.Range(0, 3).Select(i => Convert.ToInt32(hex.Substring(i * 2, 2), 16) / 255.0 * alpha + (behind?[i] ?? 0) * (1 - alpha))];
    }

    private static double Luminance(double[] rgb)
    {
        var c = rgb.Select(v => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4)).ToArray();
        return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2];
    }

    private static double Contrast(double[] a, double[] b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [Fact]
    public void Both_themes_define_the_same_colors() => Assert.Equal(Load("Dark").Keys.Order(), Load("Light").Keys.Order());

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void Text_is_readable_on_every_background(string theme)
    {
        var p = Load(theme);
        var surface = Rgb(p["B.Surface"]);
        void Check(string text, double[] background, string where) =>
            Assert.True(Contrast(Rgb(p[text]), background) >= 4.5, $"{theme}: {text} on {where} is {Contrast(Rgb(p[text]), background):0.00}:1");

        foreach (var background in new[] { "B.Window", "B.Surface", "B.Raised" })
            foreach (var text in new[] { "B.Text", "B.TextMuted", "B.Success", "B.Warning", "B.Error", "B.Info" })
                Check(text, Rgb(p[background]), background);
        Check("B.Text", Rgb(p["B.Selected"]), "B.Selected");
        Check("B.OnPrimary", Rgb(p["B.Primary"]), "B.Primary");
        Check("B.Warning", Rgb(p["B.WarningRow"], surface), "B.WarningRow");
        Check("B.TextMuted", Rgb(p["B.WarningRow"], surface), "B.WarningRow");
        Check("B.Error", Rgb(p["B.ErrorRow"], surface), "B.ErrorRow");
        Check("B.TextMuted", Rgb(p["B.ErrorRow"], surface), "B.ErrorRow");
    }
}
