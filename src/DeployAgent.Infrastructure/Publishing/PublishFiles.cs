using System.IO.Compression;

namespace DeployAgent.Infrastructure.Publishing;

/// <summary>A read-only view of publish output that is the same for a folder and a .zip. Paths use forward slashes.</summary>
internal sealed class PublishFiles : IDisposable
{
    private readonly ZipArchive? _zip;
    private readonly Dictionary<string, Func<Stream>> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _lengths = new(StringComparer.OrdinalIgnoreCase);

    private PublishFiles(ZipArchive? zip) => _zip = zip;

    public IEnumerable<string> Paths => _open.Keys;

    /// <exception cref="PublishFilesException">The source does not exist or is not safe to use.</exception>
    public static PublishFiles Open(string path, CancellationToken ct)
    {
        if (Directory.Exists(path))
            return OpenFolder(path, ct);
        if (!File.Exists(path))
            throw new PublishFilesException("This folder or file does not exist.");
        if (!Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new PublishFilesException("Choose a folder or a .zip file.");
        return OpenZip(path, ct);
    }

    public bool Exists(string path) => _open.ContainsKey(path);
    public long GetLength(string path) => _lengths[path];
    public Stream OpenRead(string path) => _open[path]();

    public string ReadText(string path)
    {
        using var reader = new StreamReader(OpenRead(path));
        return reader.ReadToEnd();
    }

    /// <summary>Lists the files directly inside a folder; the root is an empty string.</summary>
    public IEnumerable<string> FilesIn(string folder) => Paths.Where(p => FolderOf(p).Equals(folder, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<string> FilesUnder(string folder) =>
        folder.Length == 0 ? Paths : Paths.Where(p => p.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));

    public static string FolderOf(string path) => path.LastIndexOf('/') is >= 0 and var slash ? path[..slash] : "";
    public static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];
    public static string Join(string folder, string name) => folder.Length == 0 ? name : $"{folder}/{name}";

    public void Dispose() => _zip?.Dispose();

    private static PublishFiles OpenFolder(string root, CancellationToken ct)
    {
        var files = new PublishFiles(null);
        // Links could lead outside the chosen folder, so they are not followed. Hidden files are included.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
            files._open[relative] = file.OpenRead;
            files._lengths[relative] = file.Length;
        }
        return files;
    }

    private static PublishFiles OpenZip(string path, CancellationToken ct)
    {
        ZipArchive zip;
        try
        {
            zip = ZipFile.OpenRead(path);
        }
        catch (InvalidDataException)
        {
            throw new PublishFilesException("This .zip file is damaged or is not a .zip file.");
        }

        var files = new PublishFiles(zip);
        try
        {
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName.Replace('\\', '/');
                if (!IsSafe(name))
                    throw new PublishFilesException($"This .zip file is not safe to use: \"{entry.FullName}\" would be placed outside the target folder.");
                if (name.EndsWith('/'))
                    continue;
                if (!files._open.TryAdd(name, entry.Open))
                    throw new PublishFilesException($"This .zip file contains \"{name}\" more than once.");
                files._lengths[name] = entry.Length;
            }
            return files;
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    // Also refuses names that Windows would change or treat as a device or stream.
    private static bool IsSafe(string name) => !name.StartsWith('/') && name.TrimEnd('/').Split('/').All(part =>
        part.Length > 0 && part is not "." and not ".." && part.IndexOfAny([':', '*', '?', '"', '<', '>', '|', '\0']) < 0
        && !part.EndsWith('.') && !part.EndsWith(' '));
}

internal sealed class PublishFilesException(string message) : Exception(message);
