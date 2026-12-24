using Microsoft.Extensions.Logging;

namespace DeployAgent.Core;

public static class LogEvents
{
    /// <summary>Marks a log entry as good news, which the activity log highlights.</summary>
    public static readonly EventId Success = new(1, "Success");
}
