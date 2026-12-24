using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeployAgent.Core.Models;
using DeployAgent.Core.Targets;

namespace DeployAgent.Core.Deployment;

// ---- What IIS looks like. The scripts read and write exactly these shapes, so the state read before a change can undo it. ----

public sealed record IisVariable(string Name, string Value);
public sealed record IisPool(string Name, bool Exists, bool Is32Bit, IReadOnlyList<IisVariable> Variables, bool HasOwnAccount = false);
public sealed record IisBinding(string Protocol, string Information, string Certificate, bool Sni);
public sealed record IisSite(string Name, bool Exists, string Pool, string Path, IReadOnlyList<IisBinding> Bindings);
public sealed record IisState(IReadOnlyList<IisPool> Pools, IReadOnlyList<IisSite> Sites);

public sealed record PortState(int Port, string? UsedBy, int? Suggestion);
public sealed record PortStates(IReadOnlyList<PortState> Ports);

public sealed record FolderGrant(string Sid, string Rights);

/// <param name="Private">Only the listed accounts may use it; nothing is inherited from the folder above.</param>
public sealed record FolderRule(string Path, bool Private, IReadOnlyList<FolderGrant> Grants);
public sealed record FolderChange(string Path, bool Existed, bool Changed, string Before);
public sealed record FolderChanges(IReadOnlyList<FolderChange> Items);

public sealed record FirewallRule(string Name, int Port, bool Enabled = true);
public sealed record FirewallRules(IReadOnlyList<FirewallRule> Rules);

/// <summary>Remembers what this tool created, so that it never changes or removes anything else.</summary>
public interface IManagedResourceStore
{
    /// <summary>Lists the names of what was created for a project.</summary>
    /// <param name="scope">The database server, for databases and logins.</param>
    Task<IReadOnlySet<string>> ListAsync(int projectId, ManagedResourceType type, CancellationToken ct = default, string scope = "");
    Task AddAsync(int projectId, int deploymentId, ManagedResourceType type, string name, string scope = "");
    Task RemoveAsync(int projectId, ManagedResourceType type, string name, string scope = "");
}

public static class WellKnownAccounts
{
    public const string Administrators = "S-1-5-32-544";
    public const string System = "S-1-5-18";

    /// <summary>
    /// Returns the account that Windows gives an application pool. It follows from the name alone, so permissions can be
    /// set before the pool exists.
    /// </summary>
    public static string ApplicationPool(string poolName)
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(poolName.ToLowerInvariant()));
        return "S-1-5-82-" + string.Join('-', Enumerable.Range(0, 5)
            .Select(i => BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i * 4)).ToString(CultureInfo.InvariantCulture)));
    }
}

/// <summary>Creates the folders of a project and gives each website access to its own files only.</summary>
/// <param name="extraFullAccess">An extra account for tests, which do not run as administrator.</param>
public sealed class FoldersStep(string? extraFullAccess = null) : IDeploymentStep
{
    private sealed record Done;
    private FolderChanges? _before;

    public string Id => "folders";
    public string Title => "Prepare folders and permissions";

    private FolderRule[] Wanted(DeploymentRequest request)
    {
        FolderGrant[] owners = [new(WellKnownAccounts.Administrators, "FullControl"), new(WellKnownAccounts.System, "FullControl"),
            .. extraFullAccess is null ? Array.Empty<FolderGrant>() : [new FolderGrant(extraFullAccess, "FullControl")]];
        var backend = WellKnownAccounts.ApplicationPool(request.BackendSite.Name);
        var frontend = WellKnownAccounts.ApplicationPool(request.FrontendSite.Name);
        var root = request.InstallRoot;
        List<FolderRule> rules =
        [
            new($@"{root}\backend", true, [.. owners, new(backend, "ReadAndExecute, Synchronize")]),
            new($@"{root}\frontend", true, [.. owners, new(frontend, "ReadAndExecute, Synchronize")])
        ];
        if (request.PersistentFolders.Count > 0)
        {
            rules.Add(new($@"{root}\shared", true, [.. owners, new(backend, "ReadAndExecute, Synchronize")]));
            rules.AddRange(request.PersistentFolders.Select(f => new FolderRule($@"{root}\shared\{f}", false, [new(backend, "Modify, Synchronize")])));
        }
        return [.. rules];
    }

    private static Task<FolderChanges> RunAsync(DeploymentContext context, IReadOnlyList<FolderRule> rules, bool apply, CancellationToken ct) =>
        context.Executor.RunAsync<FolderChanges>(TargetScript.SetFolders,
            new Dictionary<string, object?> { ["Folders"] = JsonSerializer.Serialize(new { Items = rules }), ["Apply"] = apply }, ct: ct);

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        _before = await RunAsync(context, Wanted(context.Request), apply: false, ct).ConfigureAwait(false);
        var changes = _before.Items.Where(i => i.Changed).ToList();
        return changes.Count == 0
            ? new StepCheck(PlannedAction.NoChange, ["Folders and permissions are already right"])
            : new StepCheck(changes.Any(c => !c.Existed) ? PlannedAction.Create : PlannedAction.Update,
                [.. changes.Select(c => c.Existed ? $"Set the permissions of {c.Path}" : $"New folder {c.Path}"),
                 "Each website can read only its own files. The backend can write only to its persistent folders."]);
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        await reporter.SaveUndoStateAsync(JsonSerializer.Serialize(_before)).ConfigureAwait(false);
        await RunAsync(context, Wanted(context.Request), apply: true, ct).ConfigureAwait(false);
    }

    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) =>
        context.Executor.RunAsync<Done>(TargetScript.RestoreFolders,
            new Dictionary<string, object?> { ["Folders"] = JsonSerializer.Serialize(_before) }, ct: ct);
}

/// <summary>Connects folders of the new release to the shared folder, so that uploads and logs survive.</summary>
public sealed class PersistentFoldersStep : IDeploymentStep
{
    private sealed record Done;

    public string Id => "persistent-folders";
    public string Title => "Connect persistent folders";

    public Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct) => Task.FromResult(new StepCheck(PlannedAction.Create,
        [.. context.Request.PersistentFolders.Select(f => $@"{f} keeps its files in {context.Request.InstallRoot}\shared\{f}")]));

    public Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) =>
        context.Executor.RunAsync<Done>(TargetScript.LinkFolders, new Dictionary<string, object?>
        {
            ["Release"] = context.BackendRelease,
            ["Shared"] = $@"{context.Request.InstallRoot}\shared",
            ["Names"] = context.Request.PersistentFolders.ToArray()
        }, ct: ct);

    // The links disappear with the release folder. Shared files are never deleted.
    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Opens both ports in Windows Firewall.</summary>
public sealed class FirewallStep(IManagedResourceStore resources) : IDeploymentStep
{
    private sealed record Done;
    private FirewallRules _before = new([]);

    public string Id => "firewall";
    public string Title => "Open the firewall";

    private static FirewallRule[] Wanted(DeploymentRequest request) =>
        [.. new[] { request.BackendSite, request.FrontendSite }.Select(s => new FirewallRule($"GenixDeploy-{s.Name}", s.Port))];

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        var wanted = Wanted(context.Request);
        _before = await context.Executor.RunAsync<FirewallRules>(TargetScript.GetFirewallRules,
            new Dictionary<string, object?> { ["Names"] = wanted.Select(r => r.Name).ToArray() }, ct: ct).ConfigureAwait(false);
        var changes = wanted.Except(_before.Rules).ToList();
        return changes.Count == 0
            ? new StepCheck(PlannedAction.NoChange, [$"Ports {string.Join(" and ", wanted.Select(r => r.Port))} are already open"])
            : new StepCheck(_before.Rules.Any(r => r.Port > 0) ? PlannedAction.Update : PlannedAction.Create,
                [.. changes.Select(r => $"Allow incoming connections on TCP port {r.Port}")]);
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        await reporter.SaveUndoStateAsync(JsonSerializer.Serialize(_before)).ConfigureAwait(false);
        var wanted = Wanted(context.Request);
        foreach (var rule in wanted)
            await resources.AddAsync(context.Request.ProjectId, context.DeploymentId, ManagedResourceType.FirewallRule, rule.Name).ConfigureAwait(false);
        await SetAsync(context, wanted, ct).ConfigureAwait(false);
    }

    public async Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        await SetAsync(context, _before.Rules, ct).ConfigureAwait(false);
        foreach (var rule in _before.Rules.Where(r => r.Port == 0))
            await resources.RemoveAsync(context.Request.ProjectId, ManagedResourceType.FirewallRule, rule.Name).ConfigureAwait(false);
    }

    private static Task SetAsync(DeploymentContext context, IReadOnlyList<FirewallRule> rules, CancellationToken ct) =>
        context.Executor.RunAsync<Done>(TargetScript.SetFirewallRules,
            new Dictionary<string, object?> { ["Rules"] = JsonSerializer.Serialize(new FirewallRules(rules)) }, ct: ct);
}

/// <summary>
/// Creates or updates both application pools and websites and points them at the new release, in a single IIS change.
/// Until this step the earlier release keeps running.
/// </summary>
public sealed class WebsitesStep(IManagedResourceStore resources) : IDeploymentStep
{
    private sealed record Done;
    private IisState? _before;

    public string Id => "websites";
    public string Title => "Switch the websites to the new release";

    private static IisState Wanted(DeploymentContext context)
    {
        var request = context.Request;
        IisSite Site(SiteSettings site, string path) => new(site.Name, true, site.Name, path, [Binding(site)]);
        return new IisState(
        [
            new IisPool(request.BackendSite.Name, true, request.BackendInfo.Is32Bit, request.Variables),
            new IisPool(request.FrontendSite.Name, true, false, [])
        ],
        [
            Site(request.BackendSite, context.BackendRelease),
            Site(request.FrontendSite, context.FrontendRelease)
        ]);
    }

    private static IisBinding Binding(SiteSettings site)
    {
        var https = site.Protocol == WebProtocol.Https;
        return new IisBinding(https ? "https" : "http", $"*:{site.Port}:{site.HostName}", https ? site.CertificateThumbprint ?? "" : "", https && site.HostName.Length > 0);
    }

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        var request = context.Request;
        var wanted = Wanted(context);
        string[] names = [request.BackendSite.Name, request.FrontendSite.Name];
        _before = await context.Executor.RunAsync<IisState>(TargetScript.GetIisState,
            new Dictionary<string, object?> { ["Names"] = names }, ct: ct).ConfigureAwait(false);

        // Something with the same name that this tool did not create belongs to someone else.
        var ownSites = await resources.ListAsync(request.ProjectId, ManagedResourceType.Site, ct).ConfigureAwait(false);
        var ownPools = await resources.ListAsync(request.ProjectId, ManagedResourceType.ApplicationPool, ct).ConfigureAwait(false);
        var foreign = _before.Sites.FirstOrDefault(s => s.Exists && !ownSites.Contains(s.Name)) is { } site ? $"A website named \"{site.Name}\""
            : _before.Pools.FirstOrDefault(p => p.Exists && !ownPools.Contains(p.Name)) is { } pool ? $"An application pool named \"{pool.Name}\"" : null;
        if (foreign is not null)
            return new StepCheck(PlannedAction.NoChange, [], Problem: $"{foreign} already exists on the server and was not created for this project. Choose another website name.");

        var ports = await context.Executor.RunAsync<PortStates>(TargetScript.TestPorts, new Dictionary<string, object?>
        {
            ["Ports"] = new[] { request.BackendSite.Port, request.FrontendSite.Port },
            ["OwnSites"] = _before.Sites.Where(s => s.Exists).Select(s => s.Name).ToArray()
        }, ct: ct).ConfigureAwait(false);
        if (ports.Ports.FirstOrDefault(p => p.UsedBy is not null) is { } taken)
        {
            return new StepCheck(PlannedAction.NoChange, [], Problem: $"Port {taken.Port} is already used by {taken.UsedBy}."
                + (taken.Suggestion is { } free ? $" Port {free} is free." : ""));
        }

        context.OtherSites = await OtherSites.ReadAsync(context.Executor, names, ct).ConfigureAwait(false);
        List<string> details = [];
        List<string> warnings = [];
        foreach (var (before, after) in _before.Pools.Zip(wanted.Pools))
        {
            if (!before.Exists)
                details.Add($"New application pool {after.Name}{(after.Is32Bit ? " (32-bit)" : "")}");
            if (before.HasOwnAccount)
                warnings.Add($"The application pool {before.Name} runs with its own account. Make sure that account can read the project's folder.");
            details.AddRange(DescribeVariables(before.Variables, after.Variables));
        }
        foreach (var (before, after) in _before.Sites.Zip(wanted.Sites))
        {
            details.Add(before.Exists ? $"{after.Name}: switch from {before.Path} to {after.Path}" : $"New website {after.Name} in {after.Path}");
            if (!before.Bindings.SequenceEqual(after.Bindings))
                details.Add($"{after.Name} listens on {after.Bindings[0].Protocol}, port {(after == wanted.Sites[0] ? request.BackendSite : request.FrontendSite).Port}");
        }
        if (request.BackendInfo.WebConfigVariables.Intersect(request.Variables.Select(v => v.Name), StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } twice)
            warnings.Add($"The backend's web.config also sets {string.Join(", ", twice)}. It is unclear which value wins, so remove it from the project and publish again.");
        if (_before.Sites.Any(s => s.Exists))
            details.Add("The websites restart and are unavailable for a moment");
        if (context.OtherSites.Count > 0)
            details.Add($"{(context.OtherSites.Count == 1 ? "The other website on this server stays" : $"The {context.OtherSites.Count} other websites on this server stay")} as {(context.OtherSites.Count == 1 ? "it is" : "they are")}");
        return new StepCheck(_before.Sites.All(s => !s.Exists) ? PlannedAction.Create : PlannedAction.Update, details, warnings);
    }

    /// <summary>Names the settings that change, never their values.</summary>
    private static IEnumerable<string> DescribeVariables(IReadOnlyList<IisVariable> before, IReadOnlyList<IisVariable> after)
    {
        var old = before.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
        var wanted = after.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var set = after.Where(v => !old.TryGetValue(v.Name, out var value) || value != v.Value).Select(v => v.Name).ToList();
        var removed = old.Keys.Where(n => !wanted.Contains(n)).ToList();
        if (set.Count > 0)
            yield return $"Set backend settings: {string.Join(", ", set)}";
        if (removed.Count > 0)
            yield return $"Remove backend settings: {string.Join(", ", removed)}";
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        // Values of settings can be secret, so only their names are saved.
        await reporter.SaveUndoStateAsync(JsonSerializer.Serialize(_before! with
        {
            Pools = [.. _before.Pools.Select(p => p with { Variables = [.. p.Variables.Select(v => v with { Value = "" })] })]
        })).ConfigureAwait(false);
        var wanted = Wanted(context);
        foreach (var pool in wanted.Pools)
            await resources.AddAsync(context.Request.ProjectId, context.DeploymentId, ManagedResourceType.ApplicationPool, pool.Name).ConfigureAwait(false);
        foreach (var site in wanted.Sites)
            await resources.AddAsync(context.Request.ProjectId, context.DeploymentId, ManagedResourceType.Site, site.Name).ConfigureAwait(false);
        await SetAsync(context, wanted, ct).ConfigureAwait(false);
        reporter.Log("Both websites are started");
    }

    public async Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        await SetAsync(context, _before!, ct).ConfigureAwait(false);
        foreach (var site in _before!.Sites.Where(s => !s.Exists))
            await resources.RemoveAsync(context.Request.ProjectId, ManagedResourceType.Site, site.Name).ConfigureAwait(false);
        foreach (var pool in _before.Pools.Where(p => !p.Exists))
            await resources.RemoveAsync(context.Request.ProjectId, ManagedResourceType.ApplicationPool, pool.Name).ConfigureAwait(false);
        reporter.Log(_before.Sites.Any(s => s.Exists) ? "The websites are back on the earlier release" : "The new websites were removed");
    }

    private static Task SetAsync(DeploymentContext context, IisState state, CancellationToken ct) =>
        context.Executor.RunAsync<Done>(TargetScript.SetIisState, new Dictionary<string, object?> { ["State"] = JsonSerializer.Serialize(state) }, ct: ct);
}
