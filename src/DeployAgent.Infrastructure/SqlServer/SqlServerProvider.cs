using System.Data;
using DeployAgent.Core.Databases;
using Microsoft.Data.SqlClient;

namespace DeployAgent.Infrastructure.SqlServer;

public sealed class SqlServerProvider : IDatabaseProvider
{
    private const int SessionKilled = 596;

    private static readonly string[] SystemDatabases = ["master", "model", "msdb", "tempdb"];

    public string BuildConnectionString(DatabaseConnection connection, string database)
    {
        // This library writes "Trust Server Certificate", which older ones, such as the one in Windows PowerShell, refuse.
        // Every version understands the spelling without spaces.
        var builder = Builder(connection, database);
        builder.Remove("Trust Server Certificate");
        return builder + (connection.TrustServerCertificate ? ";TrustServerCertificate=True" : "");
    }

    private static SqlConnectionStringBuilder Builder(DatabaseConnection connection, string database)
    {
        var builder = new SqlConnectionStringBuilder { DataSource = connection.Server.Trim(), InitialCatalog = database, Encrypt = true };
        if (connection.TrustServerCertificate)
            builder.TrustServerCertificate = true;
        if (connection.Login is { } login)
            (builder.UserID, builder.Password) = (login.UserName, login.Password);
        else
            builder.IntegratedSecurity = true;
        return builder;
    }

    // ---- Server and databases ----

    public Task<DatabaseServerInfo> GetServerAsync(DatabaseConnection connection, CancellationToken ct = default) =>
        UseAsync(connection, "master", async sql =>
        {
            // @@SERVERNAME keeps the old name after a computer was renamed; SERVERPROPERTY does not.
            await using var command = Command(sql, """
                SELECT CONVERT(nvarchar(256), SERVERPROPERTY('ServerName')), CONVERT(nvarchar(256), SERVERPROPERTY('MachineName')),
                    CONCAT(CONVERT(nvarchar(64), SERVERPROPERTY('ProductVersion')), ', ', CONVERT(nvarchar(128), SERVERPROPERTY('Edition'))),
                    CONVERT(int, SERVERPROPERTY('IsIntegratedSecurityOnly')),
                    HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE'), HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY LOGIN'),
                    CONVERT(nvarchar(500), SERVERPROPERTY('InstanceDefaultBackupPath'))
                """);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new DatabaseServerInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3) == 1,
                reader.GetInt32(4) == 1, reader.GetInt32(5) == 1, reader.IsDBNull(6) ? "" : reader.GetString(6));
        }, ct);

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(DatabaseConnection connection, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await UseAsync(connection, "master", sql => ListAsync(sql, "SELECT name FROM sys.databases WHERE database_id > 4 AND HAS_DBACCESS(name) = 1 ORDER BY name", ct), ct);
            }
            // HAS_DBACCESS uses every database for a moment. When someone removes or restores one just then, the server ends this session.
            catch (DatabaseException ex) when (attempt < 4 && ex.InnerException is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => e.Number == SessionKilled))
            {
            }
        }
    }

    public Task<bool> DatabaseExistsAsync(DatabaseConnection connection, string database, CancellationToken ct = default) =>
        UseAsync(connection, "master", async sql => await ScalarAsync(sql, "SELECT DB_ID(@name)", ct, ("@name", database)) is not null, ct);

    public Task CreateDatabaseAsync(DatabaseConnection connection, string database, CancellationToken ct = default) =>
        ExecuteAsync(connection, "master", $"CREATE DATABASE {Quote(database)}", ct);

    public async Task DropDatabaseAsync(DatabaseConnection connection, string database, CancellationToken ct = default)
    {
        Protect(database);
        await ExecuteAsync(connection, "master", $"""
            IF DB_ID(@name) IS NOT NULL
            BEGIN
                ALTER DATABASE {Quote(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE {Quote(database)};
            END
            """, ct, ("@name", database));
    }

    // COPY_ONLY leaves the server's own backup schedule undisturbed.
    public Task BackupAsync(DatabaseConnection connection, string database, string path, CancellationToken ct = default) =>
        ExecuteAsync(connection, "master", $"BACKUP DATABASE {Quote(database)} TO DISK = @path WITH COPY_ONLY, CHECKSUM, INIT", ct, ("@path", path));

    public Task RestoreAsync(DatabaseConnection connection, string database, string path, bool overwrite, CancellationToken ct = default)
    {
        Protect(database);
        return UseAsync(connection, "master", async sql =>
        {
            var exists = await ScalarAsync(sql, "SELECT DB_ID(@name)", ct, ("@name", database)) is not null;
            if (exists && !overwrite)
                throw new DatabaseException(DatabaseProblem.Failed, $"The database {database} already exists.");

            // The files in the backup carry the paths of the server it came from. Put them where this server keeps its own.
            var data = (string)(await ScalarAsync(sql, "SELECT CONVERT(nvarchar(500), SERVERPROPERTY('InstanceDefaultDataPath'))", ct))!;
            var log = (string)(await ScalarAsync(sql, "SELECT CONVERT(nvarchar(500), SERVERPROPERTY('InstanceDefaultLogPath'))", ct))!;
            var files = new List<(string Name, bool IsLog)>();
            await using (var command = Command(sql, "RESTORE FILELISTONLY FROM DISK = @path", ("@path", path)))
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                    files.Add((reader.GetString(reader.GetOrdinal("LogicalName")), reader.GetString(reader.GetOrdinal("Type")) == "L"));
            }
            var fileName = string.Concat(database.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var moves = files.Select((f, i) => $", MOVE @file{i} TO @to{i}");
            var parameters = files.SelectMany((f, i) => new (string, object?)[]
            {
                ($"@file{i}", f.Name),
                ($"@to{i}", Combine(f.IsLog ? log : data, $"{fileName}{(i == 0 ? "" : $"_{i}")}{(f.IsLog ? "_log.ldf" : i == 0 ? ".mdf" : ".ndf")}"))
            });

            if (exists)
                await ExecuteAsync(sql, $"ALTER DATABASE {Quote(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ct);
            try
            {
                await ExecuteAsync(sql, $"RESTORE DATABASE {Quote(database)} FROM DISK = @path WITH RECOVERY{(exists ? ", REPLACE" : "")}{string.Concat(moves)}", ct,
                    [("@path", path), .. parameters]);
            }
            finally
            {
                // After a failed restore the old database is still there and must be usable again.
                await ExecuteAsync(sql, $"IF DATABASEPROPERTYEX(@name, 'UserAccess') <> 'MULTI_USER' ALTER DATABASE {Quote(database)} SET MULTI_USER WITH ROLLBACK IMMEDIATE",
                    CancellationToken.None, ("@name", database));
            }
            return true;
        }, ct);
    }

    public Task RunScriptAsync(DatabaseConnection connection, string database, string script, Action<string> log, CancellationToken ct = default) =>
        UseAsync(connection, database, async sql =>
        {
            sql.InfoMessage += (_, e) => log(e.Message);
            foreach (var batch in SqlScript.Split(script))
            {
                for (var i = 0; i < batch.Count; i++)
                {
                    try
                    {
                        await ExecuteAsync(sql, batch.Text, ct);
                    }
                    catch (SqlException ex) when (!ct.IsCancellationRequested)
                    {
                        throw new DatabaseException(DatabaseProblem.Failed, $"Line {batch.Line + Math.Max(ex.LineNumber, 1) - 1} of the script: {ex.Message}", ex);
                    }
                }
            }
            return true;
        }, ct);

    // ---- Logins ----

    public Task<bool> LoginExistsAsync(DatabaseConnection connection, string login, CancellationToken ct = default) =>
        UseAsync(connection, "master", async sql => await ScalarAsync(sql, "SELECT principal_id FROM sys.server_principals WHERE name = @name", ct, ("@name", login)) is not null, ct);

    public async Task<bool> CanSignInAsync(DatabaseConnection connection, DatabaseLogin login, CancellationToken ct = default)
    {
        try
        {
            return await UseAsync(connection with { Login = login }, "master", _ => Task.FromResult(true), ct);
        }
        catch (DatabaseException ex) when (ex.Problem == DatabaseProblem.SignInFailed)
        {
            return false;
        }
    }

    // CREATE LOGIN takes no parameters for the password, so let the server itself quote it.
    public Task CreateLoginAsync(DatabaseConnection connection, string login, string? password, CancellationToken ct = default) => password is null
        ? ExecuteAsync(connection, "master", $"CREATE LOGIN {Quote(login)} FROM WINDOWS", ct)
        : ExecuteAsync(connection, "master", $"""
            DECLARE @sql nvarchar(max) = N'CREATE LOGIN {QuoteInText(login)} WITH PASSWORD = N''' + REPLACE(@password, N'''', N'''''') + N''', CHECK_EXPIRATION = OFF';
            EXEC (@sql);
            """, ct, ("@password", password));

    public Task DropLoginAsync(DatabaseConnection connection, string login, CancellationToken ct = default) =>
        ExecuteAsync(connection, "master", $"IF SUSER_ID(@name) IS NOT NULL DROP LOGIN {Quote(login)}", ct, ("@name", login));

    public Task<string> ChangePasswordAsync(DatabaseConnection connection, string login, string password, CancellationToken ct = default) =>
        UseAsync(connection, "master", async sql =>
        {
            var hash = await ScalarAsync(sql, "SELECT CONVERT(nvarchar(1000), LOGINPROPERTY(@name, 'PasswordHash'), 1)", ct, ("@name", login)) as string ?? "";
            await ExecuteAsync(sql, $"""
                DECLARE @sql nvarchar(max) = N'ALTER LOGIN {QuoteInText(login)} WITH PASSWORD = N''' + REPLACE(@password, N'''', N'''''') + N'''';
                EXEC (@sql);
                """, ct, ("@password", password));
            return hash;
        }, ct);

    public Task RestorePasswordAsync(DatabaseConnection connection, string login, string token, CancellationToken ct = default) =>
        token.StartsWith("0x") && token[2..].All(char.IsAsciiHexDigit)
            // SQL Server accepts a hash only while the password policy is off for the login.
            ? ExecuteAsync(connection, "master", $"""
                DECLARE @policy bit = (SELECT is_policy_checked FROM sys.sql_logins WHERE name = @name);
                IF @policy = 1 ALTER LOGIN {Quote(login)} WITH CHECK_POLICY = OFF;
                ALTER LOGIN {Quote(login)} WITH PASSWORD = {token} HASHED;
                IF @policy = 1 ALTER LOGIN {Quote(login)} WITH CHECK_POLICY = ON;
                """, ct, ("@name", login))
            : throw new ArgumentException("This is not a password token.", nameof(token));

    public Task<AccessChange> GrantAsync(DatabaseConnection connection, string database, string login, bool allowSchemaChanges, CancellationToken ct = default) =>
        UseAsync(connection, database, async sql =>
        {
            var user = await ScalarAsync(sql, "SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@login)", ct, ("@login", login)) as string;
            // The owner of the database can already do everything.
            if (user == "dbo")
                return new AccessChange(user, false, [], false);

            var created = false;
            if (user is null)
            {
                user = login;
                // A restored database can contain this user, but tied to the login of another server.
                if (await ScalarAsync(sql, "SELECT DATABASE_PRINCIPAL_ID(@user)", ct, ("@user", user)) is not null)
                {
                    await ExecuteAsync(sql, $"ALTER USER {Quote(user)} WITH LOGIN = {Quote(login)}", ct);
                }
                else
                {
                    await ExecuteAsync(sql, $"CREATE USER {Quote(user)} FOR LOGIN {Quote(login)}", ct);
                    created = true;
                }
            }

            var added = new List<string>();
            foreach (var role in allowSchemaChanges ? ["db_datareader", "db_datawriter", "db_ddladmin"] : new[] { "db_datareader", "db_datawriter" })
            {
                if (Equals(await ScalarAsync(sql, "SELECT IS_ROLEMEMBER(@role, @user)", ct, ("@role", role), ("@user", user)), 1))
                    continue;
                await ExecuteAsync(sql, $"ALTER ROLE {Quote(role)} ADD MEMBER {Quote(user)}", ct);
                added.Add(role);
            }
            var canExecute = await ScalarAsync(sql,
                "SELECT 1 FROM sys.database_permissions WHERE class = 0 AND type = 'EX' AND state IN ('G', 'W') AND grantee_principal_id = DATABASE_PRINCIPAL_ID(@user)", ct, ("@user", user)) is not null;
            if (!canExecute)
                await ExecuteAsync(sql, $"GRANT EXECUTE TO {Quote(user)}", ct);
            return new AccessChange(user, created, added, !canExecute);
        }, ct);

    public Task RevokeAsync(DatabaseConnection connection, string database, AccessChange change, CancellationToken ct = default) =>
        UseAsync(connection, database, async sql =>
        {
            var user = Quote(change.User);
            if (change.UserCreated)
            {
                await ExecuteAsync(sql, $"IF DATABASE_PRINCIPAL_ID(@user) IS NOT NULL DROP USER {user}", ct, ("@user", change.User));
                return true;
            }
            foreach (var role in change.RolesAdded)
                await ExecuteAsync(sql, $"ALTER ROLE {Quote(role)} DROP MEMBER {user}", ct);
            if (change.ExecuteGranted)
                await ExecuteAsync(sql, $"REVOKE EXECUTE FROM {user}", ct);
            return true;
        }, ct);

    public Task<IReadOnlyList<string>> FindMissingRightsAsync(DatabaseConnection connection, string database, string login, CancellationToken ct = default) =>
        UseAsync(connection, "master", async sql =>
        {
            // Act as the login itself, starting outside the database, so that this also shows whether it can get in.
            await ExecuteAsync(sql, $"EXECUTE AS LOGIN = @login", ct, ("@login", login));
            try
            {
                if (!Equals(await ScalarAsync(sql, "SELECT HAS_DBACCESS(@name)", ct, ("@name", database)), 1))
                    return (IReadOnlyList<string>)["open the database"];
                await using var command = Command(sql, """
                    SELECT permission FROM (VALUES ('SELECT', 'read data'), ('INSERT', 'add data'), ('UPDATE', 'change data'),
                        ('DELETE', 'delete data'), ('EXECUTE', 'run procedures')) AS wanted(name, permission)
                    WHERE HAS_PERMS_BY_NAME(QUOTENAME(@name), 'DATABASE', wanted.name) = 0
                    """, ("@name", database));
                await using var reader = await command.ExecuteReaderAsync(ct);
                var missing = new List<string>();
                while (await reader.ReadAsync(ct))
                    missing.Add(reader.GetString(0));
                return missing;
            }
            finally
            {
                await ExecuteAsync(sql, "REVERT", CancellationToken.None);
            }
        }, ct);

    // ---- Helpers ----

    private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]")}]";

    /// <summary>Quotes a name that stands inside a T-SQL text, where quotes must be doubled as well.</summary>
    private static string QuoteInText(string identifier) => Quote(identifier).Replace("'", "''");

    private static string Combine(string folder, string file) => folder.TrimEnd('\\', '/') + (folder.Contains('/') ? "/" : "\\") + file;

    private static void Protect(string database)
    {
        if (SystemDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"{database} belongs to SQL Server itself.", nameof(database));
    }

    private static SqlCommand Command(SqlConnection sql, string text, params (string Name, object? Value)[] parameters)
    {
        // Backups and migrations can take long; the user can cancel instead.
        var command = new SqlCommand(text, sql) { CommandTimeout = 0 };
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static async Task ExecuteAsync(SqlConnection sql, string text, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(sql, text, parameters);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static Task ExecuteAsync(DatabaseConnection connection, string database, string text, CancellationToken ct, params (string Name, object? Value)[] parameters) =>
        UseAsync(connection, database, async sql =>
        {
            await ExecuteAsync(sql, text, ct, parameters);
            return true;
        }, ct);

    private static async Task<object?> ScalarAsync(SqlConnection sql, string text, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(sql, text, parameters);
        return await command.ExecuteScalarAsync(ct) is var value and not DBNull ? value : null;
    }

    private static async Task<IReadOnlyList<string>> ListAsync(SqlConnection sql, string text, CancellationToken ct)
    {
        await using var command = Command(sql, text);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<string>();
        while (await reader.ReadAsync(ct))
            items.Add(reader.GetString(0));
        return items;
    }

    private static async Task<T> UseAsync<T>(DatabaseConnection connection, string database, Func<SqlConnection, Task<T>> work, CancellationToken ct)
    {
        var builder = Builder(connection, database);
        // A pooled connection would keep databases in use and could carry on after a password changed.
        builder.Pooling = false;
        builder.ConnectTimeout = 10;
        await using var sql = new SqlConnection(builder.ToString());
        try
        {
            await sql.OpenAsync(ct).ConfigureAwait(false);
            return await work(sql).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (SqlException ex)
        {
            throw new DatabaseException(Classify(ex, sql.State != ConnectionState.Open), ex.Message, ex);
        }
    }

    private static DatabaseProblem Classify(SqlException ex, bool whileConnecting)
    {
        if (ex.Number is 18456 or 18452 or 18486 or 18487 or 18488 or 4060 or 916)
            return DatabaseProblem.SignInFailed;
        if (!whileConnecting)
            return DatabaseProblem.Failed;
        // 0x80090325 and its neighbors: Windows could not verify the certificate of the encrypted connection.
        return unchecked((uint)ex.Number) is >= 0x80090300 and <= 0x80090370 ? DatabaseProblem.CertificateNotTrusted : DatabaseProblem.ServerNotFound;
    }
}
