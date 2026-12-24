using DeployAgent.Core.Models;

namespace DeployAgent.Core.Abstractions;

public interface IProjectRepository
{
    Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken ct = default);
    Task<ProjectInput?> GetInputAsync(int id, CancellationToken ct = default);

    /// <summary>Lists every secret store reference that the database still uses.</summary>
    Task<IReadOnlyCollection<string>> ListSecretReferencesAsync(CancellationToken ct = default);

    /// <summary>Creates or updates a project and returns its id.</summary>
    /// <exception cref="DuplicateProjectNameException">Another project already has the name.</exception>
    Task<int> SaveAsync(ProjectInput input, CancellationToken ct = default);

    /// <summary>Removes the project and its history from this tool. Nothing on the target changes.</summary>
    Task DeleteAsync(int id, CancellationToken ct = default);
}

/// <summary>Saved profiles of remote servers. Projects refer to them, so each server is set up once.</summary>
public interface IServerRepository
{
    Task<IReadOnlyList<ServerSummary>> ListAsync(CancellationToken ct = default);
    Task<ServerInput?> GetInputAsync(int id, CancellationToken ct = default);

    /// <summary>Returns the secret store reference of the server's sign-in, or null when none is saved.</summary>
    Task<string?> GetCredentialReferenceAsync(int id, CancellationToken ct = default);

    /// <summary>Creates or updates a server and returns its id.</summary>
    /// <param name="credential">A new sign-in, or null to keep the saved one.</param>
    /// <exception cref="DuplicateServerException">Another server has the same name or address.</exception>
    Task<int> SaveAsync(ServerInput input, CredentialChange? credential = null, CancellationToken ct = default);

    /// <exception cref="ServerInUseException">Something still depends on the server.</exception>
    Task DeleteAsync(int id, CancellationToken ct = default);
}

public interface IDeploymentRepository
{
    /// <summary>Lists a project's deployments, newest first.</summary>
    Task<IReadOnlyList<DeploymentSummary>> ListAsync(int projectId, CancellationToken ct = default);
}

public interface IAppSettingsStore
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
}

public sealed class DuplicateServerException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class ServerInUseException(string message) : Exception(message);

public sealed class DuplicateProjectNameException(string name, Exception? inner = null)
    : Exception($"A project named \"{name}\" already exists.", inner);
