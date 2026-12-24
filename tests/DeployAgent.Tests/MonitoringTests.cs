using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using DeployAgent.App.Services;
using DeployAgent.App.ViewModels;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace DeployAgent.Tests;

public sealed class FakeCheck(string id, CheckResult result) : IStatusCheck
{
    public string Id => id;
    public string Name => id.ToUpperInvariant();
    public CheckResult Result { get; set; } = result;
    public Func<CancellationToken, Task>? Before { get; set; }

    public async Task<CheckResult> RunAsync(CancellationToken ct)
    {
        if (Before is not null)
            await Before(ct);
        return Result;
    }
}

public sealed class FakeProbe : IServerProbe
{
    public ServerProbeResult Result { get; set; } = new(new CheckResult(CheckState.Passed, "Reachable"), TimeSpan.FromMinutes(5));
    public Task<ServerProbeResult> ProbeAsync(ServerSummary server, CancellationToken ct) => Task.FromResult(Result);
}

public sealed class RecordingNotifier : INotifier
{
    public List<(NotificationKind Kind, string Title, string Detail)> Sent { get; } = [];
    public void Notify(NotificationKind kind, string title, string detail) => Sent.Add((kind, title, detail));
}

public class StatusMonitorTests
{
    private readonly FakeServerStore _servers = new();
    private readonly FakeProbe _probe = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

    private StatusMonitor Create(params IStatusCheck[] checks) =>
        new(checks, _probe, _servers, _time, NullLogger<StatusMonitor>.Instance);

    [Fact]
    public async Task One_broken_check_does_not_stop_the_others()
    {
        var broken = new FakeCheck("broken", new(CheckState.Passed, "")) { Before = _ => throw new InvalidOperationException("boom") };
        var monitor = Create(broken, new FakeCheck("good", new(CheckState.Passed, "ok")));
        await monitor.RefreshAsync();
        Assert.Equal([CheckState.Failed, CheckState.Passed], monitor.Current.Checks.Select(c => c.Result.State));
        Assert.Equal("boom", monitor.Current.Checks[0].Result.Help);
    }

    [Fact]
    public async Task A_check_that_hangs_times_out()
    {
        var started = new TaskCompletionSource();
        var hanging = new FakeCheck("slow", new(CheckState.Passed, ""))
        {
            Before = ct => { started.SetResult(); return Task.Delay(Timeout.Infinite, ct); }
        };
        var monitor = Create(hanging);
        var refresh = monitor.RefreshAsync();
        await started.Task;
        Assert.Equal(CheckState.Running, monitor.Current.Checks[0].Result.State);
        _time.Advance(StatusMonitor.CheckTimeout);
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("No answer", monitor.Current.Checks[0].Result.Detail);
    }

    [Fact]
    public async Task Reports_changes_of_state_but_not_of_detail()
    {
        var check = new FakeCheck("disk", new(CheckState.Passed, "10 GB"));
        var monitor = Create(check);
        var changes = new List<CheckChange>();
        monitor.Changed += changes.Add;

        await monitor.RefreshAsync();
        check.Result = new(CheckState.Passed, "9 GB");
        await monitor.RefreshAsync();
        check.Result = new(CheckState.Warning, "4 GB");
        await monitor.RefreshAsync();

        Assert.Equal([null, CheckState.Passed], changes.Select(c => c.Previous));
        Assert.Equal("4 GB", monitor.Current.Checks[0].Result.Detail);
    }

    [Fact]
    public async Task Every_saved_server_is_watched()
    {
        var monitor = Create();
        _servers.Add("web01");
        await monitor.RefreshAsync();
        Assert.Equal(TimeSpan.FromMinutes(5), Assert.Single(monitor.Current.Servers).Offset);
        Assert.Equal("web01", Assert.Single(monitor.Current.Checks).Name);

        _servers.Items.Clear();
        await monitor.RefreshAsync();
        Assert.Empty(monitor.Current.Servers);
        Assert.Empty(monitor.Current.Checks);
    }

    [Fact]
    public async Task Runs_again_on_schedule_and_on_request_until_stopped()
    {
        var runs = new SemaphoreSlim(0);
        var monitor = Create(new FakeCheck("a", new(CheckState.Passed, "")) { Before = _ => { runs.Release(); return Task.CompletedTask; } });
        using var stop = new CancellationTokenSource();
        var loop = monitor.RunAsync(stop.Token);
        Assert.True(await runs.WaitAsync(5000));

        monitor.RequestRefresh();
        Assert.True(await runs.WaitAsync(5000));

        // The loop may still be about to wait, so move the clock until it notices.
        var again = runs.WaitAsync(5000);
        while (!again.IsCompleted)
        {
            _time.Advance(StatusMonitor.Interval);
            await Task.Delay(5);
        }
        Assert.True(await again);

        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_status_shows_counts_clocks_and_notifies_only_about_later_changes()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        _servers.Add("web01");
        var iis = new FakeCheck(IisCheck.CheckId, new(CheckState.Passed, "Running"));
        var monitor = Create(iis, new FakeCheck("disk", new(CheckState.Warning, "4 GB", 0.9)));
        var notifier = new RecordingNotifier();
        using var status = new StatusViewModel(monitor, notifier, new InlineDispatcher(), _time);
        Assert.Equal("Checking…", status.OverallText);

        await monitor.RefreshAsync();
        Assert.Equal("2 passed · 1 warning", status.Summary);
        Assert.Equal("1 warning", status.OverallText);
        Assert.Equal("Running", Assert.Single(status.Processes).Detail);
        Assert.True(status.Checks[1].HasProgress);
        Assert.Empty(notifier.Sent);

        _time.Advance(TimeSpan.FromSeconds(62));
        Assert.Equal("2026-01-02 03:05:07", status.LocalTime);
        Assert.Equal("2026-01-02 03:10:07", status.Servers[0].TimeText);
        Assert.Equal("running · 1m 02s", status.SessionText);

        iis.Result = new(CheckState.Failed, "Stopped");
        _probe.Result = new(new CheckResult(CheckState.Failed, "Not reachable"));
        await monitor.RefreshAsync();
        Assert.Equal("2 checks failed", status.OverallText);
        Assert.Equal("time unknown", status.Servers[0].TimeText);
        Assert.Contains((NotificationKind.Error, "IIS", "Stopped"), notifier.Sent);
    }
}

public class ServerClockTests
{
    [Fact]
    public async Task Only_the_first_clock_is_in_the_status_bar()
    {
        var servers = new FakeServerStore();
        servers.Add("a");
        var time = new FakeTimeProvider();
        var monitor = new StatusMonitor([], new FakeProbe(), servers, time, NullLogger<StatusMonitor>.Instance);
        using var status = new StatusViewModel(monitor, new RecordingNotifier(), new InlineDispatcher(), time);
        await monitor.RefreshAsync();
        Assert.False(status.HasMoreServers);

        servers.Add("b");
        servers.Add("c");
        await monitor.RefreshAsync();
        Assert.Equal(["a"], status.VisibleServers.Select(s => s.Name));
        Assert.Equal(("+2 more", 3), (status.MoreServersText, status.Servers.Count));
    }
}

public class LocalCheckTests
{
    [Theory]
    [InlineData(0.5, CheckState.Failed)]
    [InlineData(3, CheckState.Warning)]
    [InlineData(50, CheckState.Passed)]
    public void Disk_space_levels(double freeGiB, CheckState expected)
    {
        const long gib = 1024 * 1024 * 1024;
        var result = DiskSpace.Evaluate((long)(freeGiB * gib), 100 * gib);
        Assert.Equal(expected, result.State);
        Assert.Equal(1 - freeGiB / 100, result.Progress!.Value, 3);
    }

    [Theory]
    [InlineData("MSSQLSERVER", true)]
    [InlineData("MSSQL$SQLEXPRESS", true)]
    [InlineData("MSSQLFDLauncher$SQLEXPRESS", false)]
    [InlineData("SQLBrowser", false)]
    public void Counts_only_database_engines(string service, bool expected) => Assert.Equal(expected, SqlServerCheck.IsEngine(service));

    [Fact]
    public void Sql_server_states()
    {
        Assert.Equal(CheckState.Info, SqlServerCheck.Evaluate([]).State);
        Assert.Equal("2 running", SqlServerCheck.Evaluate([ServiceControllerStatus.Running, ServiceControllerStatus.Running]).Detail);
        Assert.Equal(CheckState.Warning, SqlServerCheck.Evaluate([ServiceControllerStatus.Running, ServiceControllerStatus.Stopped]).State);
    }

    [Fact]
    public async Task The_real_checks_run_on_this_computer_without_administrator_rights()
    {
        using var store = await TestStore.CreateAsync();
        foreach (var check in new IStatusCheck[] { new AdministratorCheck(), new DiskSpaceCheck(), new IisCheck(), new SqlServerCheck() })
            Assert.NotEmpty((await check.RunAsync(CancellationToken.None)).Detail);
    }
}

public class WinRmServerProbeTests
{
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Reads_the_clock_from_the_date_header_whatever_the_status_code()
    {
        // HttpListener uses HTTP.sys, the same Windows component that serves WinRM.
        var port = FreePort();
        using var server = new HttpListener();
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        var answer = Task.Run(async () =>
        {
            var context = await server.GetContextAsync();
            Assert.Null(context.Request.Headers["Authorization"]);
            context.Response.StatusCode = 405;
            context.Response.Close();
        });

        using var probe = new WinRmServerProbe(TimeProvider.System);
        var result = await probe.ProbeAsync(new ServerSummary(1, "test", "localhost", port, false, 0), CancellationToken.None);
        await answer;

        Assert.Equal(CheckState.Passed, result.Result.State);
        Assert.InRange(result.ClockOffset!.Value.TotalSeconds, -3, 3);
    }

    [Fact]
    public async Task An_unanswered_port_is_reported()
    {
        using var probe = new WinRmServerProbe(TimeProvider.System);
        var result = await probe.ProbeAsync(new ServerSummary(1, "test", "127.0.0.1", FreePort(), true, 0), CancellationToken.None);
        Assert.Equal((CheckState.Failed, "Not reachable"), (result.Result.State, result.Result.Detail));
        Assert.Null(result.ClockOffset);
    }
}
