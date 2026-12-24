using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeployAgent.Core.Publishing;

/// <param name="Path">The value's place in the file, with dots, such as "api.url".</param>
/// <param name="IsLikely">Its name or value looks like the address of an API.</param>
public sealed record ConfigValue(string Path, string Value, bool IsLikely);

/// <summary>A settings file that the frontend loads when it starts.</summary>
public sealed record ConfigFile(string Path, IReadOnlyList<ConfigValue> Values);

/// <summary>A server address that is compiled into the JavaScript files.</summary>
/// <param name="Origin">Protocol, host and port, such as https://localhost:7001.</param>
/// <param name="Example">One complete address that starts with it.</param>
public sealed record CompiledOrigin(string Origin, int Count, IReadOnlyList<string> Files, string Example, bool IsLikely);

/// <summary>What a published frontend reveals about how it finds its backend.</summary>
public sealed record FrontendClues(IReadOnlyList<ConfigFile> ConfigFiles, IReadOnlyList<CompiledOrigin> Origins, string? RelativePath)
{
    public static readonly FrontendClues None = new([], [], null);
}

/// <summary>Finds and changes addresses in published files. Works on text only.</summary>
public static partial class FrontendAddresses
{
    // Documentation, namespaces and public libraries: never the app's own backend.
    private static readonly string[] KnownHosts =
        ["angular.dev", "angular.io", "g.co", "w3.org", "github.com", "schema.org", "googleapis.com", "gstatic.com", "mozilla.org", "reactivex.io", "rxjs.dev", "npmjs.com", "json-schema.org"];

    // The part up to the port. What follows must not continue the host or port.
    [GeneratedRegex(@"\b(https?://(?:\[[0-9a-f:.]+\]|[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?)(?::\d{1,5})?)(?![a-z0-9:]|\.[a-z0-9])(/[^\s""'`<>\\)$]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex AbsoluteAddress();

    [GeneratedRegex(@"[""'`](/api)(?=[/""'`?])", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeApi();

    [GeneratedRegex(@"api|url|endpoint|backend|server|baseaddress", RegexOptions.IgnoreCase)]
    private static partial Regex LikelyName();

    [GeneratedRegex(@"^(?:https?://|/api\b)", RegexOptions.IgnoreCase)]
    private static partial Regex LikelyValue();

    [GeneratedRegex(@"(?:^|/)(?:[\w.-]*(?:config|env|environment|settings)[\w.-]*)\.json$", RegexOptions.IgnoreCase)]
    private static partial Regex ConfigFileName();

    public static bool IsConfigFile(string path) => ConfigFileName().IsMatch(path) && !path.EndsWith("ngsw.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lists the text values of a settings file, or returns null when it is not one.</summary>
    public static ConfigFile? ReadConfig(string path, string json)
    {
        try
        {
            if (JsonNode.Parse(json, documentOptions: JsonOptions) is not JsonObject root)
                return null;
            var values = new List<ConfigValue>();
            Collect(root, "");
            return new ConfigFile(path, [.. values.OrderByDescending(v => v.IsLikely)]);

            void Collect(JsonObject parent, string prefix)
            {
                foreach (var (name, node) in parent)
                {
                    if (node is JsonObject child)
                        Collect(child, $"{prefix}{name}.");
                    // A dot in a name would make its place ambiguous.
                    else if (node is JsonValue value && value.TryGetValue(out string? text) && !name.Contains('.'))
                        values.Add(new ConfigValue(prefix + name, text, LikelyValue().IsMatch(text) || (LikelyName().IsMatch(name) && !text.Contains(' '))));
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Sets one text value of a settings file and keeps everything else.</summary>
    public static string SetConfigValue(string json, string path, string value)
    {
        var root = JsonNode.Parse(json, documentOptions: JsonOptions)!;
        var names = path.Split('.');
        var parent = names[..^1].Aggregate(root, (node, name) => node[name] ?? throw new KeyNotFoundException(path));
        if (parent[names[^1]] is not JsonValue current || !current.TryGetValue(out string? _))
            throw new KeyNotFoundException(path);
        parent[names[^1]] = value;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Lists the server addresses in JavaScript files, the most likely backend first.</summary>
    public static IReadOnlyList<CompiledOrigin> FindOrigins(IEnumerable<(string Path, string Text)> scripts)
    {
        var found = new Dictionary<string, (int Count, HashSet<string> Files, string Example, bool Likely)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, text) in scripts)
        {
            foreach (Match match in AbsoluteAddress().Matches(text))
            {
                var origin = match.Groups[1].Value;
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || KnownHosts.Any(h => uri.Host == h || uri.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var likely = SiteUrl.IsLoopback(uri.Host) || uri.HostNameType != UriHostNameType.Dns || !uri.IsDefaultPort
                    || uri.Host.StartsWith("api.", StringComparison.OrdinalIgnoreCase) || match.Groups[2].Value.StartsWith("/api", StringComparison.OrdinalIgnoreCase);
                var entry = found.GetValueOrDefault(origin, (0, [], match.Value, false));
                entry.Files.Add(path);
                found[origin] = (entry.Count + 1, entry.Files, entry.Example.Length >= match.Value.Length ? entry.Example : match.Value, entry.Likely || likely);
            }
        }
        return [.. found.Select(f => new CompiledOrigin(f.Key, f.Value.Count, [.. f.Value.Files.Order()], f.Value.Example, f.Value.Likely))
            .OrderByDescending(o => o.IsLikely).ThenByDescending(o => o.Count).ThenBy(o => o.Origin, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Returns "/api" when a script calls an address without a server name, or null.</summary>
    public static string? FindRelativeApi(string script) => RelativeApi().Match(script) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Replaces a server address and keeps the paths behind it. Longer hosts and ports that only start the same are left alone.</summary>
    public static string ReplaceOrigin(string script, string origin, string replacement) => Regex.Replace(
        script, $@"(?<![\w.-]){Regex.Escape(origin)}(?![\w:]|\.\w|-\w)", replacement.Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

/// <summary>Repairs the checksums that browsers and Angular's service worker compare with changed files.</summary>
public static partial class FileHashes
{
    [GeneratedRegex(@"[.-](?:[A-Z0-9]{8}|[0-9a-f]{16,20})\.(?:js|css|mjs|woff2?|ttf|png|jpe?g|gif|svg|webp|avif|ico)$")]
    private static partial Regex HashedName();

    /// <summary>Whether a file's name contains a checksum of its content, so that browsers may keep it for good.</summary>
    public static bool HasHashedName(string path) => HashedName().IsMatch(path);

    /// <summary>
    /// Replaces the old checksums of changed files wherever a page mentions them: in script and link tags, and in the
    /// import map that newer Angular versions use for the files they load later.
    /// </summary>
    public static string UpdateIntegrity(string html, IEnumerable<(byte[] Old, byte[] New)> files)
    {
        foreach (var (old, updated) in files)
        {
            html = html.Replace("sha256-" + Convert.ToBase64String(SHA256.HashData(old)), "sha256-" + Convert.ToBase64String(SHA256.HashData(updated)))
                .Replace("sha384-" + Convert.ToBase64String(SHA384.HashData(old)), "sha384-" + Convert.ToBase64String(SHA384.HashData(updated)))
                .Replace("sha512-" + Convert.ToBase64String(SHA512.HashData(old)), "sha512-" + Convert.ToBase64String(SHA512.HashData(updated)));
        }
        return html;
    }

    /// <summary>Updates the hashes in ngsw.json, the list of files that Angular's service worker keeps.</summary>
    /// <param name="files">Changed files by their path below the frontend's folder.</param>
    public static string UpdateServiceWorker(string manifest, IReadOnlyDictionary<string, byte[]> files, DateTimeOffset now)
    {
        var root = JsonNode.Parse(manifest)!.AsObject();
        if (root["hashTable"] is JsonObject table)
        {
            foreach (var (path, content) in files)
            {
                // The names can start with the app's base path.
                var name = table.Select(e => e.Key).FirstOrDefault(k => k == "/" + path || k.EndsWith("/" + path, StringComparison.Ordinal));
                if (name is not null)
                    table[name] = Convert.ToHexStringLower(SHA1.HashData(content));
            }
        }
        // The service worker looks for a new version by comparing this file.
        if (root["timestamp"] is not null)
            root["timestamp"] = long.Parse(now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>The bytes that end up in the deployed copy.</summary>
    public static byte[] Encode(string text) => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
}
