namespace DeployAgent.Core.Models;

/// <summary>The server profile a user edits. The port is null while the typed text is not a number.</summary>
public sealed record ServerInput
{
    public int? Id { get; init; }
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public int? Port { get; init; } = 5986;
    public bool UseHttps { get; init; } = true;
    /// <summary>Thumbprint of the one certificate that is accepted although it cannot be verified, or empty.</summary>
    public string AcceptedCertificate { get; init; } = "";
}

public sealed record ServerSummary(int Id, string Name, string Host, int Port, bool UseHttps, int ProjectCount, string? AcceptedCertificate = null);

/// <summary>A new sign-in for a server. Null means the current Windows account.</summary>
public sealed record CredentialChange(string? Reference);
