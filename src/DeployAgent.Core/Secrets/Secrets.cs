using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using DeployAgent.Core.Targets;

namespace DeployAgent.Core.Secrets;

/// <summary>Keeps secrets encrypted for the current Windows user. Callers store only the returned reference.</summary>
public interface ISecretStore
{
    Task<string> SaveAsync(string secret, CancellationToken ct = default);

    /// <summary>Returns null when the secret does not exist or belongs to another Windows user or computer.</summary>
    Task<string?> GetAsync(string reference, CancellationToken ct = default);

    /// <summary>Deletes every secret whose reference is not in the list.</summary>
    Task DeleteUnusedAsync(IReadOnlyCollection<string> usedReferences, CancellationToken ct = default);
}

public interface ISecretMasker
{
    /// <summary>Hides this value wherever it appears from now on.</summary>
    void Register(string secret);
    string Mask(string text);
}

/// <summary>Removes known secrets and connection string passwords from text.</summary>
public sealed partial class SecretMasker : ISecretMasker
{
    public const string Hidden = "••••••";

    private readonly Lock _lock = new();
    private volatile string[] _secrets = [];

    [GeneratedRegex("""\b(password|pwd)(\s*=\s*)("[^"]*"|'[^']*'|[^;\r\n]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionStringPassword();

    public void Register(string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return;
        // Also hide the form the secret takes inside JSON.
        var encoded = JsonEncodedText.Encode(secret).ToString();
        lock (_lock)
        {
            // Longest first, so that a secret containing another one is hidden completely.
            _secrets = [.. _secrets.Append(secret).Append(encoded).Distinct().OrderByDescending(s => s.Length)];
        }
    }

    public string Mask(string text)
    {
        foreach (var secret in _secrets)
            text = text.Replace(secret, Hidden, StringComparison.Ordinal);
        return ConnectionStringPassword().Replace(text, $"$1$2{Hidden}");
    }
}

/// <summary>Saves and loads sign-in details, and makes sure their passwords are masked everywhere.</summary>
public sealed class CredentialVault(ISecretStore store, ISecretMasker masker, IProjectRepository projects)
{
    /// <summary>Deletes saved passwords that nothing uses any more.</summary>
    public async Task CleanUpAsync(CancellationToken ct = default)
    {
        try
        {
            await store.DeleteUnusedAsync(await projects.ListSecretReferencesAsync(ct), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is encrypted and no longer used. The next clean-up tries again.
        }
    }

    /// <summary>Saves the value of a backend setting and returns its reference.</summary>
    public Task<string> SaveValueAsync(string value, CancellationToken ct = default)
    {
        masker.Register(value);
        return store.SaveAsync(value, ct);
    }

    /// <summary>Returns null when this Windows user cannot read the value.</summary>
    public async Task<string?> GetValueAsync(string reference, CancellationToken ct = default)
    {
        var value = await store.GetAsync(reference, ct);
        if (value is not null)
            masker.Register(value);
        return value;
    }

    public Task<string> SaveAsync(TargetCredential credential, CancellationToken ct = default)
    {
        masker.Register(credential.Password);
        return store.SaveAsync(JsonSerializer.Serialize(credential), ct);
    }

    public async Task<TargetCredential?> GetAsync(string reference, CancellationToken ct = default)
    {
        if (await store.GetAsync(reference, ct) is not { } json)
            return null;
        var credential = JsonSerializer.Deserialize<TargetCredential>(json)!;
        masker.Register(credential.Password);
        return credential;
    }
}

public sealed class CredentialUnavailableException()
    : Exception("The saved password for this server cannot be read. It belongs to another Windows user or computer. Edit the server and enter it again.");

/// <summary>Builds the connection for a saved server.</summary>
public sealed class ConnectionResolver(IServerRepository servers, CredentialVault vault)
{
    /// <param name="serverId">The saved server, or null for this computer.</param>
    /// <exception cref="CredentialUnavailableException">A password is saved, but this Windows user cannot read it.</exception>
    public async Task<TargetConnection> ResolveAsync(int? serverId, CancellationToken ct = default)
    {
        if (serverId is not { } id)
            return TargetConnection.Local;
        var server = await servers.GetInputAsync(id, ct) ?? throw new InvalidOperationException("This server no longer exists.");
        TargetCredential? credential = null;
        if (await servers.GetCredentialReferenceAsync(id, ct) is { } reference)
            credential = await vault.GetAsync(reference, ct) ?? throw new CredentialUnavailableException();
        return new TargetConnection(TargetKind.Remote, server.Host, server.Port!.Value, server.UseHttps, server.AcceptedCertificate, credential);
    }
}
