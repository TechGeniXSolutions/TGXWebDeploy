using DeployAgent.Core.Models;

namespace DeployAgent.Core.Databases;

public sealed record DatabaseLogin(string UserName, string Password)
{
    // Keep the password out of logs and error messages.
    public override string ToString() => UserName;
}

/// <summary>How this tool reaches the database server. Without a login, the current Windows account signs in.</summary>
public sealed record DatabaseConnection(string Server, DatabaseLogin? Login = null, bool TrustServerCertificate = false);

/// <param name="Name">The server's own name, whatever name was used to reach it.</param>
/// <param name="WindowsOnly">The server refuses SQL logins.</param>
/// <param name="BackupFolder">Where the server itself writes backups.</param>
public sealed record DatabaseServerInfo(
    string Name, string MachineName, string Version, bool WindowsOnly, bool CanCreateDatabases, bool CanManageLogins, string BackupFolder);

/// <summary>What GrantAsync changed, so that it can be undone.</summary>
public sealed record AccessChange(string User, bool UserCreated, IReadOnlyList<string> RolesAdded, bool ExecuteGranted);

public enum DatabaseProblem { ServerNotFound, SignInFailed, CertificateNotTrusted, Failed }

public sealed class DatabaseException(DatabaseProblem problem, string message, Exception? inner = null) : Exception(message, inner)
{
    public DatabaseProblem Problem { get; } = problem;
}

/// <summary>Everything that depends on the kind of database server. SQL Server is the only one so far.</summary>
public interface IDatabaseProvider
{
    Task<DatabaseServerInfo> GetServerAsync(DatabaseConnection connection, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ListDatabasesAsync(DatabaseConnection connection, CancellationToken ct = default);
    Task<bool> DatabaseExistsAsync(DatabaseConnection connection, string database, CancellationToken ct = default);
    Task CreateDatabaseAsync(DatabaseConnection connection, string database, CancellationToken ct = default);

    /// <summary>Deletes a database for good. Callers must know that this run created it.</summary>
    Task DropDatabaseAsync(DatabaseConnection connection, string database, CancellationToken ct = default);

    /// <param name="path">The file as seen by the database server.</param>
    Task BackupAsync(DatabaseConnection connection, string database, string path, CancellationToken ct = default);

    /// <param name="path">The file as seen by the database server.</param>
    /// <param name="overwrite">Replace an existing database of this name.</param>
    Task RestoreAsync(DatabaseConnection connection, string database, string path, bool overwrite, CancellationToken ct = default);

    /// <param name="log">Receives what the script prints.</param>
    Task RunScriptAsync(DatabaseConnection connection, string database, string script, Action<string> log, CancellationToken ct = default);

    Task<bool> LoginExistsAsync(DatabaseConnection connection, string login, CancellationToken ct = default);

    /// <summary>Whether a SQL login can sign in with this password.</summary>
    Task<bool> CanSignInAsync(DatabaseConnection connection, DatabaseLogin login, CancellationToken ct = default);

    /// <param name="password">The password of a SQL login, or null for a Windows account.</param>
    Task CreateLoginAsync(DatabaseConnection connection, string login, string? password, CancellationToken ct = default);
    Task DropLoginAsync(DatabaseConnection connection, string login, CancellationToken ct = default);

    /// <summary>Changes the password and returns a token that can put the old one back.</summary>
    Task<string> ChangePasswordAsync(DatabaseConnection connection, string login, string password, CancellationToken ct = default);
    Task RestorePasswordAsync(DatabaseConnection connection, string login, string token, CancellationToken ct = default);

    /// <summary>Lets a login read and write data and run procedures, and optionally change the schema. It never gets db_owner.</summary>
    Task<AccessChange> GrantAsync(DatabaseConnection connection, string database, string login, bool allowSchemaChanges, CancellationToken ct = default);
    Task RevokeAsync(DatabaseConnection connection, string database, AccessChange change, CancellationToken ct = default);

    /// <summary>Checks as the login itself what it may do, and returns what is missing.</summary>
    Task<IReadOnlyList<string>> FindMissingRightsAsync(DatabaseConnection connection, string database, string login, CancellationToken ct = default);

    /// <summary>Builds the connection string for the deployed app or a migration tool.</summary>
    string BuildConnectionString(DatabaseConnection connection, string database);
}

/// <summary>Runs an EF Core migration bundle on this computer.</summary>
public interface IMigrationBundleRunner
{
    /// <exception cref="DatabaseException">The bundle reported an error.</exception>
    Task RunAsync(string bundlePath, string connectionString, string environment, Action<string> log, CancellationToken ct = default);
}

/// <summary>The database part of a deployment.</summary>
public sealed record DatabaseRequest(DatabaseMode Mode, string Name, DatabaseConnection Admin)
{
    public SchemaMode Schema { get; init; }

    /// <summary>The script or migration bundle on this computer, or the backup file as seen by the database server.</summary>
    public string SchemaSource { get; init; } = "";
    public bool BackupFirst { get; init; } = true;

    /// <summary>The user typed the name of the existing database that a restore replaces.</summary>
    public bool OverwriteConfirmed { get; init; }

    /// <summary>The database server's name as seen from the IIS server.</summary>
    public string RuntimeServer { get; init; } = "";
    public RuntimeAuthentication RuntimeAuthentication { get; init; }

    /// <summary>The SQL login of the backend, or a Windows account that replaces the automatic one.</summary>
    public string RuntimeAccount { get; init; } = "";
    public string RuntimePassword { get; init; } = "";

    /// <summary>The app changes its schema by itself, so its login needs the right to do that.</summary>
    public bool AllowSchemaChanges { get; init; }
    public string EnvironmentName { get; init; } = "Production";

    public DatabaseConnection Runtime => new(RuntimeServer,
        RuntimeAuthentication == RuntimeAuthentication.SqlLogin ? new DatabaseLogin(RuntimeAccount, RuntimePassword) : null, Admin.TrustServerCertificate);

    // The generated text would show the passwords.
    public override string ToString() => $"{Name} on {Admin.Server}";
}
