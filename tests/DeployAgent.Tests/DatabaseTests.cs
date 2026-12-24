using DeployAgent.Core.Databases;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Publishing;
using DeployAgent.Infrastructure.SqlServer;
using Microsoft.Data.SqlClient;

namespace DeployAgent.Tests;

/// <summary>
/// The local SQLEXPRESS instance, which also holds the developer's own databases. Everything that tests create has this
/// class's prefix and a random part, and the clean-up refuses any other name.
/// </summary>
public sealed class SqlExpress : IAsyncDisposable
{
    private const string Prefix = "GenixDeployTest_";
    private readonly List<string> _names = [];
    private readonly List<string> _files = [];

    public static readonly DatabaseConnection Connection = new(@"localhost\SQLEXPRESS", TrustServerCertificate: true);
    public SqlServerProvider Provider { get; } = new();

    public static async Task<SqlExpress> OpenAsync()
    {
        try
        {
            var server = await new SqlServerProvider().GetServerAsync(Connection);
            Assert.SkipUnless(server is { CanCreateDatabases: true, CanManageLogins: true }, "SQLEXPRESS does not allow creating databases and logins.");
        }
        catch (DatabaseException ex)
        {
            Assert.Skip($"SQLEXPRESS is not available: {ex.Message}");
        }
        return new SqlExpress();
    }

    /// <summary>Returns a name for a database or login that is removed at the end of the test.</summary>
    public string NewName(string suffix = "")
    {
        var name = $"{Prefix}{Guid.NewGuid():N}{suffix}";
        _names.Add(name);
        return name;
    }

    /// <summary>Remembers a backup that is deleted at the end of the test.</summary>
    public string TrackBackup(string path)
    {
        Assert.Contains(Prefix, path);
        _files.Add(path);
        return path;
    }

    public async Task<object?> QueryAsync(string sql, string database = "master")
    {
        await using var connection = new SqlConnection(Provider.BuildConnectionString(Connection, database) + ";Pooling=false");
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var name in _names)
        {
            Assert.StartsWith(Prefix, name);
            await Provider.DropDatabaseAsync(Connection, name);
            await Provider.DropLoginAsync(Connection, name);
        }
        // The service account owns the files, so the server has to delete them. This works for backup files only.
        foreach (var file in _files)
            await QueryAsync($"EXEC master.dbo.xp_delete_file 0, N'{file.Replace("'", "''")}'");
    }
}

public class SqlScriptTests
{
    [Fact]
    public void Splits_at_go_lines_only()
    {
        var batches = SqlScript.Split("SELECT 1\r\nGO\r\n\r\nSELECT 'a\nGO\nb'\ngo 3\n/* x /* GO */\nGO\n*/ SELECT 2 -- GO\n  GO -- done\nSELECT [G]]\nGO\n]\nGO;\nGOTO x\nGO 0\n");
        Assert.Equal([(1, 1), (3, 3), (8, 1), (12, 1)], batches.Select(b => (b.Line, b.Count)));
        Assert.Contains("'a\nGO\nb'", batches[1].Text);
        Assert.Contains("SELECT 2", batches[2].Text);
        Assert.Empty(SqlScript.Split("GO\n\nGO\n"));
        Assert.Throws<FormatException>(() => SqlScript.Split("SELECT 1\n:r other.sql"));
        Assert.Single(SqlScript.Split("SELECT '\n:r not a command\n'"));
    }

    [Fact]
    public void Finds_statements_that_leave_the_database()
    {
        Assert.Empty(SqlScript.FindRisks("USE Shop; use [shop]\n-- DROP DATABASE x\nSELECT 'USE Other'", "Shop"));
        var risks = SqlScript.FindRisks("USE [Ot]]her]\nGO\nDROP /* */ DATABASE Shop\nCREATE DATABASE Shop\nUSE master", "Shop");
        Assert.Equal(4, risks.Count);
        Assert.Contains("Ot]her", risks[0]);
    }
}

public class PasswordGeneratorTests
{
    [Fact]
    public void Creates_strong_and_different_passwords_that_fit_into_connection_strings()
    {
        var passwords = Enumerable.Range(0, 200).Select(_ => PasswordGenerator.Create()).ToList();
        Assert.Equal(200, passwords.Distinct().Count());
        Assert.All(passwords, p => Assert.Matches(@"^(?=.*[A-Z])(?=.*[a-z])(?=.*[0-9])(?=.*[-_.!*])[A-Za-z0-9_.!*-]{32}$", p));
    }
}

public class SqlServerProviderTests
{
    private static readonly DatabaseConnection Server = SqlExpress.Connection;

    [Fact]
    public async Task Creates_fills_backs_up_and_restores_a_database()
    {
        await using var sql = await SqlExpress.OpenAsync();
        var provider = sql.Provider;
        var info = await provider.GetServerAsync(Server);
        Assert.Equal(Environment.MachineName, info.MachineName, ignoreCase: true);

        // A name that would break unquoted SQL.
        var name = sql.NewName("]'; --");
        Assert.False(await provider.DatabaseExistsAsync(Server, name));
        await provider.CreateDatabaseAsync(Server, name);
        Assert.Contains(name, await provider.ListDatabasesAsync(Server));

        var printed = new List<string>();
        await provider.RunScriptAsync(Server, name, "CREATE TABLE T (Id int)\nGO\nINSERT T VALUES (1)\nGO 3\nPRINT 'done'", printed.Add);
        Assert.Equal(["done"], printed);
        Assert.Equal(3, await sql.QueryAsync("SELECT COUNT(*) FROM T", name));
        var error = await Assert.ThrowsAsync<DatabaseException>(() => provider.RunScriptAsync(Server, name, "SELECT 1\nGO\n\nSELECT 1\nSELECT nope\n", _ => { }));
        Assert.StartsWith("Line 5 of the script", error.Message);

        var backup = sql.TrackBackup($@"{info.BackupFolder.TrimEnd('\\')}\{sql.NewName()}.bak");
        await provider.BackupAsync(Server, name, backup);
        await provider.RunScriptAsync(Server, name, "DELETE T", _ => { });

        // Into a new database: the files must not collide with the original's.
        var copy = sql.NewName();
        await provider.RestoreAsync(Server, copy, backup, overwrite: false);
        Assert.Equal(3, await sql.QueryAsync("SELECT COUNT(*) FROM T", copy));

        Assert.Contains("already exists", (await Assert.ThrowsAsync<DatabaseException>(() => provider.RestoreAsync(Server, name, backup, overwrite: false))).Message);
        Assert.Equal(0, await sql.QueryAsync("SELECT COUNT(*) FROM T", name));
        await provider.RestoreAsync(Server, name, backup, overwrite: true);
        Assert.Equal(3, await sql.QueryAsync("SELECT COUNT(*) FROM T", name));

        // A failed restore leaves the database usable.
        await Assert.ThrowsAsync<DatabaseException>(() => provider.RestoreAsync(Server, name, @"C:\no\such.bak", overwrite: true));
        Assert.Equal(3, await sql.QueryAsync("SELECT COUNT(*) FROM T", name));

        await provider.DropDatabaseAsync(Server, name);
        Assert.False(await provider.DatabaseExistsAsync(Server, name));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.DropDatabaseAsync(Server, "MSDB"));
    }

    [Fact]
    public async Task A_login_gets_only_the_rights_it_needs()
    {
        await using var sql = await SqlExpress.OpenAsync();
        var provider = sql.Provider;
        var database = sql.NewName();
        var login = sql.NewName("o'neil]");
        await provider.CreateDatabaseAsync(Server, database);
        await provider.CreateLoginAsync(Server, login, "Pass'word]\"; DROP 1");
        Assert.True(await provider.LoginExistsAsync(Server, login));
        Assert.Equal(["open the database"], await provider.FindMissingRightsAsync(Server, database, login));

        var change = await provider.GrantAsync(Server, database, login, allowSchemaChanges: false);
        Assert.Equal((true, 2, true), (change.UserCreated, change.RolesAdded.Count, change.ExecuteGranted));
        Assert.Empty(await provider.FindMissingRightsAsync(Server, database, login));
        async Task<bool> CanAsync(string permission) => Equals(1, await sql.QueryAsync(
            $"EXECUTE AS LOGIN = N'{login.Replace("'", "''")}'; SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', '{permission}'); REVERT", database));
        Assert.True(await CanAsync("SELECT"));
        Assert.False(await CanAsync("CREATE TABLE"));
        Assert.False(await CanAsync("CONTROL"));

        // Again: nothing left to change. Then only the additional right is added and taken away.
        change = await provider.GrantAsync(Server, database, login, allowSchemaChanges: false);
        Assert.Equal((false, 0, false), (change.UserCreated, change.RolesAdded.Count, change.ExecuteGranted));
        change = await provider.GrantAsync(Server, database, login, allowSchemaChanges: true);
        Assert.Equal(["db_ddladmin"], change.RolesAdded);
        Assert.True(await CanAsync("CREATE TABLE"));
        await provider.RevokeAsync(Server, database, change);
        Assert.False(await CanAsync("CREATE TABLE"));
        Assert.True(await CanAsync("SELECT"));

        // A changed password can be put back without knowing it.
        Task<object?> HashAsync() => sql.QueryAsync($"SELECT CONVERT(nvarchar(1000), LOGINPROPERTY(N'{login.Replace("'", "''")}', 'PasswordHash'), 1)");
        var before = await HashAsync();
        var token = await provider.ChangePasswordAsync(Server, login, "An0ther-password'");
        Assert.NotEqual(before, await HashAsync());
        await provider.RestorePasswordAsync(Server, login, token);
        Assert.Equal(before, await HashAsync());
        Assert.Equal(true, await sql.QueryAsync($"SELECT is_policy_checked FROM sys.sql_logins WHERE name = N'{login.Replace("'", "''")}'"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RestorePasswordAsync(Server, login, "0x00; DROP"));

        // This server accepts Windows accounts only.
        if ((await provider.GetServerAsync(Server)).WindowsOnly)
            Assert.False(await provider.CanSignInAsync(Server, new DatabaseLogin(login, "Pass'word]\"; DROP 1")));
    }

    [Fact]
    public async Task Connection_problems_are_told_apart()
    {
        var provider = new SqlServerProvider();
        async Task<DatabaseProblem> FailAsync(DatabaseConnection connection) =>
            (await Assert.ThrowsAsync<DatabaseException>(() => provider.GetServerAsync(connection))).Problem;
        Assert.Equal(DatabaseProblem.ServerNotFound, await FailAsync(new DatabaseConnection("tcp:127.0.0.1,1")));
        await using var sql = await SqlExpress.OpenAsync();
        Assert.Equal(DatabaseProblem.CertificateNotTrusted, await FailAsync(Server with { TrustServerCertificate = false }));
        Assert.Equal(DatabaseProblem.SignInFailed, await FailAsync(Server with { Login = new DatabaseLogin("nobody", "x") }));
    }

    [Fact]
    public async Task Runs_a_real_migration_bundle()
    {
        var bundle = Path.Combine(Repository.Root, "samples", "SampleApi", "database", "efbundle.exe");
        Assert.SkipUnless(File.Exists(bundle), "Create the bundle first: dotnet ef migrations bundle.");
        await using var sql = await SqlExpress.OpenAsync();
        var database = sql.NewName();
        await sql.Provider.CreateDatabaseAsync(Server, database);
        var log = new List<string>();
        void Log(string line) { lock (log) log.Add(line); }
        var runner = new MigrationBundleRunner();
        await runner.RunAsync(bundle, sql.Provider.BuildConnectionString(Server, database), "Production", Log);
        Assert.Equal("Hello from the database", await sql.QueryAsync("SELECT Text FROM Messages", database));
        Assert.Contains(log, l => l.Contains("Initial"));

        var missing = sql.Provider.BuildConnectionString(Server with { Server = "tcp:127.0.0.1,1" }, database) + ";Connect Timeout=1;ConnectRetryCount=0";
        Assert.Contains("exit code", (await Assert.ThrowsAsync<DatabaseException>(() => runner.RunAsync(bundle, missing, "Production", Log))).Message);
    }
}

/// <summary>Deploys the sample apps together with a new database and lets IIS Express serve them.</summary>
public class DatabaseDeploymentTests(LocalPowerShell shell) : IisExpressTests(shell)
{
    // A Windows account that exists everywhere and that no SQL Server knows by default.
    private const string Account = @"NT SERVICE\Spooler";
    private static readonly string Samples = Path.Combine(Repository.Root, "samples", "SampleApi", "database");
    private DatabaseRequest _database = null!;
    private SqlExpress _sql = null!;

    protected override IEnumerable<Func<IDeploymentStep>> StepsBeforeWebsites()
    {
        var run = new DatabaseRun();
        yield return () => new DatabaseServerStep(_database, _sql.Provider, Resources, run);
        yield return () => new BackupDatabaseStep(_database, _sql.Provider, run);
        yield return () => new DatabaseSchemaStep(_database, _sql.Provider, new MigrationBundleRunner(), Resources, run);
        yield return () => new DatabaseAccessStep(_database, _sql.Provider, Resources, run);
        yield return () => new DatabaseConnectionStep(_database, _sql.Provider);
    }

    [Fact]
    public async Task The_backend_shows_data_from_the_new_database()
    {
        await using var sql = _sql = await SqlExpress.OpenAsync();
        Assert.SkipWhen(await sql.Provider.LoginExistsAsync(SqlExpress.Connection, Account), $"{Account} already has a login here.");
        _database = new DatabaseRequest(DatabaseMode.CreateNew, sql.NewName(), SqlExpress.Connection)
        {
            Schema = SchemaMode.SqlScript, SchemaSource = Path.Combine(Samples, "schema.sql"),
            RuntimeServer = SqlExpress.Connection.Server, RuntimeAuthentication = RuntimeAuthentication.Windows, RuntimeAccount = Account
        };
        var connectionString = sql.Provider.BuildConnectionString(_database.Runtime, _database.Name);
        Request = Request with { Database = _database, Variables = [new("ConnectionStrings__DefaultConnection", connectionString)] };
        try
        {
            // A failed first deployment removes the database and the login again.
            Fail = true;
            var failed = await DeployAsync();
            Assert.Equal(("forced", false), (failed.Error, failed.RollbackIncomplete));
            Assert.Empty(failed.KeptChanges);
            Assert.False(await sql.Provider.DatabaseExistsAsync(SqlExpress.Connection, _database.Name));
            Assert.False(await sql.Provider.LoginExistsAsync(SqlExpress.Connection, Account));
            Assert.Empty(Resources.Items);

            Fail = false;
            Assert.Null((await DeployAsync()).Error);
            Assert.Empty(await sql.Provider.FindMissingRightsAsync(SqlExpress.Connection, _database.Name, Account));
            await ServeAndCheckAsync("Shop-api", Request.BackendSite.Port, "api/message", "Hello from the database",
                new() { ["ConnectionStrings__DefaultConnection"] = connectionString });

            // Data written meanwhile survives a deployment that fails, and the user is told what stays.
            await sql.QueryAsync("INSERT Messages (Text) VALUES (N'from a user')", _database.Name);
            Fail = true;
            failed = await DeployAsync();
            Assert.Equal("forced", failed.Error);
            var note = Assert.Single(failed.KeptChanges);
            var backup = sql.TrackBackup(note[note.IndexOf(@"C:\", StringComparison.Ordinal)..(note.IndexOf(".bak", StringComparison.Ordinal) + 4)]);
            Assert.Equal(2, await sql.QueryAsync("SELECT COUNT(*) FROM Messages", _database.Name));
            Assert.True(await sql.Provider.LoginExistsAsync(SqlExpress.Connection, Account));
            Assert.Empty(await sql.Provider.FindMissingRightsAsync(SqlExpress.Connection, _database.Name, Account));

            // The backup is real.
            var copy = sql.NewName();
            await sql.Provider.RestoreAsync(SqlExpress.Connection, copy, backup, overwrite: false);
            Assert.Equal(2, await sql.QueryAsync("SELECT COUNT(*) FROM Messages", copy));
        }
        finally
        {
            // The check at the start made sure that this login did not exist before the test.
            await sql.Provider.DropLoginAsync(SqlExpress.Connection, Account);
        }
    }

    [Fact]
    public async Task Refuses_what_could_harm_other_databases()
    {
        await using var sql = _sql = await SqlExpress.OpenAsync();
        var existing = sql.NewName();
        await sql.Provider.CreateDatabaseAsync(SqlExpress.Connection, existing);
        _database = new DatabaseRequest(DatabaseMode.CreateNew, existing, SqlExpress.Connection)
        {
            RuntimeServer = SqlExpress.Connection.Server, RuntimeAuthentication = RuntimeAuthentication.Windows, RuntimeAccount = Account
        };
        async Task<string?> CheckAsync() => (await new DatabaseServerStep(_database, sql.Provider, Resources, new DatabaseRun())
            .CheckAsync(new DeploymentContext(Request, Executor, "v"), CancellationToken.None)).Problem;

        Assert.Contains("was not created for this project", await CheckAsync());
        _database = _database with { Mode = DatabaseMode.UseExisting };
        Assert.Null(await CheckAsync());
        _database = _database with { Schema = SchemaMode.RestoreBackup, SchemaSource = @"C:\x.bak" };
        Assert.Contains("type its name", await CheckAsync());
        _database = _database with { OverwriteConfirmed = true };
        Assert.Null(await CheckAsync());
        _database = _database with { Name = sql.NewName() };
        Assert.Contains("There is no database named", await CheckAsync());

        _database = _database with { Name = existing, RuntimeAuthentication = RuntimeAuthentication.SqlLogin, RuntimeAccount = "app" };
        if ((await sql.Provider.GetServerAsync(SqlExpress.Connection)).WindowsOnly)
            Assert.Contains("Windows accounts only", await CheckAsync());
        _database = _database with { Admin = new DatabaseConnection("tcp:127.0.0.1,1") };
        Assert.Contains("does not answer", await CheckAsync());
    }

    [Fact]
    public async Task The_web_server_tests_the_connection_that_the_backend_will_use()
    {
        await using var sql = _sql = await SqlExpress.OpenAsync();
        async Task<Dictionary<string, object?>> TryAsync(string connectionString) => await Executor.RunAsync<Dictionary<string, object?>>(
            TargetScript.TestDatabaseConnection, new Dictionary<string, object?> { ["ConnectionString"] = connectionString });
        Assert.DoesNotContain("Trust Server", sql.Provider.BuildConnectionString(SqlExpress.Connection, "master"));
        Assert.Equal("True", (await TryAsync(sql.Provider.BuildConnectionString(SqlExpress.Connection, "master")))["Connected"]!.ToString());
        var failed = await TryAsync(sql.Provider.BuildConnectionString(SqlExpress.Connection with { Login = new DatabaseLogin("nobody", "s3cret") }, "master"));
        Assert.Equal("False", failed["Connected"]!.ToString());
        Assert.DoesNotContain("s3cret", failed["Error"]!.ToString());

        var account = await Executor.RunAsync<Dictionary<string, object?>>(TargetScript.GetMachineAccount);
        Assert.Equal(Environment.MachineName, account["ComputerName"]!.ToString(), ignoreCase: true);
    }
}
