using System.Security.AccessControl;
using System.Security.Principal;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using DeployAgent.Infrastructure;
using DeployAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAgent.Tests;

/// <summary>A real SQLite database in its own temporary folder.</summary>
public sealed class TestStore : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeployAgentTests", Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;

    public TestStore()
    {
        Folder = AppDataFolder.Prepare(_root);
        _services = new ServiceCollection().AddLogging().AddDeployAgentStorage(Folder).BuildServiceProvider();
    }

    public AppDataFolder Folder { get; }
    public DatabaseInitializer Initializer => _services.GetRequiredService<DatabaseInitializer>();
    public IServerRepository Servers => _services.GetRequiredService<IServerRepository>();
    public IProjectRepository Projects => _services.GetRequiredService<IProjectRepository>();
    public IManagedResourceStore Resources => _services.GetRequiredService<IManagedResourceStore>();
    public IDeploymentRecorder Recorder => _services.GetRequiredService<IDeploymentRecorder>();
    public IDeploymentRepository Deployments => _services.GetRequiredService<IDeploymentRepository>();
    public IAppSettingsStore Settings => _services.GetRequiredService<IAppSettingsStore>();
    public DeployAgentDbContext Open() => _services.GetRequiredService<IDbContextFactory<DeployAgentDbContext>>().CreateDbContext();

    public static async Task<TestStore> CreateAsync()
    {
        var store = new TestStore();
        await store.Initializer.InitializeAsync();
        return store;
    }

    public void Dispose()
    {
        _services.Dispose();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Folder.DatabasePath }.ToString()))
            SqliteConnection.ClearPool(connection);
        Directory.Delete(_root, recursive: true);
    }
}

public class ProjectRepositoryTests
{
    private static readonly ProjectInput Shop = new() { Name = "Shop", PublicHost = "server01", BackendPort = 5001, FrontendPort = 8081 };
    private static async Task<ProjectInput> RemoteAsync(TestStore store) =>
        Shop with { TargetKind = TargetKind.Remote, ServerId = await store.Servers.SaveAsync(new ServerInput { Name = "web01", Host = "web01" }) };

    [Fact]
    public async Task Saves_and_reads_back_a_project()
    {
        using var store = await TestStore.CreateAsync();
        var input = (await RemoteAsync(store)) with { BackendProtocol = WebProtocol.Https };

        var id = await store.Projects.SaveAsync(input);

        Assert.Equal(input with { Id = id, InstallRoot = @"C:\inetpub\DeployAgent\Shop", BackendSiteName = "Shop-api", FrontendSiteName = "Shop-web" }, await store.Projects.GetInputAsync(id));
        await using var db = store.Open();
        var project = await db.Projects.SingleAsync();
        Assert.Equal("Shop-api", project.BackendSiteName);
        Assert.Equal(@"C:\inetpub\DeployAgent\Shop", project.InstallRoot);
        Assert.Equal(DateTimeKind.Utc, project.CreatedUtc.Kind);
        Assert.Equal("ConnectionStrings:DefaultConnection", project.Database.ConnectionStringKey);
    }

    [Fact]
    public async Task Hosting_settings_are_saved_changed_and_removed()
    {
        using var store = await TestStore.CreateAsync();
        var input = Shop with
        {
            BackendSiteName = "api", FrontendSiteName = "web", HostName = "shop.test", CertificateThumbprint = "AA", OpenFirewall = false,
            EnvironmentName = "Staging", Settings = [new("A", "1"), new("B", null, "ref")], PersistentFolders = ["uploads"], InstallRoot = @"D:\Shop",
            Database = new DatabaseInput
            {
                Mode = DatabaseMode.UseExisting, AdminServer = "db01", AdminCredentialReference = "admin", TrustServerCertificate = true, Name = "Shop",
                Schema = SchemaMode.SqlScript, SchemaSource = @"C:\s.sql", BackupFirst = false, RuntimeServer = "db02",
                RuntimeAuthentication = RuntimeAuthentication.SqlLogin, RuntimeLogin = "app", RuntimeCredentialReference = "run", AllowSchemaChanges = true, ConnectionStringKey = "X:Y"
            }
        };
        var id = await store.Projects.SaveAsync(input);
        Assert.Equal(input with { Id = id }, await store.Projects.GetInputAsync(id));
        Assert.Equal(["admin", "ref", "run"], (await store.Projects.ListSecretReferencesAsync()).Order());

        input = input with { Id = id, Settings = [new("a", "2"), new("C", "3")], PersistentFolders = [], Database = new() };
        await store.Projects.SaveAsync(input);
        Assert.Equal(input, await store.Projects.GetInputAsync(id));
        Assert.Empty(await store.Projects.ListSecretReferencesAsync());
    }

    [Fact]
    public async Task Created_resources_belong_to_one_project()
    {
        using var store = await TestStore.CreateAsync();
        var shop = await store.Projects.SaveAsync(Shop);
        var blog = await store.Projects.SaveAsync(Shop with { Name = "Blog" });
        var deployment = await AddDeploymentAsync(store, shop, DateTime.UtcNow, DeploymentStatus.Succeeded);
        await store.Resources.AddAsync(shop, deployment, ManagedResourceType.Site, "Shop-api");
        await store.Resources.AddAsync(shop, deployment, ManagedResourceType.Site, "Shop-api");
        Assert.Equal(["Shop-api"], await store.Resources.ListAsync(shop, ManagedResourceType.Site));
        Assert.Empty(await store.Resources.ListAsync(shop, ManagedResourceType.ApplicationPool));
        Assert.Empty(await store.Resources.ListAsync(blog, ManagedResourceType.Site));
        await store.Resources.RemoveAsync(shop, ManagedResourceType.Site, "Shop-api");
        Assert.Empty(await store.Resources.ListAsync(shop, ManagedResourceType.Site));
    }

    [Fact]
    public async Task Rejects_a_duplicate_name_ignoring_case()
    {
        using var store = await TestStore.CreateAsync();
        await store.Projects.SaveAsync(Shop);
        await Assert.ThrowsAsync<DuplicateProjectNameException>(() => store.Projects.SaveAsync(Shop with { Name = "SHOP" }));
        Assert.Single(await store.Projects.ListAsync());
    }

    [Fact]
    public async Task Projects_share_a_server_which_outlives_them()
    {
        using var store = await TestStore.CreateAsync();
        var remote = await RemoteAsync(store);
        var first = await store.Projects.SaveAsync(remote);
        var second = await store.Projects.SaveAsync(remote with { Name = "Blog" });
        Assert.Equal(2, Assert.Single(await store.Servers.ListAsync()).ProjectCount);

        await store.Projects.SaveAsync(Shop with { Id = first });
        await store.Projects.DeleteAsync(second);
        Assert.Equal(0, Assert.Single(await store.Servers.ListAsync()).ProjectCount);
        Assert.Equal("This computer", Assert.Single(await store.Projects.ListAsync()).TargetName);
    }

    [Fact]
    public async Task Rename_updates_site_names_only_before_the_first_deployment()
    {
        using var store = await TestStore.CreateAsync();
        var id = await store.Projects.SaveAsync(Shop);
        await store.Projects.SaveAsync(Shop with { Id = id, Name = "Store" });
        await AddDeploymentAsync(store, id, DateTime.UtcNow, DeploymentStatus.Succeeded);
        await store.Projects.SaveAsync(Shop with { Id = id, Name = "Market" });

        await using var db = store.Open();
        var project = await db.Projects.SingleAsync();
        Assert.Equal("Market", project.Name);
        Assert.Equal("Store-api", project.BackendSiteName);
        Assert.Equal(@"C:\inetpub\DeployAgent\Store", project.InstallRoot);
    }

    [Fact]
    public async Task Lists_the_latest_deployment_status_and_history_newest_first()
    {
        using var store = await TestStore.CreateAsync();
        var id = await store.Projects.SaveAsync(Shop);
        var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await AddDeploymentAsync(store, id, time.AddHours(1), DeploymentStatus.Failed);
        await AddDeploymentAsync(store, id, time, DeploymentStatus.Succeeded);

        var summary = Assert.Single(await store.Projects.ListAsync());
        Assert.Equal(DeploymentStatus.Failed, summary.LastStatus);
        Assert.Equal(time.AddHours(1), summary.LastDeployedUtc);
        Assert.Equal("http://server01:5001", summary.BackendUrl);
        Assert.Equal([DeploymentStatus.Failed, DeploymentStatus.Succeeded], (await store.Deployments.ListAsync(id)).Select(d => d.Status));
    }

    [Fact]
    public async Task Deleting_a_project_keeps_the_record_of_what_was_created_on_the_target()
    {
        using var store = await TestStore.CreateAsync();
        var id = await store.Projects.SaveAsync(await RemoteAsync(store));
        var deploymentId = await AddDeploymentAsync(store, id, DateTime.UtcNow, DeploymentStatus.Succeeded);
        await using (var db = store.Open())
        {
            var targetId = (await store.Servers.ListAsync()).Single().Id;
            db.ManagedResources.Add(new ManagedResource
            {
                TargetId = targetId, ProjectId = id, CreatedByDeploymentId = deploymentId,
                Type = ManagedResourceType.Site, Name = "Shop-api", CreatedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await store.Projects.DeleteAsync(id);

        await using var after = store.Open();
        var resource = await after.ManagedResources.Include(r => r.Target).SingleAsync();
        Assert.Null(resource.ProjectId);
        Assert.Equal("web01", resource.Target!.Host);
        Assert.Empty(after.Deployments);
    }

    [Fact]
    public async Task The_database_refuses_a_secret_setting_stored_as_a_plain_value()
    {
        using var store = await TestStore.CreateAsync();
        var id = await store.Projects.SaveAsync(Shop);
        await using var db = store.Open();
        db.ProjectSettings.Add(new ProjectSetting { ProjectId = id, Key = "Api:Key", IsSecret = true, Value = "plain" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Settings_can_be_added_and_changed()
    {
        using var store = await TestStore.CreateAsync();
        Assert.Null(await store.Settings.GetAsync("Theme"));
        await store.Settings.SetAsync("Theme", "Dark");
        await store.Settings.SetAsync("Theme", "Light");
        Assert.Equal("Light", await store.Settings.GetAsync("Theme"));
    }

    private static async Task<int> AddDeploymentAsync(TestStore store, int projectId, DateTime started, DeploymentStatus status)
    {
        await using var db = store.Open();
        var deployment = new Deployment { ProjectId = projectId, StartedUtc = started, Status = status, Version = "1", WindowsUser = "test" };
        db.Deployments.Add(deployment);
        await db.SaveChangesAsync();
        return deployment.Id;
    }
}

public class DatabaseInitializerTests
{
    [Fact]
    public void The_model_matches_the_migrations()
    {
        using var store = new TestStore();
        using var db = store.Open();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task A_new_or_current_database_is_not_backed_up()
    {
        using var store = await TestStore.CreateAsync();
        await store.Initializer.InitializeAsync();
        Assert.Empty(Directory.GetFiles(store.Folder.BackupsPath));
    }

    [Fact]
    public async Task An_existing_database_is_backed_up_before_migrating_and_old_backups_are_pruned()
    {
        using var store = new TestStore();
        for (var i = 0; i < DatabaseInitializer.BackupsToKeep; i++)
            await File.WriteAllTextAsync(Path.Combine(store.Folder.BackupsPath, $"deployagent-20200101-00000{i}-000.db"), "old");
        await using (var db = store.Open())
        {
            // A database from before the first migration, with content that must survive in the backup.
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE Legacy (Value TEXT); INSERT INTO Legacy VALUES ('kept');");
        }

        await store.Initializer.InitializeAsync();

        var backups = Directory.GetFiles(store.Folder.BackupsPath).Order().ToList();
        Assert.Equal(DatabaseInitializer.BackupsToKeep, backups.Count);
        await using var connection = new SqliteConnection($"Data Source={backups[^1]};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM Legacy";
        Assert.Equal("kept", await command.ExecuteScalarAsync());
        Assert.Empty(await store.Projects.ListAsync());
    }
}

public class AppDataFolderTests
{
    [Fact]
    public void A_new_folder_is_limited_to_administrators_system_and_the_current_user()
    {
        using var store = new TestStore();
        var security = new DirectoryInfo(store.Folder.Root).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);

        using var identity = WindowsIdentity.GetCurrent();
        HashSet<string> expected =
        [
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            identity.User!.Value
        ];
        var actual = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value).ToHashSet();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void An_existing_custom_folder_keeps_its_permissions()
    {
        var root = Directory.CreateTempSubdirectory("DeployAgentTests").FullName;
        try
        {
            var before = new DirectoryInfo(root).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            AppDataFolder.Prepare(root);
            Assert.Equal(before, new DirectoryInfo(root).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
