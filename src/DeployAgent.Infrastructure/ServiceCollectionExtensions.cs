using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Databases;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Execution;
using DeployAgent.Infrastructure.Monitoring;
using DeployAgent.Infrastructure.Publishing;
using DeployAgent.Infrastructure.Secrets;
using DeployAgent.Infrastructure.SqlServer;
using DeployAgent.Infrastructure.Storage;
using DeployAgent.Infrastructure.Verification;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAgent.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDeployAgentStorage(this IServiceCollection services, AppDataFolder folder)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = folder.DatabasePath }.ToString();
        services.AddSingleton(folder);
        services.AddDbContextFactory<DeployAgentDbContext>(options => options.UseSqlite(connectionString));
        services.AddSingleton<DatabaseInitializer>();
        services.AddSingleton<IProjectRepository, ProjectRepository>();
        services.AddSingleton<IServerRepository, ServerRepository>();
        services.AddSingleton<IManagedResourceStore, ManagedResourceStore>();
        services.AddSingleton<IDeploymentRecorder, DeploymentRecorder>();
        services.AddSingleton<IDeploymentRepository, DeploymentRepository>();
        services.AddSingleton<IAppSettingsStore, AppSettingsStore>();
        return services;
    }

    /// <summary>Adds everything that talks to targets. The caller supplies the ISecretMasker, which logging needs earlier.</summary>
    public static IServiceCollection AddDeployAgentTargets(this IServiceCollection services)
    {
        services.AddSingleton<ISecretStore, DpapiSecretStore>();
        services.AddSingleton<CredentialVault>();
        services.AddSingleton<ConnectionResolver>();
        services.AddSingleton<ITargetExecutorFactory, TargetExecutorFactory>();
        services.AddSingleton<IServerService, ServerService>();
        services.AddSingleton<IPublishInspector, PublishInspector>();
        services.AddSingleton<IPackageBuilder, PackageBuilder>();
        services.AddSingleton<IFrontendConnector, FrontendConnector>();
        services.AddSingleton<IWebProbe, WebProbe>();
        services.AddSingleton<IDeploymentVerifier, DeploymentVerifier>();
        services.AddSingleton<IDatabaseProvider, SqlServerProvider>();
        services.AddSingleton<IMigrationBundleRunner, MigrationBundleRunner>();
        services.AddSingleton<IDeploymentPlanner, DeploymentPlanner>();
        services.AddSingleton<IDeploymentEngine, DeploymentEngine>();
        return services;
    }

    public static IServiceCollection AddDeployAgentMonitoring(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IStatusCheck, AdministratorCheck>();
        services.AddSingleton<IStatusCheck, AppDatabaseCheck>();
        services.AddSingleton<IStatusCheck, DiskSpaceCheck>();
        services.AddSingleton<IStatusCheck, IisCheck>();
        services.AddSingleton<IStatusCheck, SqlServerCheck>();
        services.AddSingleton<IServerProbe, WinRmServerProbe>();
        services.AddSingleton<StatusMonitor>();
        return services;
    }
}
