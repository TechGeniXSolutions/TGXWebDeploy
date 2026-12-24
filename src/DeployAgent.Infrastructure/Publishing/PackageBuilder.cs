using System.IO.Compression;
using DeployAgent.Core.Publishing;
using DeployAgent.Infrastructure.Storage;

namespace DeployAgent.Infrastructure.Publishing;

public sealed class PackageBuilder(AppDataFolder folder) : IPackageBuilder
{
    private string Root => Path.Combine(folder.Root, "packages");

    public Task<IPackage> BuildAsync(PackageSource source, CancellationToken ct = default) => Task.Run<IPackage>(() =>
    {
        // Published files can contain secrets, so the copy goes to the protected data folder, not to the shared temp folder.
        Directory.CreateDirectory(Root);
        var package = new Package(Path.Combine(Root, $"{Guid.NewGuid():N}.zip"));
        try
        {
            using var files = PublishFiles.Open(source.Path, ct);
            using var zip = ZipFile.Open(package.Path, ZipArchiveMode.Create);
            var prefix = source.Root.Length == 0 ? 0 : source.Root.Length + 1;
            foreach (var path in files.FilesUnder(source.Root).Where(p => !source.AddedFiles.ContainsKey(p[prefix..]) && !source.RemovedFiles.Contains(p[prefix..], StringComparer.OrdinalIgnoreCase)))
            {
                ct.ThrowIfCancellationRequested();
                using var from = files.OpenRead(path);
                using var to = zip.CreateEntry(path[prefix..], CompressionLevel.Fastest).Open();
                from.CopyTo(to);
                package.FileCount++;
            }
            foreach (var (name, content) in source.AddedFiles)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
                package.FileCount++;
            }
        }
        catch
        {
            package.Dispose();
            throw;
        }
        return package;
    }, ct);

    public void RemoveLeftovers()
    {
        if (!Directory.Exists(Root))
            return;
        foreach (var path in Directory.GetFiles(Root, "*.zip"))
            File.Delete(path);
    }

    private sealed class Package(string path) : IPackage
    {
        public string Path => path;
        public int FileCount { get; set; }
        public void Dispose() => File.Delete(path);
    }
}
