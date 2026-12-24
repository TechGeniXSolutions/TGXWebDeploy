using System.IO;
using DeployAgent.Core.Secrets;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace DeployAgent.App.Services;

/// <summary>Formats log entries for the log file with every known secret hidden.</summary>
public sealed class MaskingFormatter(ISecretMasker masker) : ITextFormatter
{
    private readonly MessageTemplateTextFormatter _inner =
        new("{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}");

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var writer = new StringWriter();
        _inner.Format(logEvent, writer);
        output.Write(masker.Mask(writer.ToString()));
    }
}
