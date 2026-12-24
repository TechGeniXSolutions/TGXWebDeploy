using DeployAgent.Core.Monitoring;

namespace DeployAgent.Core.Targets;

public sealed record ServerInfo(
    string ComputerName, string WindowsName, int Build, bool IsServer, string PowerShellVersion, bool IsAdministrator);

public sealed record FeatureState(string Name, bool Enabled);

/// <summary>What the prerequisites script found, without any judgment.</summary>
public sealed record PrerequisiteFacts
{
    public required ServerInfo Server { get; init; }
    public IReadOnlyList<FeatureState> IisFeatures { get; init; } = [];
    public IReadOnlyList<string> AspNetCoreRuntimes { get; init; } = [];
    public bool AspNetCoreModuleInstalled { get; init; }
    /// <summary>Whether IIS is configured to load the module, or null when its configuration could not be read.</summary>
    public bool? AspNetCoreModuleRegistered { get; init; }
    public string? UrlRewriteVersion { get; init; }
    public string Drive { get; init; } = "";
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }
}

public enum PrerequisiteFix { None, EnableIisFeatures, InstallHostingBundle, RepairHostingBundle, InstallUrlRewrite }

public sealed record PrerequisiteResult(
    string Id, string Name, CheckResult Result, PrerequisiteFix Fix = PrerequisiteFix.None, string? DownloadPage = null);

/// <summary>Turns facts about a server into results a person can act on.</summary>
public static class PrerequisiteEvaluator
{
    public const string HostingBundlePage = "https://dotnet.microsoft.com/download/dotnet";
    public const string UrlRewritePage = "https://www.iis.net/downloads/microsoft/url-rewrite";
    private const int WindowsServer2016 = 14393;

    /// <summary>The IIS features that hosting both sites needs, by their Windows feature names.</summary>
    public static readonly IReadOnlyList<string> RequiredIisFeatures =
    [
        "IIS-WebServerRole", "IIS-WebServer", "IIS-StaticContent", "IIS-DefaultDocument", "IIS-HttpErrors",
        "IIS-RequestFiltering", "IIS-HttpLogging", "IIS-ManagementScriptingTools"
    ];

    public static IReadOnlyList<string> MissingFeatures(PrerequisiteFacts facts) =>
        [.. RequiredIisFeatures.Where(name => !facts.IisFeatures.Any(f => f.Enabled && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))];

    /// <param name="requiredRuntime">The ASP.NET Core version the backend was built for, or null when it is not known yet.</param>
    public static IReadOnlyList<PrerequisiteResult> Evaluate(PrerequisiteFacts facts, Version? requiredRuntime = null)
    {
        var missing = MissingFeatures(facts);
        var hasIis = !missing.Contains("IIS-WebServer");
        return
        [
            Administrator(facts.Server), Windows(facts.Server), Iis(missing, hasIis),
            HostingBundle(facts, hasIis, requiredRuntime), UrlRewrite(facts, hasIis),
            new("disk", $"Disk {facts.Drive}", DiskSpace.Evaluate(facts.FreeBytes, facts.TotalBytes))
        ];
    }

    private static PrerequisiteResult Administrator(ServerInfo server) => new("administrator", "Administrator rights", server.IsAdministrator
        ? new(CheckState.Passed, "Yes")
        : new(CheckState.Failed, "No", Help: "Deploying needs an account that is an administrator on this server."));

    private static PrerequisiteResult Windows(ServerInfo server)
    {
        var detail = $"{server.WindowsName} (build {server.Build})";
        return new("windows", "Windows", server.Build < WindowsServer2016
            ? new(CheckState.Failed, detail, Help: "Windows Server 2016 or later is needed, because older versions of IIS cannot store settings on an application pool.")
            : server.IsServer
                ? new(CheckState.Passed, detail)
                : new(CheckState.Info, detail, Help: "This is a desktop edition of Windows. It is fine for testing; use Windows Server for production."));
    }

    private static PrerequisiteResult Iis(IReadOnlyList<string> missing, bool hasIis) => new("iis", "IIS", missing.Count == 0
        ? new(CheckState.Passed, "Installed with all needed features")
        : new(CheckState.Failed, !hasIis ? "Not installed" : missing.Count == 1 ? "1 feature missing" : $"{missing.Count} features missing",
            Help: $"IIS is the Windows web server that will host both sites. Needed: {string.Join(", ", missing)}."),
        missing.Count == 0 ? PrerequisiteFix.None : PrerequisiteFix.EnableIisFeatures);

    private static PrerequisiteResult HostingBundle(PrerequisiteFacts facts, bool hasIis, Version? required)
    {
        const string name = "ASP.NET Core Hosting Bundle";
        PrerequisiteResult Need(PrerequisiteFix fix, string detail, string help) =>
            new("hosting-bundle", name, new(CheckState.Failed, detail, Help: help), fix, HostingBundlePage);

        var runtimes = facts.AspNetCoreRuntimes.Select(ParseVersion).OfType<Version>().OrderDescending().ToList();
        var installed = string.Join(", ", facts.AspNetCoreRuntimes);

        // The installer adds the IIS module only when IIS is already there, so IIS must come first.
        if (!hasIis)
            return Need(PrerequisiteFix.None, "Waiting for IIS", "Enable IIS first. The Hosting Bundle can only connect .NET to IIS when IIS is already installed.");
        if (runtimes.Count == 0)
            return Need(PrerequisiteFix.InstallHostingBundle, "Not installed", "It lets IIS run ASP.NET Core apps. Download the Hosting Bundle for the .NET version of your backend.");
        if (!facts.AspNetCoreModuleInstalled || facts.AspNetCoreModuleRegistered == false)
            return Need(PrerequisiteFix.RepairHostingBundle, "Needs repair",
                $".NET is installed ({installed}) but not connected to IIS. This happens when it was installed before IIS. Run the Hosting Bundle installer again.");
        // An app runs on its own major version, at the same or a newer minor version.
        if (required is not null && !runtimes.Any(r => r.Major == required.Major && r.Minor >= required.Minor))
            return Need(PrerequisiteFix.InstallHostingBundle, $"{required.ToString(2)} is missing",
                $"Your backend needs ASP.NET Core {required.ToString(2)}. Installed: {installed}.");
        return new("hosting-bundle", name, new(CheckState.Passed, installed,
            Help: required is null ? "Whether this matches your backend is checked once you choose its files." : null));
    }

    private static PrerequisiteResult UrlRewrite(PrerequisiteFacts facts, bool hasIis)
    {
        const string help = "It lets links inside the Angular app work when a page is opened directly or reloaded.";
        if (facts.UrlRewriteVersion is { Length: > 0 } version && hasIis)
            return new("url-rewrite", "IIS URL Rewrite", new(CheckState.Passed, version));
        return hasIis
            ? new("url-rewrite", "IIS URL Rewrite", new(CheckState.Failed, "Not installed", Help: help), PrerequisiteFix.InstallUrlRewrite, UrlRewritePage)
            : new("url-rewrite", "IIS URL Rewrite", new(CheckState.Failed, "Waiting for IIS", Help: $"Enable IIS first. {help}"), DownloadPage: UrlRewritePage);
    }

    // Preview versions look like 11.0.0-rc.1.
    private static Version? ParseVersion(string text) => Version.TryParse(text.Split('-')[0], out var version) ? version : null;
}

public static class DiskSpace
{
    private const double GiB = 1024 * 1024 * 1024;

    public static CheckResult Evaluate(long free, long total)
    {
        var state = free < 1 * GiB ? CheckState.Failed : free < 5 * GiB ? CheckState.Warning : CheckState.Passed;
        return new CheckResult(state, $"{free / GiB:0.0} GB free", total > 0 ? 1 - (double)free / total : null,
            state == CheckState.Passed ? "The bar shows used space." : "Free up space before deploying. The bar shows used space.");
    }
}
