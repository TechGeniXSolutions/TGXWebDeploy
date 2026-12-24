using DeployAgent.Core;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Publishing;
using static DeployAgent.Infrastructure.Publishing.PublishFiles;

namespace DeployAgent.Infrastructure.Publishing;

/// <summary>Prepares the deployed copy of the frontend. The published files themselves are never changed.</summary>
public sealed class FrontendConnector(TimeProvider time) : IFrontendConnector
{
    private static readonly string[] CompressedCopies = [".gz", ".br"];

    public Task<ConnectedFrontend> ConnectAsync(string path, FrontendInfo info, FrontendConnection connection, CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            using var files = PublishFiles.Open(path, ct);
            return Connect(files, path, info, connection, ct);
        }
        catch (Exception ex) when (ex is PublishFilesException or FormatException or KeyNotFoundException)
        {
            throw new DeploymentException(ex is KeyNotFoundException
                ? $"The setting \"{connection.ConfigKey}\" is no longer in {connection.ConfigFile}. Edit the project and choose again on the Connection step."
                : ex.Message);
        }
    }, ct);

    private ConnectedFrontend Connect(PublishFiles files, string path, FrontendInfo info, FrontendConnection connection, CancellationToken ct)
    {
        // Changed files by their path below the frontend's folder.
        var changed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var details = new List<string>();
        ContentCheck? check = null;
        string Read(string name) => files.ReadText(Join(info.Root, name));
        byte[] ReadBytes(string name)
        {
            using var content = new MemoryStream();
            using var source = files.OpenRead(Join(info.Root, name));
            source.CopyTo(content);
            return content.ToArray();
        }
        var names = files.FilesUnder(info.Root).Select(p => info.Root.Length == 0 ? p : p[(info.Root.Length + 1)..]).ToList();

        switch (connection.Strategy)
        {
            case ApiUrlStrategy.RuntimeConfigFile:
                if (!names.Contains(connection.ConfigFile, StringComparer.OrdinalIgnoreCase))
                    throw new DeploymentException($"The frontend no longer contains {connection.ConfigFile}. Edit the project and choose again on the Connection step.");
                changed[connection.ConfigFile] = FrontendAddresses.SetConfigValue(Read(connection.ConfigFile), connection.ConfigKey, connection.ApiUrl);
                details.Add($"{connection.ConfigFile}: {connection.ConfigKey} = {connection.ApiUrl}");
                check = new ContentCheck(connection.ConfigFile, connection.ApiUrl);
                break;

            case ApiUrlStrategy.ReplaceInBundles:
                foreach (var name in names.Where(n => n.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)))
                {
                    ct.ThrowIfCancellationRequested();
                    var text = Read(name);
                    var updated = connection.Origins.Aggregate(text, (current, origin) => FrontendAddresses.ReplaceOrigin(current, origin, connection.BackendOrigin));
                    if (updated != text)
                        changed[name] = updated;
                }
                if (changed.Count == 0)
                {
                    throw new DeploymentException($"The frontend no longer contains {string.Join(" or ", connection.Origins)}. It may have been built with another address. "
                        + "Edit the project and choose again on the Connection step.");
                }
                details.Add($"Replace {string.Join(" and ", connection.Origins)} with {connection.BackendOrigin} in {changed.Count} {(changed.Count == 1 ? "file" : "files")}");
                check = new ContentCheck(changed.First(c => c.Value.Contains(connection.BackendOrigin)).Key, connection.BackendOrigin);
                break;

            case ApiUrlStrategy.ReverseProxy:
                details.Add($"Pass calls to {connection.ProxyPath} on to {connection.ProxyTarget}");
                break;
        }

        // Other files record checksums of the ones that changed.
        var edited = changed.ToDictionary(c => c.Key, c => FileHashes.Encode(c.Value), StringComparer.OrdinalIgnoreCase);
        if (edited.Count > 0)
        {
            var page = Read("index.html");
            var repaired = FileHashes.UpdateIntegrity(page, edited.Select(e => (ReadBytes(e.Key), e.Value)));
            if (repaired != page)
                edited["index.html"] = FileHashes.Encode(changed["index.html"] = repaired);
            if (names.Contains("ngsw.json"))
            {
                changed["ngsw.json"] = FileHashes.UpdateServiceWorker(Read("ngsw.json"), edited, time.GetUtcNow());
                details.Add("Update the service worker's file list");
            }
        }

        var webConfig = names.FirstOrDefault(n => n.Equals("web.config", StringComparison.OrdinalIgnoreCase));
        var longLived = names.Where(n => FileHashes.HasHashedName(n) && !changed.ContainsKey(n)).Order(StringComparer.Ordinal).ToList();
        changed[webConfig ?? "web.config"] = FrontendWebConfig.Create(webConfig is null ? null : Read(webConfig),
            new WebConfigOptions(connection.Strategy == ApiUrlStrategy.ReverseProxy ? connection.ProxyPath : null, connection.ProxyTarget, longLived));
        details.Add(webConfig is null ? "Add web.config, so that every page of the app can be opened directly" : "Extend web.config, so that every page of the app can be opened directly");

        // IIS could send an old compressed copy instead of the changed file.
        var stale = changed.Keys.SelectMany(name => CompressedCopies.Select(c => name + c)).Where(c => names.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        return new ConnectedFrontend(new PackageSource(path, info.Root, changed) { RemovedFiles = stale }, details, check);
    }
}
