using System.Security.Cryptography;
using DeployAgent.Core.Databases;
using DeployAgent.Core.Models;
using DeployAgent.Core.Targets;

namespace DeployAgent.Core.Deployment;

/// <summary>What the database steps of one run learn and share.</summary>
public sealed class DatabaseRun
{
    public DatabaseServerInfo? Server { get; set; }
    public bool Existed { get; set; }

    /// <summary>This run created the database. Only then may a rollback delete it.</summary>
    public bool Created { get; set; }
    public string? BackupPath { get; set; }

    /// <summary>The account that the backend signs in with.</summary>
    public string Account { get; set; } = "";
    public bool AccountIsPool { get; set; }
}

public static class DatabaseHelp
{
    public static (string Title, string Detail) Explain(DatabaseException error, DatabaseConnection connection) => error.Problem switch
    {
        DatabaseProblem.ServerNotFound => ("The database server does not answer",
            $"Nothing answers at \"{connection.Server}\". Check the name; a named instance looks like SERVER\\SQLEXPRESS. For another computer, "
            + "TCP/IP must be enabled in SQL Server Configuration Manager and its firewall must allow the connection."),
        DatabaseProblem.CertificateNotTrusted => ("The database server's certificate is not trusted",
            "The connection is encrypted, but this computer cannot verify the server. That is normal for a SQL Server without its own certificate. "
            + "If you are sure this is your server, choose to trust its certificate."),
        DatabaseProblem.SignInFailed => ("Sign-in to the database server was refused",
            connection.Login is null
                ? "Your Windows account may not sign in there. Ask its administrator for access, or use a SQL login."
                : "Check the user name and password. The server may also accept Windows accounts only."),
        _ => ("The database server reported a problem", error.Message)
    };
}

/// <summary>Creates strong passwords that are safe inside connection strings.</summary>
public static class PasswordGenerator
{
    private static readonly string[] Classes = ["ABCDEFGHJKLMNPQRSTUVWXYZ", "abcdefghijkmnopqrstuvwxyz", "23456789", "-_.!*"];

    public static string Create()
    {
        // One of each kind for password rules, the rest from all of them.
        var characters = Classes.Select(c => RandomNumberGenerator.GetItems<char>(c, 1)[0])
            .Concat(RandomNumberGenerator.GetItems<char>(string.Concat(Classes), 28)).ToArray();
        RandomNumberGenerator.Shuffle(characters.AsSpan());
        return new string(characters);
    }
}

/// <summary>Finds everything that would stop the database steps, before the first change.</summary>
public sealed class DatabaseServerStep(DatabaseRequest request, IDatabaseProvider provider, IManagedResourceStore resources, DatabaseRun run) : IDeploymentStep
{
    private sealed record MachineAccount(string ComputerName, string? Account);

    public string Id => "database-server";
    public string Title => "Check the database server";

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        StepCheck Blocked(string problem) => new(PlannedAction.NoChange, [], Problem: problem);
        try
        {
            var server = run.Server = await provider.GetServerAsync(request.Admin, ct).ConfigureAwait(false);
            run.Existed = await provider.DatabaseExistsAsync(request.Admin, request.Name, ct).ConfigureAwait(false);
            var restores = request.Schema == SchemaMode.RestoreBackup;

            if (request.Mode == DatabaseMode.UseExisting && !run.Existed)
                return Blocked($"There is no database named \"{request.Name}\" on {server.Name}. Check the name, or let GenixDeploy create it.");
            if (request.Mode == DatabaseMode.CreateNew && run.Existed)
            {
                var own = await resources.ListAsync(context.Request.ProjectId, ManagedResourceType.Database, ct, server.Name).ConfigureAwait(false);
                if (!own.Contains(request.Name))
                    return Blocked($"A database named \"{request.Name}\" already exists on {server.Name} and was not created for this project. Choose another name, or \"Use an existing database\".");
            }
            if (!run.Existed && !server.CanCreateDatabases)
                return Blocked("The account you use for the database server may not create databases. Use an administrator account.");
            if (run.Existed && restores && !request.OverwriteConfirmed)
                return Blocked($"Restoring the backup would replace everything in the existing database \"{request.Name}\". To allow this, type its name on the Database step.");

            if (await FindAccountAsync(context, server, ct).ConfigureAwait(false) is { } problem)
                return Blocked(problem);

            List<string> details = [$"{server.Name}, SQL Server {server.Version}", run.Existed ? $"The database {request.Name} exists" : $"The database {request.Name} does not exist yet"];
            List<string> warnings = [];
            if (run.Existed && request.Schema != SchemaMode.None && !request.BackupFirst)
                warnings.Add($"{request.Name} will be changed without a backup.");
            return new StepCheck(PlannedAction.NoChange, details, warnings);
        }
        catch (DatabaseException ex)
        {
            var (title, detail) = DatabaseHelp.Explain(ex, request.Admin);
            return Blocked($"{title}. {detail}");
        }
    }

    /// <summary>Decides which account the backend uses, and returns why that is impossible, or null.</summary>
    private async Task<string?> FindAccountAsync(DeploymentContext context, DatabaseServerInfo server, CancellationToken ct)
    {
        if (request.RuntimeAuthentication == RuntimeAuthentication.SqlLogin)
        {
            run.Account = request.RuntimeAccount;
            if (server.WindowsOnly)
                return $"{server.Name} accepts Windows accounts only, so the backend cannot use a SQL login. Choose Windows authentication, or enable \"SQL Server and Windows Authentication mode\" on the server.";
        }
        else if (request.RuntimeAccount.Length > 0)
        {
            run.Account = request.RuntimeAccount;
        }
        else
        {
            // On the same computer the pool's own account works. To another computer, the pool appears as the web server itself.
            var web = await context.Executor.RunAsync<MachineAccount>(TargetScript.GetMachineAccount, ct: ct).ConfigureAwait(false);
            run.AccountIsPool = web.ComputerName.Equals(server.MachineName, StringComparison.OrdinalIgnoreCase);
            if (run.AccountIsPool)
                run.Account = $@"IIS AppPool\{context.Request.BackendSite.Name}";
            else if (web.Account is { Length: > 0 } account)
                run.Account = account;
            else
                return $"{web.ComputerName} is not in a Windows domain, so its websites cannot use Windows authentication on another computer. Use a SQL login.";
        }

        if (await provider.LoginExistsAsync(request.Admin, run.Account, ct).ConfigureAwait(false))
        {
            if (request.RuntimeAuthentication == RuntimeAuthentication.Windows)
                return null;
            var own = await resources.ListAsync(context.Request.ProjectId, ManagedResourceType.SqlLogin, ct, server.Name).ConfigureAwait(false);
            // Never change the password of a login that something else may be using.
            return own.Contains(run.Account) || await provider.CanSignInAsync(request.Admin, request.Runtime.Login!, ct).ConfigureAwait(false)
                ? null
                : $"The login \"{run.Account}\" already exists on {server.Name} with another password. Enter its password, or choose another login name.";
        }
        return server.CanManageLogins ? null : "The account you use for the database server may not create logins. Use an administrator account.";
    }

    public Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => Task.CompletedTask;
    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Backs up an existing database before its schema changes.</summary>
public sealed class BackupDatabaseStep(DatabaseRequest request, IDatabaseProvider provider, DatabaseRun run) : IDeploymentStep
{
    public string Id => "database-backup";
    public string Title => "Back up the database";

    public Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        if (!run.Existed)
            return Task.FromResult(new StepCheck(PlannedAction.NoChange, ["The database is new"]));
        var folder = run.Server!.BackupFolder;
        run.BackupPath = $"{folder.TrimEnd('\\', '/')}{(folder.Contains('/') ? '/' : '\\')}{string.Concat(request.Name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'))}-{context.Version}.bak";
        return Task.FromResult(new StepCheck(PlannedAction.Create, [$"{run.BackupPath} on {run.Server.MachineName}"]));
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        await provider.BackupAsync(request.Admin, request.Name, run.BackupPath!, ct).ConfigureAwait(false);
        reporter.Log($"Saved the backup {run.BackupPath} on {run.Server!.MachineName}");
    }

    // The backup stays: it is what the user needs when something went wrong.
    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Creates the database and applies the schema.</summary>
public sealed class DatabaseSchemaStep(
    DatabaseRequest request, IDatabaseProvider provider, IMigrationBundleRunner bundles, IManagedResourceStore resources, DatabaseRun run) : IDeploymentStep
{
    private bool _schemaChanged;
    private string _script = "";

    public string Id => "database-schema";
    public string Title => run.Existed ? "Update the database" : "Create the database";

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        List<string> details = run.Existed ? [] : [$"New database {request.Name}"];
        List<string> warnings = [];
        var name = Path.GetFileName(request.SchemaSource);
        switch (request.Schema)
        {
            case SchemaMode.SqlScript:
                if (!File.Exists(request.SchemaSource))
                    return Missing("SQL script");
                _script = await File.ReadAllTextAsync(request.SchemaSource, ct).ConfigureAwait(false);
                try
                {
                    details.Add($"Run {name} ({SqlScript.Split(_script).Count} batches)");
                }
                catch (FormatException ex)
                {
                    return new StepCheck(PlannedAction.NoChange, details, Problem: ex.Message);
                }
                warnings.AddRange(SqlScript.FindRisks(_script, request.Name));
                break;
            case SchemaMode.MigrationBundle:
                if (!File.Exists(request.SchemaSource))
                    return Missing("migration bundle");
                details.Add($"Apply the pending migrations in {name}");
                if (request.Admin.Login is not null)
                    warnings.Add("While the migration bundle runs, administrators of this computer can see the database password in the list of running programs. Signing in with your Windows account avoids this.");
                break;
            case SchemaMode.RestoreBackup:
                details.Add(run.Existed ? $"Replace everything in {request.Name} with {request.SchemaSource}" : $"Restore {request.SchemaSource}");
                break;
        }
        if (details.Count == 0)
            return new StepCheck(PlannedAction.NoChange, ["The database stays as it is"]);
        if (run.Existed)
        {
            warnings.Add($"If a later step fails, the websites go back to the earlier release, but the database keeps its changes."
                + (request.BackupFirst ? " The backup can bring the old data back." : ""));
        }
        return new StepCheck(run.Existed ? PlannedAction.Update : PlannedAction.Create, details, warnings);

        StepCheck Missing(string what) => new(PlannedAction.NoChange, details, Problem: $"The {what} {request.SchemaSource} does not exist.");
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        if (!run.Existed)
        {
            await reporter.SaveUndoStateAsync($"created:{request.Name}").ConfigureAwait(false);
            await resources.AddAsync(context.Request.ProjectId, context.DeploymentId, ManagedResourceType.Database, request.Name, run.Server!.Name).ConfigureAwait(false);
            if (request.Schema != SchemaMode.RestoreBackup)
            {
                await provider.CreateDatabaseAsync(request.Admin, request.Name, ct).ConfigureAwait(false);
                run.Created = true;
                reporter.Log($"Created the database {request.Name}");
            }
        }

        switch (request.Schema)
        {
            case SchemaMode.SqlScript:
                _schemaChanged = true;
                await provider.RunScriptAsync(request.Admin, request.Name, _script, reporter.Log, ct).ConfigureAwait(false);
                reporter.Log($"Ran {Path.GetFileName(request.SchemaSource)}");
                break;
            case SchemaMode.MigrationBundle:
                _schemaChanged = true;
                await bundles.RunAsync(request.SchemaSource, provider.BuildConnectionString(request.Admin, request.Name), request.EnvironmentName, reporter.Log, ct).ConfigureAwait(false);
                break;
            case SchemaMode.RestoreBackup:
                _schemaChanged = true;
                await provider.RestoreAsync(request.Admin, request.Name, request.SchemaSource, overwrite: run.Existed && request.OverwriteConfirmed, ct).ConfigureAwait(false);
                run.Created = !run.Existed;
                reporter.Log($"Restored {request.Name}");
                break;
        }
    }

    public async Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        if (run.Existed)
        {
            if (_schemaChanged)
            {
                reporter.KeepsChange($"The database {request.Name} may already have been changed, and that is not undone."
                    + (run.BackupPath is null ? "" : $" A backup from before is at {run.BackupPath} on {run.Server!.MachineName}."));
            }
            return;
        }
        // A restore that was cut off leaves a database that did not exist when this run looked.
        if (run.Created || request.Schema == SchemaMode.RestoreBackup)
        {
            await provider.DropDatabaseAsync(request.Admin, request.Name, ct).ConfigureAwait(false);
            run.Created = false;
            reporter.Log($"Removed the new database {request.Name}");
        }
        await resources.RemoveAsync(context.Request.ProjectId, ManagedResourceType.Database, request.Name, run.Server!.Name).ConfigureAwait(false);
    }
}

/// <summary>Creates the backend's application pool early, because SQL Server only accepts its account once it exists.</summary>
public sealed class ApplicationPoolStep(IManagedResourceStore resources, DatabaseRun run) : IDeploymentStep
{
    private sealed record Done;
    private bool _existed;

    public string Id => "application-pool";
    public string Title => "Create the backend's account";

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        var name = context.Request.BackendSite.Name;
        if (!run.AccountIsPool)
            return new StepCheck(PlannedAction.NoChange, ["Not needed for this database server"]);
        var state = await context.Executor.RunAsync<IisState>(TargetScript.GetIisState, new Dictionary<string, object?> { ["Names"] = new[] { name } }, ct: ct).ConfigureAwait(false);
        _existed = state.Pools[0].Exists;
        return _existed ? new StepCheck(PlannedAction.NoChange, [$"The application pool {name} exists"])
            : new StepCheck(PlannedAction.Create, [$"New application pool {name}, whose account signs in to the database"]);
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        var name = context.Request.BackendSite.Name;
        await resources.AddAsync(context.Request.ProjectId, context.DeploymentId, ManagedResourceType.ApplicationPool, name).ConfigureAwait(false);
        await SetAsync(context, new IisPool(name, true, context.Request.BackendInfo.Is32Bit, context.Request.Variables), ct).ConfigureAwait(false);
    }

    public async Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        var name = context.Request.BackendSite.Name;
        await SetAsync(context, new IisPool(name, false, false, []), ct).ConfigureAwait(false);
        await resources.RemoveAsync(context.Request.ProjectId, ManagedResourceType.ApplicationPool, name).ConfigureAwait(false);
    }

    private static Task SetAsync(DeploymentContext context, IisPool pool, CancellationToken ct) => context.Executor.RunAsync<Done>(TargetScript.SetIisState,
        new Dictionary<string, object?> { ["State"] = System.Text.Json.JsonSerializer.Serialize(new IisState([pool], [])) }, ct: ct);
}

/// <summary>Lets the backend, and nothing more than it needs, into the database.</summary>
public sealed class DatabaseAccessStep(DatabaseRequest request, IDatabaseProvider provider, IManagedResourceStore resources, DatabaseRun run) : IDeploymentStep
{
    private bool _loginExisted;
    private bool _loginCreated;
    private string? _oldPassword;
    private AccessChange? _access;

    public string Id => "database-access";
    public string Title => "Give the backend access to the database";

    private bool UsesPassword => request.RuntimeAuthentication == RuntimeAuthentication.SqlLogin;

    public async Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct)
    {
        _loginExisted = await provider.LoginExistsAsync(request.Admin, run.Account, ct).ConfigureAwait(false);
        var rights = request.AllowSchemaChanges ? "read and write data, run procedures and change tables" : "read and write data and run procedures";
        return new StepCheck(_loginExisted ? PlannedAction.Update : PlannedAction.Create,
            [_loginExisted ? $"Use the login {run.Account}" : $"New login {run.Account}", $"It may {rights} in {request.Name}, nothing else"]);
    }

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        var projectId = context.Request.ProjectId;
        if (!_loginExisted)
        {
            await reporter.SaveUndoStateAsync($"login:{run.Account}").ConfigureAwait(false);
            await resources.AddAsync(projectId, context.DeploymentId, ManagedResourceType.SqlLogin, run.Account, run.Server!.Name).ConfigureAwait(false);
            await CreateLoginAsync(ct).ConfigureAwait(false);
            _loginCreated = true;
            reporter.Log($"Created the login {run.Account}");
        }
        else if (UsesPassword && !await provider.CanSignInAsync(request.Admin, request.Runtime.Login!, ct).ConfigureAwait(false))
        {
            // The server check made sure that this login belongs to the project.
            _oldPassword = await provider.ChangePasswordAsync(request.Admin, run.Account, request.RuntimePassword, ct).ConfigureAwait(false);
            reporter.Log($"Changed the password of {run.Account}");
        }

        _access = await provider.GrantAsync(request.Admin, request.Name, run.Account, request.AllowSchemaChanges, ct).ConfigureAwait(false);
        var missing = await provider.FindMissingRightsAsync(request.Admin, request.Name, run.Account, ct).ConfigureAwait(false);
        if (missing.Count > 0)
            throw new DeploymentException($"{run.Account} still cannot {string.Join(", ", missing)} in {request.Name}. Something on the database server denies it.");
        reporter.Log($"{run.Account} can use {request.Name}");
    }

    private async Task CreateLoginAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await provider.CreateLoginAsync(request.Admin, run.Account, UsesPassword ? request.RuntimePassword : null, ct).ConfigureAwait(false);
                return;
            }
            // Windows needs a moment to know the account of a new application pool.
            catch (DatabaseException) when (run.AccountIsPool && attempt < 10)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    public async Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        // In a new database this disappears together with the database.
        if (_access is not null && !run.Created)
            await provider.RevokeAsync(request.Admin, request.Name, _access, ct).ConfigureAwait(false);
        if (_oldPassword is not null)
            await provider.RestorePasswordAsync(request.Admin, run.Account, _oldPassword, ct).ConfigureAwait(false);
        if (_loginCreated)
        {
            await provider.DropLoginAsync(request.Admin, run.Account, ct).ConfigureAwait(false);
            reporter.Log($"Removed the login {run.Account}");
        }
        if (!_loginExisted)
            await resources.RemoveAsync(context.Request.ProjectId, ManagedResourceType.SqlLogin, run.Account, run.Server!.Name).ConfigureAwait(false);
    }
}

/// <summary>Connects from the web server exactly as the backend will.</summary>
public sealed class DatabaseConnectionStep(DatabaseRequest request, IDatabaseProvider provider) : IDeploymentStep
{
    private sealed record Attempt(bool Connected, string? Error);

    public string Id => "database-connection";
    public string Title => "Test the backend's database connection";

    public Task<StepCheck> CheckAsync(DeploymentContext context, CancellationToken ct) => Task.FromResult(
        request.RuntimeAuthentication == RuntimeAuthentication.SqlLogin
            ? new StepCheck(PlannedAction.Check, [$"{context.Request.ServerName} signs in to {request.RuntimeServer} as {request.RuntimeAccount}"])
            : new StepCheck(PlannedAction.NoChange, ["With Windows authentication only the running backend itself can test this. Its rights are checked on the database server."]));

    public async Task ExecuteAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct)
    {
        var result = await context.Executor.RunAsync<Attempt>(TargetScript.TestDatabaseConnection,
            new Dictionary<string, object?> { ["ConnectionString"] = provider.BuildConnectionString(request.Runtime, request.Name) }, ct: ct).ConfigureAwait(false);
        if (!result.Connected)
            throw new DeploymentException($"{context.Request.ServerName} cannot connect to the database at \"{request.RuntimeServer}\". Check the server name as seen from there, and its firewall. {result.Error}");
        reporter.Log($"{context.Request.ServerName} can connect to {request.Name}");
    }

    public Task RollbackAsync(DeploymentContext context, IStepReporter reporter, CancellationToken ct) => Task.CompletedTask;
}
