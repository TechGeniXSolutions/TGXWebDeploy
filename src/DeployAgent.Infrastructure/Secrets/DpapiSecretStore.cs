using System.Security.Cryptography;
using System.Text;
using DeployAgent.Core.Secrets;
using DeployAgent.Infrastructure.Storage;

namespace DeployAgent.Infrastructure.Secrets;

/// <summary>One file per secret, encrypted by Windows for the current user.</summary>
public sealed class DpapiSecretStore(AppDataFolder folder) : ISecretStore
{
    private const string Extension = ".secret";
    private string Root => Path.Combine(folder.Root, "secrets");

    public async Task<string> SaveAsync(string secret, CancellationToken ct = default)
    {
        var reference = Guid.NewGuid().ToString("N");
        // The reference is part of the encryption, so a file cannot stand in for another one.
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(reference), DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Root);
        await File.WriteAllBytesAsync(GetPath(reference), data, ct);
        return reference;
    }

    public async Task<string?> GetAsync(string reference, CancellationToken ct = default)
    {
        try
        {
            var data = await File.ReadAllBytesAsync(GetPath(reference), ct);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Encoding.UTF8.GetBytes(reference), DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or CryptographicException)
        {
            return null;
        }
    }

    public Task DeleteUnusedAsync(IReadOnlyCollection<string> usedReferences, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!Directory.Exists(Root))
            return;
        foreach (var path in Directory.GetFiles(Root, $"*{Extension}"))
        {
            if (!usedReferences.Contains(Path.GetFileNameWithoutExtension(path)))
                File.Delete(path);
        }
    }, ct);

    private string GetPath(string reference) => Guid.TryParseExact(reference, "N", out _)
        ? Path.Combine(Root, reference + Extension)
        : throw new ArgumentException("This is not a secret reference.", nameof(reference));
}
