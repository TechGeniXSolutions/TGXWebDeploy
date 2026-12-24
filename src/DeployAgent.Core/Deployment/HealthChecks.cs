using System.Text.RegularExpressions;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Targets;

namespace DeployAgent.Core.Deployment;

/// <param name="Host">The host name to send instead of the one in the address.</param>
/// <param name="Origin">Makes this a CORS preflight request from that website.</param>
public sealed record WebQuestion(string Url, string? Host = null, string? Origin = null);

/// <param name="Status">The HTTP status, or 0 when there was no answer.</param>
/// <param name="AllowOrigin">The Access-Control-Allow-Origin header.</param>
/// <param name="Error">Why there was no answer.</param>
public sealed record WebAnswer(int Status, string Body = "", string? AllowOrigin = null, string? Error = null);

/// <summary>Opens addresses from this computer, the way a browser elsewhere in the network would.</summary>
public interface IWebProbe
{
    Task<WebAnswer> AskAsync(WebQuestion question, CancellationToken ct);
}

public sealed record HealthResult(string Id, string Title, CheckState State, string Detail, string? Help = null);

public interface IDeploymentVerifier
{
    /// <summary>Tests the deployed websites. Results with the state Failed mean that they do not work.</summary>
    Task<IReadOnlyList<HealthResult>> VerifyAsync(DeploymentContext context, Action<HealthResult> progress, CancellationToken ct);
}

/// <summary>Tests every address from the web server itself and from this computer, so that an app problem and a network problem look different.</summary>
public sealed class DeploymentVerifier(IWebProbe probe, TimeProvider time) : IDeploymentVerifier
{
    /// <summary>The first request starts the app, which can take a while.</summary>
    public static readonly TimeSpan ColdStart = TimeSpan.FromSeconds(60);
    /// <summary>For errors that hardly ever go away by waiting, such as a crash while the app starts.</summary>
    private static readonly TimeSpan CrashPatience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NetworkPatience = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private sealed record HostingEvents(IReadOnlyList<string> Messages);

    /// <param name="Judge">Returns what is wrong with an answer, or null.</param>
    private sealed record Check(string Id, string Title, SiteSettings Site, string SiteUrl, string Path, Func<WebAnswer, string?> Judge, string? Origin = null, string? Help = null);

    public async Task<IReadOnlyList<HealthResult>> VerifyAsync(DeploymentContext context, Action<HealthResult> progress, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        var results = new List<HealthResult>();
        var backendWorks = true;
        foreach (var check in CreateChecks(context.Request))
        {
            var result = new HealthResult(check.Id, check.Title, CheckState.Running, "Checking…");
            progress(result);
            // Without a backend, everything that needs it fails for the same reason. Say so instead of waiting again.
            result = !backendWorks && (check.Id is "cors" or "proxy")
                ? result with { State = CheckState.Info, Detail = "Skipped, because the backend does not work" }
                : await RunAsync(context, check, started, ct).ConfigureAwait(false);
            backendWorks &= check.Id != "backend" || result.State != CheckState.Failed;
            results.Add(result);
            progress(result);
        }
        if (await CheckOtherSitesAsync(context, ct).ConfigureAwait(false) is { } others)
        {
            results.Add(others);
            progress(others);
        }
        return results;
    }

    /// <summary>Compares the server's other websites with how they were before the deployment.</summary>
    private static async Task<HealthResult?> CheckOtherSitesAsync(DeploymentContext context, CancellationToken ct)
    {
        const string title = "Other websites still run";
        var before = context.OtherSites.Where(s => s.IsRunning).Select(s => s.Name).ToList();
        if (before.Count == 0)
            return null;
        try
        {
            string[] own = [context.Request.BackendSite.Name, context.Request.FrontendSite.Name];
            var now = (await OtherSites.ReadAsync(context.Executor, own, ct).ConfigureAwait(false)).Where(s => s.IsRunning).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stopped = before.Where(name => !now.Contains(name)).ToList();
            return stopped.Count == 0
                ? new HealthResult("other-sites", title, CheckState.Passed, before.Count == 1 ? "1 website, as before" : $"{before.Count} websites, as before")
                : new HealthResult("other-sites", title, CheckState.Warning, $"No longer running: {string.Join(", ", stopped)}",
                    "GenixDeploy did not change these websites, but they ran before this deployment. Check them in IIS Manager.");
        }
        catch (TargetException ex) when (ex.Problem == TargetProblem.ScriptFailed)
        {
            return new HealthResult("other-sites", title, CheckState.Warning, "Could not be checked", ex.Message);
        }
    }

    private static IEnumerable<Check> CreateChecks(DeploymentRequest request)
    {
        var (backend, frontend) = (request.BackendSite, request.FrontendSite);
        var health = request.HealthPath;
        yield return new Check("backend", "The backend answers", backend, request.BackendUrl, health.Length > 0 ? health : "/", answer =>
            answer.Status == 0 ? answer.Error ?? "No answer"
            : health.Length > 0 && answer.Status is < 200 or > 299 ? $"{health} answers with status {answer.Status}"
            : answer.Status >= 500 ? $"Status {answer.Status}" : null);

        string? IsPage(WebAnswer answer) => answer.Status == 0 ? answer.Error ?? "No answer"
            : answer.Status != 200 ? $"Status {answer.Status}"
            : request.FrontendInfo.Marker is { } marker && !answer.Body.Contains(marker, StringComparison.Ordinal) ? "Another page than the one that was deployed" : null;
        yield return new Check("frontend", "The frontend opens", frontend, request.FrontendUrl, "/", IsPage);
        yield return new Check("deep-link", "Pages inside the app open directly", frontend, request.FrontendUrl, "/genixdeploy/check", IsPage,
            Help: "The rule for Angular pages in web.config does not work. Check that the IIS URL Rewrite module is installed.");
        if (request.ContentCheck is { } content)
        {
            yield return new Check("backend-address", "The frontend knows the backend's address", frontend, request.FrontendUrl, "/" + content.File, answer =>
                answer.Status != 200 ? answer.Error ?? $"Status {answer.Status}" : answer.Body.Contains(content.Text, StringComparison.Ordinal) ? null : $"{content.File} does not contain {content.Text}");
        }
        if (request.CorsOrigin is { } origin)
        {
            yield return new Check("cors", "The backend accepts calls from the frontend", backend, request.BackendUrl, request.CorsTestPath, answer =>
                answer.Status == 0 ? answer.Error ?? "No answer"
                : answer.AllowOrigin is "*" || origin.Equals(answer.AllowOrigin, StringComparison.OrdinalIgnoreCase) ? null
                : answer.AllowOrigin is null ? "The backend does not allow it" : $"The backend allows only {answer.AllowOrigin}", origin, CorsHelp(origin, request.CorsKey));
        }
        if (request.ProxyPath is { } proxy)
        {
            yield return new Check("proxy", "The frontend passes calls on to the backend", frontend, request.FrontendUrl, proxy, answer =>
                answer.Status == 0 ? answer.Error ?? "No answer"
                : answer.Status >= 500 ? $"Status {answer.Status}"
                : request.FrontendInfo.Marker is { } marker && answer.Body.Contains(marker, StringComparison.Ordinal) ? "The frontend answers by itself" : null,
                Help: "Check that Application Request Routing is installed and that its proxy is enabled for the server.");
        }
    }

    public static string CorsHelp(string origin, string key) => $$"""
        Browsers block the frontend's calls until the backend allows exactly this address: {{origin}}
        GenixDeploy supplies it in the setting {{key}}, but the backend has to read it. In Program.cs:

        var origins = builder.Configuration.GetSection("{{Regex.Replace(key, @":\d+$", "")}}").Get<string[]>() ?? [];
        builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));
        // and after builder.Build(), before the endpoints:
        app.UseCors();
        """;

    private async Task<HealthResult> RunAsync(DeploymentContext context, Check check, DateTimeOffset started, CancellationToken ct)
    {
        var patience = check.Id is "backend" ? ColdStart : TimeSpan.FromSeconds(15);
        // On the server itself: through localhost, so that neither the network nor a firewall plays a part.
        var local = new WebQuestion(SiteUrl.Build(check.Site.Protocol, "localhost", check.Site.Port) + check.Path,
            check.Site.HostName.Length > 0 ? $"{check.Site.HostName}:{check.Site.Port}" : null, check.Origin);
        var (problem, answer) = await AskUntilGoodAsync(q => AskTargetAsync(context.Executor, q, ct), local, check, patience, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            var help = check.Help;
            if (check.Id == "backend")
            {
                help = HostingErrors.Explain(answer, await ReadEventsAsync(context, started, ct).ConfigureAwait(false), context.Request);
            }
            return new HealthResult(check.Id, check.Title, CheckState.Failed, problem, help);
        }

        // From here: the same address that browsers use.
        var (remote, _) = await AskUntilGoodAsync(q => probe.AskAsync(q, ct), new WebQuestion(check.SiteUrl + check.Path, null, check.Origin), check, NetworkPatience, ct).ConfigureAwait(false);
        return remote is null
            ? new HealthResult(check.Id, check.Title, CheckState.Passed, "Works")
            : new HealthResult(check.Id, check.Title, CheckState.Warning, $"Works on the server, but not from this computer: {remote}",
                $"The app itself is fine. Check that the name in {check.SiteUrl} leads to the server, that port {check.Site.Port} is open in every firewall on the way, and for HTTPS that this computer trusts the certificate.");
    }

    /// <summary>Events only add detail. When they cannot be read, the explanation still has to appear.</summary>
    private static async Task<IReadOnlyList<string>> ReadEventsAsync(DeploymentContext context, DateTimeOffset started, CancellationToken ct)
    {
        try
        {
            return (await context.Executor.RunAsync<HostingEvents>(TargetScript.GetHostingEvents,
                new Dictionary<string, object?> { ["Since"] = started.UtcDateTime.ToString("O"), ["Path"] = context.BackendRelease }, ct: ct).ConfigureAwait(false)).Messages;
        }
        catch (TargetException ex) when (ex.Problem == TargetProblem.ScriptFailed)
        {
            return [];
        }
    }

    private async Task<(string? Problem, WebAnswer Answer)> AskUntilGoodAsync(Func<WebQuestion, Task<WebAnswer>> ask, WebQuestion question, Check check, TimeSpan patience, CancellationToken ct)
    {
        var start = time.GetTimestamp();
        while (true)
        {
            var answer = await ask(question).ConfigureAwait(false);
            var problem = check.Judge(answer);
            // A clear "no" will not change by waiting; only a missing or failing server may still be starting.
            var limit = HostingErrors.IsHostingError(answer) && patience > CrashPatience ? CrashPatience : patience;
            if (problem is null || answer.Status is > 0 and < 500 || time.GetElapsedTime(start) >= limit)
                return (problem, answer);
            await Task.Delay(Pause, time, ct).ConfigureAwait(false);
        }
    }

    private static Task<WebAnswer> AskTargetAsync(ITargetExecutor executor, WebQuestion question, CancellationToken ct) =>
        executor.RunAsync<WebAnswer>(TargetScript.RequestUrl,
            new Dictionary<string, object?> { ["Url"] = question.Url, ["HostName"] = question.Host ?? "", ["Origin"] = question.Origin ?? "" }, ct: ct);
}

/// <summary>Translates the errors of IIS and the ASP.NET Core Module into causes and fixes.</summary>
public static partial class HostingErrors
{
    [GeneratedRegex(@"HTTP Error (\d{3}(?:\.\d+)?)")]
    private static partial Regex ErrorCode();

    [GeneratedRegex(@"Login failed for user|Cannot open database|error: \d+ - |A network-related or instance-specific error|certificate chain was issued by an authority", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseError();

    // The exception itself, without the list of calls behind it.
    [GeneratedRegex(@"(?:Unhandled exception\.|Exception Info:)\s*(.{10,400}?(?=\s+at \S+\(|\s*\z)|.{400})", RegexOptions.Singleline)]
    private static partial Regex ExceptionText();

    /// <summary>IIS or its ASP.NET Core Module answered, because the app itself cannot run.</summary>
    public static bool IsHostingError(WebAnswer answer) => ErrorCode().IsMatch(answer.Body);

    public static string Explain(WebAnswer answer, IReadOnlyList<string> events, DeploymentRequest request)
    {
        var code = ErrorCode().Match(answer.Body) is { Success: true } match ? match.Groups[1].Value : answer.Status.ToString();
        var all = string.Join("\n", events);
        var cause = DatabaseError().IsMatch(all) || DatabaseError().IsMatch(answer.Body)
            ? "The backend starts, but cannot use its database. Check the server name on the Database step as the web server sees it, and that the backend's account has access."
            : code switch
            {
                "500.19" => "IIS cannot read the backend's web.config. Usually the ASP.NET Core Hosting Bundle is missing or was installed before IIS; run its installer again. An error inside web.config is also possible.",
                "500.30" => "The backend crashed while it was starting. Usually a setting is missing or wrong; the message below says more. Check the Settings step.",
                "500.31" => $"The server does not have the .NET version that the backend needs{(request.BackendInfo.Runtime is { } r ? $" (ASP.NET Core {r.ToString(2)})" : "")}. Install the matching Hosting Bundle.",
                "500.32" => "The backend and its application pool do not match: one is 32-bit, the other 64-bit. Publish the backend for win-x64.",
                "500.33" => "The ASP.NET Core part of .NET is missing on the server. Install the Hosting Bundle, not only the .NET Runtime.",
                "500.34" or "500.35" => "Two apps share one application pool, which IIS does not support for ASP.NET Core. Choose a website name that is not used yet.",
                "500.37" => "The backend needed too long to start. Look for slow work in Program.cs, such as database migrations.",
                "500.38" => "The app's main .dll was not found. Publish the backend again.",
                "502.5" or "502" => "The backend's program ended right after it was started. The message below says more.",
                "503" => "The application pool is stopped. IIS stops it after several crashes in a row, or when its account cannot sign in. Fix the crash, then deploy again.",
                "404" when request.HealthPath.Length > 0 => $"The backend runs, but has no address {request.HealthPath}. Check the health path on the Connection step.",
                _ when answer.Status == 0 => "Nothing answered on the server itself. The website may not have started; check it in IIS Manager.",
                _ => "The backend reports an error of its own. The message below or its log says more."
            };
        var detail = ExceptionText().Match(all) is { Success: true } text ? text.Groups[1].Value : events.FirstOrDefault();
        return string.IsNullOrWhiteSpace(detail) ? cause : $"{cause}\nFrom the server's event log: {Regex.Replace(detail, @"\s+", " ").Trim()}";
    }
}

/// <summary>Turns on the server-wide proxy of Application Request Routing, which passes calls on to the backend.</summary>
public sealed class ProxyStep : IDeploymentStep
{
    public const string DownloadPage = "https://www.iis.net/downloads/microsoft/application-request-routing";
    private sealed record ProxyState(bool Installed, bool Enabled);

    public string Id => "proxy";
    public string Title => "Let the web server pass calls on";

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        var state = await context.Executor.RunAsync<ProxyState>(TargetScript.GetProxyState, ct: ct).ConfigureAwait(false);
        if (!state.Installed)
            return new StepCheck(PlannedAction.NoChange, [], Problem: $"The reverse proxy needs the IIS module Application Request Routing on the server. Install it from {DownloadPage}, or choose another way on the Connection step.");
        if (state.Enabled)
            return new StepCheck(PlannedAction.NoChange, ["The proxy is already enabled on the server"]);
        return context.Request.AllowServerProxy
            ? new StepCheck(PlannedAction.Update, ["Enable the proxy of Application Request Routing for the whole server"], ["This setting applies to all websites on the server."])
            : new StepCheck(PlannedAction.NoChange, [], Problem: "The server's proxy is turned off. It applies to all websites on the server, so allow enabling it on the Connection step.");
    }

    public Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => SetAsync(context, true, ct);
    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => SetAsync(context, false, ct);

    private static Task SetAsync(DeploymentContext context, bool enabled, CancellationToken ct) =>
        context.Executor.RunAsync<ProxyState>(TargetScript.SetProxyState, new Dictionary<string, object?> { ["Enabled"] = enabled }, ct: ct);
}
