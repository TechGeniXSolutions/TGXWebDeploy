using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using Microsoft.Extensions.Logging;

namespace DeployAgent.Core.Monitoring;

public enum CheckState { Running, Passed, Info, Warning, Failed }

/// <param name="Progress">A measured ratio from 0 to 1, when the check has one.</param>
/// <param name="Help">What the result means or how to fix it.</param>
public sealed record CheckResult(CheckState State, string Detail, double? Progress = null, string? Help = null);

public sealed record CheckSnapshot(string Id, string Name, CheckResult Result);

/// <summary>A quick, read-only check of this computer.</summary>
public interface IStatusCheck
{
    string Id { get; }
    string Name { get; }
    Task<CheckResult> RunAsync(CancellationToken ct);
}

/// <param name="ClockOffset">How far the server's clock is ahead of this computer's, when the server reported its time.</param>
public sealed record ServerProbeResult(CheckResult Result, TimeSpan? ClockOffset = null);

public interface IServerProbe
{
    Task<ServerProbeResult> ProbeAsync(ServerSummary server, CancellationToken ct);
}

public sealed record ServerClock(string Name, TimeSpan? Offset);

/// <summary>Everything the monitor knows at one moment.</summary>
public sealed record MonitorSnapshot(IReadOnlyList<CheckSnapshot> Checks, IReadOnlyList<ServerClock> Servers)
{
    public static readonly MonitorSnapshot Empty = new([], []);
}

public sealed record CheckChange(CheckSnapshot Check, CheckState? Previous);

/// <summary>Runs all checks on a schedule and publishes the results. Events arrive on background threads.</summary>
public sealed class StatusMonitor(
    IEnumerable<IStatusCheck> checks, IServerProbe probe, IServerRepository serverStore, TimeProvider time, ILogger<StatusMonitor> logger)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(8);

    private readonly IReadOnlyList<IStatusCheck> _checks = [.. checks];
    private readonly Lock _publishing = new();
    private IReadOnlyList<CheckSnapshot> _reported = [];
    private readonly SemaphoreSlim _requested = new(0);
    private readonly SemaphoreSlim _refreshing = new(1, 1);

    public MonitorSnapshot Current { get; private set; } = MonitorSnapshot.Empty;

    public event Action<MonitorSnapshot>? Updated;

    /// <summary>A check finished in a different state than before. Previous is null for its first result.</summary>
    public event Action<CheckChange>? Changed;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            do
            {
                try
                {
                    await RefreshAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The live checks could not be updated");
                }
            }
            while (await WaitAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Asks for new results soon, without waiting for them.</summary>
    public void RequestRefresh()
    {
        if (_requested.CurrentCount == 0)
            _requested.Release();
    }

    /// <summary>Shows results that were measured elsewhere, replacing the ones reported before.</summary>
    public void Report(IReadOnlyList<CheckSnapshot> results)
    {
        lock (_publishing)
        {
            Publish(Current with { Checks = [.. Current.Checks.Except(_reported), .. results] });
            _reported = results;
        }
    }

    private async Task<bool> WaitAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await await Task.WhenAny(Task.Delay(Interval, time, stop.Token), _requested.WaitAsync(stop.Token));
        await stop.CancelAsync();
        return true;
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _refreshing.WaitAsync(ct);
        try
        {
            var servers = await serverStore.ListAsync(ct);
            var previous = Current;
            var known = previous.Checks.ToDictionary(c => c.Id);
            var clocks = previous.Servers.ToDictionary(s => s.Name);

            // Keep the last result visible while a check runs again; only new checks show as running.
            var waiting = new CheckResult(CheckState.Running, "Checking…");
            lock (_publishing)
                Publish(new MonitorSnapshot(
                [
                    .. _checks.Select(c => known.GetValueOrDefault(c.Id) ?? new CheckSnapshot(c.Id, c.Name, waiting)),
                    .. servers.Select(s => known.GetValueOrDefault(ServerCheckId(s)) ?? new CheckSnapshot(ServerCheckId(s), s.Name, waiting)),
                    .. _reported
                ],
                [.. servers.Select(s => clocks.GetValueOrDefault(s.Name) ?? new ServerClock(s.Name, null))]));

            await Task.WhenAll(
            [
                .. _checks.Select(c => RunCheckAsync(c, ct)),
                .. servers.Select(s => ProbeServerAsync(s, ct))
            ]);
        }
        finally
        {
            _refreshing.Release();
        }
    }

    // The name and address are part of the id, so an edited server starts over instead of showing an old result.
    private static string ServerCheckId(ServerSummary server) => $"server:{server.Id}:{server.Name}:{server.Host}:{server.Port}:{server.UseHttps}";

    private async Task RunCheckAsync(IStatusCheck check, CancellationToken ct) =>
        Complete(check.Id, await GuardAsync(check.RunAsync, r => r, ct));

    private async Task ProbeServerAsync(ServerSummary server, CancellationToken ct)
    {
        var result = await GuardAsync(token => probe.ProbeAsync(server, token), r => new ServerProbeResult(r), ct);
        Complete(ServerCheckId(server), result.Result, new ServerClock(server.Name, result.ClockOffset));
    }

    private async Task<T> GuardAsync<T>(Func<CancellationToken, Task<T>> run, Func<CheckResult, T> fail, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(CheckTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            return await run(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return fail(new CheckResult(CheckState.Failed, "No answer"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return fail(new CheckResult(CheckState.Failed, "Check failed", Help: ex.Message));
        }
    }

    private void Complete(string id, CheckResult result, ServerClock? clock = null)
    {
        CheckSnapshot check;
        CheckState before;
        lock (_publishing)
        {
            var old = Current.Checks.First(c => c.Id == id);
            before = old.Result.State;
            check = old with { Result = result };
            Publish(new MonitorSnapshot(
                [.. Current.Checks.Select(c => c.Id == id ? check : c)],
                clock is null ? Current.Servers
                    : [.. Current.Servers.Select(s => s.Name == clock.Name ? clock : s)]));
        }

        if (before == result.State)
            return;
        var level = result.State switch
        {
            CheckState.Failed => LogLevel.Error,
            CheckState.Warning => LogLevel.Warning,
            _ => LogLevel.Information
        };
        logger.Log(level, result.State == CheckState.Passed ? LogEvents.Success : default, "{Check}: {Detail}", check.Name, result.Detail);
        Changed?.Invoke(new CheckChange(check, before == CheckState.Running ? null : before));
    }

    private void Publish(MonitorSnapshot snapshot)
    {
        Current = snapshot;
        Updated?.Invoke(snapshot);
    }
}
