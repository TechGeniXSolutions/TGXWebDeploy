using DeployAgent.Core;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DeployAgent.Infrastructure.Storage;

public sealed class ProjectRepository(IDbContextFactory<DeployAgentDbContext> contexts) : IProjectRepository
{
    private const int SqliteConstraintUnique = 2067;

    public async Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var rows = await db.Projects.AsNoTracking()
            .OrderBy(p => p.Name)
            .Select(p => new
            {
                p.Id, p.Name, p.TargetId, p.Target!.Kind, TargetName = p.Target.Name, p.PublicHost,
                p.BackendProtocol, p.BackendPort, p.FrontendProtocol, p.FrontendPort,
                Last = p.Deployments.OrderByDescending(d => d.StartedUtc).ThenByDescending(d => d.Id)
                    .Select(d => new { d.Status, d.StartedUtc }).FirstOrDefault()
            })
            .ToListAsync(ct);

        return rows.Select(p => new ProjectSummary(p.Id, p.Name, p.Kind, p.Kind == TargetKind.Remote ? p.TargetId : null, p.TargetName,
            SiteUrl.Build(p.BackendProtocol, p.PublicHost, p.BackendPort),
            SiteUrl.Build(p.FrontendProtocol, p.PublicHost, p.FrontendPort),
            p.Last?.Status, p.Last?.StartedUtc)).ToList();
    }

    public async Task<IReadOnlyCollection<string>> ListSecretReferencesAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var references = await db.Targets.Select(t => t.CredentialReference)
            .Concat(db.Projects.Select(p => p.Database.AdminCredentialReference))
            .Concat(db.Projects.Select(p => p.Database.RuntimeCredentialReference))
            .Concat(db.ProjectSettings.Select(s => s.SecretReference))
            .Where(r => r != null).ToListAsync(ct);
        return references.OfType<string>().ToHashSet();
    }

    public async Task<ProjectInput?> GetInputAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var project = await db.Projects.AsNoTracking().Include(p => p.Target).Include(p => p.Settings.OrderBy(s => s.Id)).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (project is null)
            return null;

        return new ProjectInput
        {
            Id = project.Id,
            Name = project.Name,
            TargetKind = project.Target!.Kind,
            ServerId = project.Target.Kind == TargetKind.Remote ? project.TargetId : null,
            BackendProtocol = project.BackendProtocol,
            BackendPort = project.BackendPort,
            FrontendProtocol = project.FrontendProtocol,
            FrontendPort = project.FrontendPort,
            PublicHost = project.PublicHost,
            BackendSiteName = project.BackendSiteName,
            FrontendSiteName = project.FrontendSiteName,
            HostName = project.HostName,
            CertificateThumbprint = project.CertificateThumbprint,
            OpenFirewall = project.OpenFirewall,
            EnvironmentName = project.EnvironmentName,
            Settings = [.. project.Settings.Select(s => new SettingInput(s.Key, s.Value, s.SecretReference))],
            PersistentFolders = [.. project.PersistentFolders],
            Connection = new ConnectionInput
            {
                Strategy = project.ApiUrlStrategy,
                ApiPath = project.ApiPath,
                ConfigFile = project.ConfigFile,
                ConfigKey = project.ConfigKey,
                ProxyPath = project.ProxyPath,
                AllowServerProxy = project.AllowServerProxy,
                CorsKey = project.CorsOriginKey,
                Origins = [.. project.ReplacedOrigins],
                HealthPath = project.HealthPath ?? ""
            },
            Database = new DatabaseInput
            {
                Name = project.Database.DatabaseName ?? "",
                Mode = project.Database.Mode,
                AdminServer = project.Database.AdminServer ?? "",
                AdminCredentialReference = project.Database.AdminCredentialReference,
                TrustServerCertificate = project.Database.TrustServerCertificate,
                Schema = project.Database.Schema,
                SchemaSource = project.Database.SchemaSource,
                BackupFirst = project.Database.BackupFirst,
                RuntimeServer = project.Database.RuntimeServer ?? "",
                RuntimeAuthentication = project.Database.RuntimeAuthentication,
                RuntimeLogin = project.Database.RuntimeLogin ?? "",
                RuntimeCredentialReference = project.Database.RuntimeCredentialReference,
                AllowSchemaChanges = project.Database.AllowSchemaChanges,
                ConnectionStringKey = project.Database.ConnectionStringKey
            },
            InstallRoot = project.InstallRoot,
            BackendSource = project.BackendSource,
            FrontendSource = project.FrontendSource,
            IsDeployed = await IsDeployedAsync(db, id, ct)
        };
    }

    public async Task<int> SaveAsync(ProjectInput input, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var now = DateTime.UtcNow;
        Project project;
        if (input.Id is { } id)
        {
            project = await db.Projects.Include(p => p.Settings).SingleOrDefaultAsync(p => p.Id == id, ct)
                ?? throw new InvalidOperationException("This project no longer exists.");
        }
        else
        {
            project = new Project { CreatedUtc = now };
            db.Projects.Add(project);
        }

        var name = input.Name.Trim();
        // A failed or cancelled deployment was undone. After any other, the names and folder exist on the target, so a rename must not lose track of them.
        var deployed = input.Id is not null && await IsDeployedAsync(db, project.Id, ct);
        if (!deployed)
        {
            project.BackendSiteName = input.BackendSiteName.Trim() is { Length: > 0 } backendName ? backendName : ProjectInput.DefaultBackendSite(name);
            project.FrontendSiteName = input.FrontendSiteName.Trim() is { Length: > 0 } frontendName ? frontendName : ProjectInput.DefaultFrontendSite(name);
            project.InstallRoot = input.InstallRoot.Trim() is { Length: > 0 } root ? root : ProjectInput.DefaultInstallRoot(name);
        }

        project.Name = name;
        project.BackendProtocol = input.BackendProtocol;
        project.BackendPort = input.BackendPort ?? throw new ArgumentException("The backend port is missing.", nameof(input));
        project.FrontendProtocol = input.FrontendProtocol;
        project.FrontendPort = input.FrontendPort ?? throw new ArgumentException("The frontend port is missing.", nameof(input));
        project.PublicHost = input.PublicHost.Trim();
        project.HostName = input.HostName.Trim();
        project.CertificateThumbprint = input.CertificateThumbprint;
        project.OpenFirewall = input.OpenFirewall;
        project.EnvironmentName = input.EnvironmentName.Trim();
        project.PersistentFolders = [.. input.PersistentFolders];
        // Settings have a unique name per project, so change existing rows instead of deleting and adding them.
        project.Settings.RemoveAll(s => !input.Settings.Any(i => i.Key.Equals(s.Key, StringComparison.OrdinalIgnoreCase)));
        foreach (var setting in input.Settings)
        {
            var row = project.Settings.FirstOrDefault(s => s.Key.Equals(setting.Key, StringComparison.OrdinalIgnoreCase));
            if (row is null)
                project.Settings.Add(row = new ProjectSetting());
            (row.Key, row.IsSecret, row.Value, row.SecretReference) = (setting.Key, setting.IsSecret, setting.IsSecret ? null : setting.Value, setting.SecretReference);
        }
        var (from, to) = (input.Database, project.Database);
        to.Mode = from.Mode;
        to.AdminServer = from.AdminServer.Trim();
        to.AdminCredentialReference = from.AdminCredentialReference;
        to.TrustServerCertificate = from.TrustServerCertificate;
        to.Schema = from.Schema;
        to.SchemaSource = from.SchemaSource.Trim();
        to.BackupFirst = from.BackupFirst;
        to.RuntimeServer = from.RuntimeServer.Trim();
        to.RuntimeAuthentication = from.RuntimeAuthentication;
        to.RuntimeLogin = from.RuntimeLogin.Trim();
        to.RuntimeCredentialReference = from.RuntimeCredentialReference;
        to.AllowSchemaChanges = from.AllowSchemaChanges;
        to.ConnectionStringKey = from.ConnectionStringKey.Trim();
        to.DatabaseName = from.Name.Trim();
        project.ApiUrlStrategy = input.Connection.Strategy;
        project.ApiPath = input.Connection.ApiPath;
        project.ConfigFile = input.Connection.ConfigFile;
        project.ConfigKey = input.Connection.ConfigKey;
        project.ProxyPath = input.Connection.ProxyPath;
        project.AllowServerProxy = input.Connection.AllowServerProxy;
        project.CorsOriginKey = input.Connection.CorsKey;
        project.ReplacedOrigins = [.. input.Connection.Origins];
        project.HealthPath = input.Connection.HealthPath;
        project.BackendSource = input.BackendSource.Trim();
        project.FrontendSource = input.FrontendSource.Trim();
        project.UpdatedUtc = now;
        project.Target = await FindTargetAsync(db, input, ct);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteExtendedErrorCode: SqliteConstraintUnique } inner
                                           && inner.Message.Contains("Projects.Name"))
        {
            throw new DuplicateProjectNameException(name, ex);
        }

        await transaction.CommitAsync(ct);
        return project.Id;
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await db.Projects.Where(p => p.Id == id).ExecuteDeleteAsync(ct);
    }

    private static Task<bool> IsDeployedAsync(DeployAgentDbContext db, int projectId, CancellationToken ct) =>
        db.Deployments.AnyAsync(d => d.ProjectId == projectId && d.Status != DeploymentStatus.Failed && d.Status != DeploymentStatus.Cancelled, ct);

    private static async Task<Target> FindTargetAsync(DeployAgentDbContext db, ProjectInput input, CancellationToken ct)
    {
        if (input.TargetKind == TargetKind.Remote)
        {
            var id = input.ServerId ?? throw new ArgumentException("The server is missing.", nameof(input));
            return await db.Targets.SingleOrDefaultAsync(t => t.Id == id && t.Kind == TargetKind.Remote, ct)
                ?? throw new InvalidOperationException("This server no longer exists.");
        }
        return await db.Targets.SingleOrDefaultAsync(t => t.Kind == TargetKind.Local, ct)
            ?? new Target { Kind = TargetKind.Local, Name = "This computer", Host = "localhost" };
    }
}

public sealed class DeploymentRepository(IDbContextFactory<DeployAgentDbContext> contexts) : IDeploymentRepository
{
    public async Task<IReadOnlyList<DeploymentSummary>> ListAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Deployments.AsNoTracking()
            .Where(d => d.ProjectId == projectId)
            .OrderByDescending(d => d.StartedUtc).ThenByDescending(d => d.Id)
            .Select(d => new DeploymentSummary(d.Id, d.Version, d.StartedUtc, d.EndedUtc, d.Status, d.WindowsUser))
            .ToListAsync(ct);
    }
}

public sealed class AppSettingsStore(IDbContextFactory<DeployAgentDbContext> contexts) : IAppSettingsStore
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return (await db.AppSettings.FindAsync([key], ct))?.Value;
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (await db.AppSettings.FindAsync([key], ct) is { } setting)
            setting.Value = value;
        else
            db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        await db.SaveChangesAsync(ct);
    }
}
