using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DeployAgent.Core.Publishing;

/// <param name="ProxyPath">The path that is passed on to the backend, such as "/api", or null.</param>
/// <param name="ProxyTarget">The backend's address as the web server reaches it.</param>
/// <param name="LongLivedFiles">Files whose names change with their content, so browsers may keep them.</param>
public sealed record WebConfigOptions(string? ProxyPath, string? ProxyTarget, IReadOnlyList<string> LongLivedFiles);

/// <summary>Writes the web.config that an Angular app needs in IIS, or adds what is missing to an existing one.</summary>
public static class FrontendWebConfig
{
    // Every long-lived file needs its own entry, and IIS limits the size of the file.
    private const int MaxLongLivedFiles = 400;
    private const string ProxyRule = "GenixDeploy: pass API calls to the backend";
    private const string PagesRule = "GenixDeploy: open Angular pages";
    private const string FileTypes = @"\.(?:js|mjs|css|map|json|ico|png|jpe?g|gif|svg|webp|avif|woff2?|ttf|txt|xml|webmanifest|wasm)$";

    private static readonly (string Extension, string Type)[] MimeTypes =
    [
        (".json", "application/json"), (".webmanifest", "application/manifest+json"), (".mjs", "text/javascript"), (".woff", "font/woff"),
        (".woff2", "font/woff2"), (".wasm", "application/wasm"), (".webp", "image/webp"), (".avif", "image/avif")
    ];

    /// <param name="existing">The published web.config, or null.</param>
    /// <exception cref="FormatException">The existing file is not valid.</exception>
    public static string Create(string? existing, WebConfigOptions options)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(existing ?? "<configuration />"), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true });
            document = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new FormatException($"The frontend's web.config is not valid XML: {ex.Message}");
        }
        if (document.Root?.Name.LocalName != "configuration")
            throw new FormatException("The frontend's web.config does not start with <configuration>.");

        var server = Child(document.Root, "system.webServer");
        AddRules(server, options);
        AddMimeTypes(server);
        AddCaching(document.Root, server, options);
        return $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n{document.Root}\n";
    }

    private static void AddRules(XElement server, WebConfigOptions options)
    {
        var rules = Child(Child(server, "rewrite"), "rules");
        // A web.config that was deployed before can come back as input.
        rules.Elements("rule").Where(r => (string?)r.Attribute("name") is ProxyRule or PagesRule).Remove();

        // Someone's own rule for Angular pages keeps working; a second one would never be reached.
        var hasPagesRule = rules.Elements("rule").Any(r => ((string?)r.Element("action")?.Attribute("url") ?? "").TrimStart('/', '.', '~') is "" or "index.html"
            && (string?)r.Element("action")?.Attribute("type") == "Rewrite");
        if (!hasPagesRule)
        {
            rules.Add(new XElement("rule", new XAttribute("name", PagesRule), new XAttribute("stopProcessing", "true"),
                new XElement("match", new XAttribute("url", ".*")),
                new XElement("conditions", new XAttribute("logicalGrouping", "MatchAll"),
                    Condition("{REQUEST_FILENAME}", "matchType", "IsFile"),
                    Condition("{REQUEST_FILENAME}", "matchType", "IsDirectory"),
                    // A missing script must stay a 404. Answering with a page would hide the real problem.
                    Condition("{URL}", "pattern", FileTypes)),
                new XElement("action", new XAttribute("type", "Rewrite"), new XAttribute("url", "/index.html"))));
        }
        if (options is { ProxyPath: { } path, ProxyTarget: { } target })
        {
            var name = path.Trim('/');
            // First, so that API calls never reach the rule for pages.
            rules.AddFirst(new XElement("rule", new XAttribute("name", ProxyRule), new XAttribute("stopProcessing", "true"),
                new XElement("match", new XAttribute("url", $"^{Regex.Escape(name)}(/.*)?$")),
                new XElement("action", new XAttribute("type", "Rewrite"), new XAttribute("url", $"{target}/{name}{{R:1}}"))));
        }

        static XElement Condition(string input, string attribute, string value) =>
            new("add", new XAttribute("input", input), new XAttribute(attribute, value), new XAttribute("negate", "true"));
    }

    private static void AddMimeTypes(XElement server)
    {
        var content = Child(server, "staticContent");
        foreach (var (extension, type) in MimeTypes)
        {
            if (content.Elements("mimeMap").Any(m => extension.Equals((string?)m.Attribute("fileExtension"), StringComparison.OrdinalIgnoreCase)))
                continue;
            // The server may already know the type. Listing it twice would break the whole website, so remove it first.
            content.Elements("remove").Where(r => extension.Equals((string?)r.Attribute("fileExtension"), StringComparison.OrdinalIgnoreCase)).Remove();
            content.Add(new XElement("remove", new XAttribute("fileExtension", extension)),
                new XElement("mimeMap", new XAttribute("fileExtension", extension), new XAttribute("mimeType", type)));
        }
    }

    private static void AddCaching(XElement root, XElement server, WebConfigOptions options)
    {
        // Leave a caching policy that someone wrote alone.
        if (root.Descendants("clientCache").Any() || root.Descendants("customHeaders").Elements("add").Any(e => "Cache-Control".Equals((string?)e.Attribute("name"), StringComparison.OrdinalIgnoreCase)))
            return;
        // Browsers ask each time whether a file changed, so a new release and new settings show at once...
        Child(server, "staticContent").AddFirst(new XElement("clientCache", new XAttribute("cacheControlMode", "DisableCache")));
        // ...except for files that get a new name whenever their content changes.
        foreach (var file in options.LongLivedFiles.Take(MaxLongLivedFiles))
        {
            root.Add(new XElement("location", new XAttribute("path", file),
                new XElement("system.webServer", new XElement("staticContent",
                    new XElement("clientCache", new XAttribute("cacheControlMode", "UseMaxAge"), new XAttribute("cacheControlMaxAge", "365.00:00:00"))))));
        }
    }

    private static XElement Child(XElement parent, string name)
    {
        var child = parent.Element(name);
        if (child is null)
            parent.Add(child = new XElement(name));
        return child;
    }
}
