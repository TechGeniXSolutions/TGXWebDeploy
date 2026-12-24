using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Validation;
using static DeployAgent.Infrastructure.Publishing.PublishFiles;

namespace DeployAgent.Infrastructure.Publishing;

public sealed partial class PublishInspector : IPublishInspector
{
    private const string RuntimeConfig = ".runtimeconfig.json";
    private const string PublishCommand = "dotnet publish -c Release -o publish";
    private const string BuildCommand = "ng build";

    public Task<PublishReport<BackendInfo>> InspectBackendAsync(string path, CancellationToken ct = default) =>
        InspectAsync<BackendInfo>(path, InspectBackend, ct);

    public Task<PublishReport<FrontendInfo>> InspectFrontendAsync(string path, string? root = null, CancellationToken ct = default) =>
        InspectAsync<FrontendInfo>(path, (files, issues) => InspectFrontend(files, issues, root), ct);

    private static Task<PublishReport<T>> InspectAsync<T>(string path, Func<PublishFiles, Issues, T?> inspect, CancellationToken ct) where T : class =>
        Task.Run(() =>
        {
            var issues = new Issues();
            try
            {
                using var files = PublishFiles.Open(path, ct);
                return new PublishReport<T>(inspect(files, issues), issues);
            }
            catch (Exception ex) when (ex is PublishFilesException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                issues.Error(ex.Message);
                return new PublishReport<T>(null, issues);
            }
        }, ct);

    private sealed class Issues : List<PublishIssue>
    {
        public void Error(string message, string? command = null) => Add(new(IssueSeverity.Error, message, command));
        public void Warn(string message, string? command = null) => Add(new(IssueSeverity.Warning, message, command));
    }

    // ---- Backend ----

    private static BackendInfo? InspectBackend(PublishFiles files, Issues issues)
    {
        if (files.Paths.Any(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            issues.Error("This is source code, not publish output. Publish the project, then choose the publish folder.", PublishCommand);
            return null;
        }

        // The app may sit in a subfolder, for example when a folder was zipped as a whole. The highest one is the app.
        var root = files.Paths
            .Where(p => p.EndsWith(RuntimeConfig, StringComparison.OrdinalIgnoreCase) || NameOf(p).Equals("web.config", StringComparison.OrdinalIgnoreCase))
            .Select(FolderOf).OrderBy(Depth).FirstOrDefault()
            ?? files.Paths.Where(p => IsAppExecutable(p)).Select(FolderOf).OrderBy(Depth).FirstOrDefault();
        if (root is null)
        {
            issues.Error("No published ASP.NET Core app was found here. Choose the folder that \"dotnet publish\" created.", PublishCommand);
            return null;
        }

        var webConfigPath = Join(root, "web.config");
        var hasWebConfig = files.Exists(webConfigPath);
        var hosted = hasWebConfig ? ReadWebConfig(files.ReadText(webConfigPath), issues) : null;
        if (hasWebConfig && hosted is null)
            return null;

        var name = FindApp(files, root, hosted, issues);
        if (name is null)
            return null;

        var exe = Join(root, name + ".exe");
        var dll = Join(root, name + ".dll");
        var config = Join(root, name + RuntimeConfig);
        Version? runtime = null;
        bool selfContained;
        if (files.Exists(config))
        {
            if (!files.Exists(dll))
            {
                issues.Error($"{name}.dll is missing. Publish the project again.", PublishCommand);
                return null;
            }
            (var isWeb, runtime, selfContained) = ReadRuntimeConfig(files.ReadText(config));
            if (!isWeb)
            {
                issues.Error($"{name} is a .NET app, but not an ASP.NET Core web app, so IIS cannot host it.");
                return null;
            }
            if (selfContained && !files.Exists(exe))
            {
                issues.Error("This app was published for another operating system. Publish it for Windows.", PublishCommand + " -r win-x64 --self-contained");
                return null;
            }
        }
        else
        {
            // Single-file apps carry their settings inside the .exe.
            selfContained = true;
            issues.Warn("This app is a single .exe file, so its .NET version cannot be read. If it does not include .NET, the server needs the matching Hosting Bundle.");
        }

        var is32Bit = Is32Bit(files, files.Exists(exe) ? exe : dll, issues);
        string? generated = null;
        if (!hasWebConfig)
        {
            generated = CreateWebConfig(files.Exists(exe) ? $@".\{name}.exe" : "dotnet", files.Exists(exe) ? "" : $@".\{name}.dll");
            issues.Warn("web.config is missing. IIS needs it to start the app. GenixDeploy can add a standard one to the deployed copy; your files stay as they are.");
        }
        return new BackendInfo(root, files.Exists(exe) ? name + ".exe" : name + ".dll", selfContained ? null : runtime, selfContained, is32Bit,
            files.FilesUnder(root).Sum(files.GetLength), generated)
        {
            WebConfigVariables = hasWebConfig ? ReadVariables(files.ReadText(webConfigPath)) : [],
            ConnectionStringKeys = files.Exists(Join(root, "appsettings.json")) ? ReadConnectionStringKeys(files.ReadText(Join(root, "appsettings.json"))) : []
        };
    }

    /// <summary>Returns the app name that IIS starts, or null after reporting an error.</summary>
    private static string? ReadWebConfig(string xml, Issues issues)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            document = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            issues.Error($"web.config is not valid XML: {ex.Message}");
            return null;
        }

        if (!document.Descendants("handlers").Elements("add").Any(e => ((string?)e.Attribute("modules"))?.Contains("AspNetCoreModuleV2", StringComparison.OrdinalIgnoreCase) == true))
        {
            issues.Error("web.config does not use AspNetCoreModuleV2, which IIS needs to run ASP.NET Core. Publish the project again.", PublishCommand);
            return null;
        }
        var host = document.Descendants("aspNetCore").FirstOrDefault();
        var process = (string?)host?.Attribute("processPath") ?? "";
        var target = Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? DllArgument().Match((string?)host?.Attribute("arguments") ?? "").Value
            : process;
        var name = Path.GetFileNameWithoutExtension(target.Trim('"', ' '));
        if (name.Length > 0)
            return name;
        issues.Error("web.config does not say which app to start. Publish the project again.", PublishCommand);
        return null;
    }

    private static string[] ReadConnectionStringKeys(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return document.RootElement.TryGetProperty("ConnectionStrings", out var section) && section.ValueKind == JsonValueKind.Object
                ? [.. section.EnumerateObject().Select(p => $"ConnectionStrings:{p.Name}")]
                : [];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Only suggestions depend on this file; the app itself reports a broken one.
            return [];
        }
    }

    private static string[] ReadVariables(string webConfig) =>
        [.. XDocument.Parse(webConfig).Descendants("environmentVariable").Select(e => (string?)e.Attribute("name")).OfType<string>()];

    [GeneratedRegex(@"""[^""]+\.dll""|\S+\.dll", RegexOptions.IgnoreCase)]
    private static partial Regex DllArgument();

    private static string? FindApp(PublishFiles files, string root, string? hosted, Issues issues)
    {
        var configs = files.FilesIn(root).Where(p => p.EndsWith(RuntimeConfig, StringComparison.OrdinalIgnoreCase))
            .Select(p => NameOf(p)[..^RuntimeConfig.Length]).ToList();
        if (hosted is not null)
        {
            if (configs.Contains(hosted, StringComparer.OrdinalIgnoreCase) || files.Exists(Join(root, hosted + ".exe")))
                return hosted;
            issues.Error($"web.config starts \"{hosted}\", but that app is not in this folder. Publish the project again.", PublishCommand);
            return null;
        }
        var candidates = configs.Count > 0 ? configs
            : files.FilesIn(root).Where(IsAppExecutable).Select(p => Path.GetFileNameWithoutExtension(NameOf(p))).ToList();
        if (candidates.Count == 1)
            return candidates[0];
        issues.Error($"More than one app was found ({string.Join(", ", candidates)}) and there is no web.config to tell which one to start.", PublishCommand);
        return null;
    }

    private static bool IsAppExecutable(string path) =>
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !NameOf(path).Equals("createdump.exe", StringComparison.OrdinalIgnoreCase);

    private static (bool IsWeb, Version? Runtime, bool SelfContained) ReadRuntimeConfig(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var options = document.RootElement.GetProperty("runtimeOptions");
            var selfContained = options.TryGetProperty("includedFrameworks", out var frameworks);
            var list = selfContained || options.TryGetProperty("frameworks", out frameworks)
                ? frameworks.EnumerateArray().ToList()
                : options.TryGetProperty("framework", out var single) ? [single] : [];
            foreach (var framework in list)
            {
                if (framework.GetProperty("name").GetString() == "Microsoft.AspNetCore.App")
                    return (true, Version.TryParse(framework.GetProperty("version").GetString()!.Split('-')[0], out var version) ? version : null, selfContained);
            }
            return (false, null, selfContained);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new PublishFilesException("The app's runtimeconfig.json file is damaged. Publish the project again.");
        }
    }

    private static bool Is32Bit(PublishFiles files, string path, Issues issues)
    {
        // PEReader needs to seek, which a compressed entry cannot do.
        using var content = new MemoryStream();
        using (var source = files.OpenRead(path))
            source.CopyTo(content);
        content.Position = 0;
        try
        {
            using var pe = new PEReader(content);
            var machine = pe.PEHeaders.CoffHeader.Machine;
            if (machine == Machine.Arm64)
                issues.Warn("This app was built for ARM64 processors. Most servers are x64, where it will not start.");
            // Portable assemblies also say I386, so for those only the explicit flag counts.
            return pe.PEHeaders.CorHeader is { } managed ? managed.Flags.HasFlag(CorFlags.Requires32Bit) : machine == Machine.I386;
        }
        catch (BadImageFormatException)
        {
            throw new PublishFilesException($"{NameOf(path)} is damaged or was not built for Windows. Publish the project again.");
        }
    }

    private static string CreateWebConfig(string process, string arguments) => new XDocument(
        new XElement("configuration",
            new XElement("location", new XAttribute("path", "."), new XAttribute("inheritInChildApplications", "false"),
                new XElement("system.webServer",
                    new XElement("handlers", new XElement("add", new XAttribute("name", "aspNetCore"), new XAttribute("path", "*"),
                        new XAttribute("verb", "*"), new XAttribute("modules", "AspNetCoreModuleV2"), new XAttribute("resourceType", "Unspecified"))),
                    new XElement("aspNetCore", new XAttribute("processPath", process), new XAttribute("arguments", arguments),
                        new XAttribute("stdoutLogEnabled", "false"), new XAttribute("stdoutLogFile", @".\logs\stdout"),
                        new XAttribute("hostingModel", "inprocess")))))).ToString();

    // ---- Frontend ----

    private static FrontendInfo? InspectFrontend(PublishFiles files, Issues issues, string? chosen)
    {
        if (files.Paths.Any(p => NameOf(p).Equals("angular.json", StringComparison.OrdinalIgnoreCase))
            || files.Paths.Any(p => p.StartsWith("src/", StringComparison.OrdinalIgnoreCase)))
        {
            issues.Error("This is source code, not build output. Build the app, then choose the folder it created inside \"dist\".", BuildCommand);
            return null;
        }

        var roots = files.Paths.Where(p => NameOf(p).Equals("index.html", StringComparison.OrdinalIgnoreCase)).Select(FolderOf)
            .Where(f => !HasPart(f, "server"))
            .OrderByDescending(f => NameOf(f).Equals("browser", StringComparison.OrdinalIgnoreCase)).ThenBy(Depth).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var hasServerPart = files.Paths.Any(p => HasPart(FolderOf(p), "server") && NameOf(p) is "server.mjs" or "main.server.mjs" or "main.js");
        if (roots.Count == 0)
        {
            if (files.Paths.Any(p => NameOf(p).Equals("index.csr.html", StringComparison.OrdinalIgnoreCase)))
                issues.Error("This build renders pages on a server, which IIS cannot do for Angular. Turn server-side rendering off in angular.json (set \"ssr\" to false and remove \"server\"), then build again.", BuildCommand);
            else
                issues.Error("No index.html was found here. Choose the folder that \"ng build\" created inside \"dist\".", BuildCommand);
            return null;
        }
        if (hasServerPart)
            issues.Warn("This build also contains a server part (SSR). Only the static browser files can be deployed, so pages are not rendered on the server.");

        var root = roots.FirstOrDefault(r => r.Equals(chosen, StringComparison.OrdinalIgnoreCase)) ?? roots[0];
        var match = BaseHref().Match(files.ReadText(Join(root, "index.html")));
        var baseHref = match.Success ? match.Groups[1].Value : null;
        if (baseHref is null)
            issues.Warn("index.html has no <base href>. Angular needs it to open pages below the start page.");
        else if (baseHref != "/")
            issues.Warn($"The app was built for the address path \"{baseHref}\", but it will be placed at \"/\". Its files may not load.", $"{BuildCommand} --base-href /");
        if (!files.FilesUnder(root).Any(p => p.EndsWith(".js", StringComparison.OrdinalIgnoreCase)))
            issues.Warn("There are no .js files next to index.html, so this may not be a complete Angular build.");
        return new FrontendInfo(root, roots, baseHref, files.FilesUnder(root).Sum(files.GetLength))
        {
            Marker = MainScript().Match(files.ReadText(Join(root, "index.html"))) is { Success: true } script ? NameOf(script.Groups[1].Value) : null,
            Clues = FindClues(files, root)
        };
    }

    [GeneratedRegex("""<script\s[^>]*src\s*=\s*["']([^"'?]+\.js)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex MainScript();

    private static FrontendClues FindClues(PublishFiles files, string root)
    {
        var names = files.FilesUnder(root).ToList();
        string Below(string path) => root.Length == 0 ? path : path[(root.Length + 1)..];
        var configs = names.Where(FrontendAddresses.IsConfigFile).Select(p => FrontendAddresses.ReadConfig(Below(p), files.ReadText(p)))
            .OfType<ConfigFile>().Where(c => c.Values.Count > 0).OrderByDescending(c => c.Values[0].IsLikely).ThenBy(c => c.Path).ToList();
        var scripts = names.Where(p => p.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase))
            .Where(p => !NameOf(p).StartsWith("ngsw-worker", StringComparison.OrdinalIgnoreCase) && !NameOf(p).StartsWith("safety-worker", StringComparison.OrdinalIgnoreCase))
            .Select(p => (Path: Below(p), Text: files.ReadText(p))).ToList();
        return new FrontendClues(configs, FrontendAddresses.FindOrigins(scripts), scripts.Select(s => FrontendAddresses.FindRelativeApi(s.Text)).FirstOrDefault(a => a is not null));
    }

    [GeneratedRegex("""<base\s[^>]*href\s*=\s*["']([^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex BaseHref();

    private static bool HasPart(string folder, string part) => folder.Split('/').Contains(part, StringComparer.OrdinalIgnoreCase);

    private static int Depth(string folder) => folder.Length == 0 ? 0 : folder.Count(c => c == '/') + 1;
}
