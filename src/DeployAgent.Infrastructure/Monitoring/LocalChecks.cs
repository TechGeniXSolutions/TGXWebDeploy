using System.Security.Principal;
using System.ServiceProcess;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace DeployAgent.Infrastructure.Monitoring;

public sealed class AdministratorCheck : IStatusCheck
{
    public string Id => "admin";
    public string Name => "Administrator rights";

    public Task<CheckResult> RunAsync(CancellationToken ct)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return Task.FromResult(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? new CheckResult(CheckState.Passed, "Yes")
            : new CheckResult(CheckState.Warning, "No", Help: "Deploying to this computer needs administrator rights."));
    }
}

public sealed class AppDatabaseCheck(IDbContextFactory<DeployAgentDbContext> contexts) : IStatusCheck
{
    public string Id => "app-database";
    public string Name => "App database";

    public async Task<CheckResult> RunAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var count = await db.Projects.CountAsync(ct);
        return new CheckResult(CheckState.Passed, count == 1 ? "1 project" : $"{count} projects");
    }
}

public sealed class DiskSpaceCheck : IStatusCheck
{
    private static readonly string Root = Path.GetPathRoot(Environment.SystemDirectory)!;

    public string Id => "disk";
    public string Name => $"Disk {Root[0]}";

    public Task<CheckResult> RunAsync(CancellationToken ct) => Task.Run(() =>
    {
        var drive = new DriveInfo(Root);
        return DiskSpace.Evaluate(drive.AvailableFreeSpace, drive.TotalSize);
    }, ct);
}

public sealed class IisCheck : IStatusCheck
{
    public const string CheckId = "iis";
    public string Id => CheckId;
    public string Name => "IIS";

    public Task<CheckResult> RunAsync(CancellationToken ct) => Task.Run(() =>
        WindowsServices.GetStates(name => name.Equals("W3SVC", StringComparison.OrdinalIgnoreCase)) switch
        {
            [] => new CheckResult(CheckState.Warning, "Not installed", Help: "Needed only to deploy to this computer."),
            [ServiceControllerStatus.Running] => new CheckResult(CheckState.Passed, "Running"),
            [var status, ..] => new CheckResult(CheckState.Warning, status.ToString(), Help: "The World Wide Web Publishing Service is not running.")
        }, ct);
}

public sealed class SqlServerCheck : IStatusCheck
{
    public const string CheckId = "sql";
    public string Id => CheckId;
    public string Name => "SQL Server";

    public Task<CheckResult> RunAsync(CancellationToken ct) => Task.Run(() => Evaluate(WindowsServices.GetStates(IsEngine)), ct);

    // Only database engines: the default instance, or MSSQL$NAME for a named one.
    public static bool IsEngine(string service) =>
        service.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) || service.StartsWith("MSSQL$", StringComparison.OrdinalIgnoreCase);

    public static CheckResult Evaluate(IReadOnlyList<ServiceControllerStatus> instances)
    {
        var running = instances.Count(s => s == ServiceControllerStatus.Running);
        if (instances.Count == 0)
            return new CheckResult(CheckState.Info, "Not installed", Help: "You can use SQL Server on another computer.");
        if (running == instances.Count)
            return new CheckResult(CheckState.Passed, running == 1 ? "Running" : $"{running} running");
        return new CheckResult(CheckState.Warning, $"{running} of {instances.Count} running");
    }
}

internal static class WindowsServices
{
    public static IReadOnlyList<ServiceControllerStatus> GetStates(Predicate<string> match)
    {
        var services = ServiceController.GetServices();
        try
        {
            return [.. services.Where(s => match(s.ServiceName)).Select(s => s.Status)];
        }
        finally
        {
            foreach (var service in services)
                service.Dispose();
        }
    }
}
