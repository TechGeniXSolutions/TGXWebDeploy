using System.Text.Json;
using DeployAgent.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DeployAgent.Infrastructure.Storage;

public class DeployAgentDbContext(DbContextOptions<DeployAgentDbContext> options) : DbContext(options)
{
    public DbSet<Target> Targets => Set<Target>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectSetting> ProjectSettings => Set<ProjectSetting>();
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<DeploymentStep> DeploymentSteps => Set<DeploymentStep>();
    public DbSet<DeploymentLog> DeploymentLogs => Set<DeploymentLog>();
    public DbSet<ManagedResource> ManagedResources => Set<ManagedResource>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        builder.Properties<Enum>().HaveConversion<string>();
        builder.Properties<DateTime>().HaveConversion<UtcConverter>();
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Target>(e =>
        {
            e.Property(t => t.Host).UseCollation("NOCASE");
            e.Property(t => t.Name).UseCollation("NOCASE");
            e.HasIndex(t => new { t.Kind, t.Name }).IsUnique();
            e.HasIndex(t => new { t.Kind, t.Host, t.WinRmPort, t.UseHttps }).IsUnique();
        });
        model.Entity<Project>(e =>
        {
            e.Property(p => p.Name).UseCollation("NOCASE");
            e.HasIndex(p => p.Name).IsUnique();
            e.HasOne(p => p.Target).WithMany().HasForeignKey(p => p.TargetId).OnDelete(DeleteBehavior.Restrict);
            // Projects from before these settings existed get the usual values.
            e.Property(p => p.OpenFirewall).HasDefaultValue(true).HasSentinel(true);
            e.Property(p => p.EnvironmentName).HasDefaultValue("Production");
            e.OwnsOne(p => p.Database, d => d.Property(x => x.BackupFirst).HasDefaultValue(true).HasSentinel(true));
            e.Navigation(p => p.Database).IsRequired();
            e.Property(p => p.PersistentFolders).HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new(),
                new ValueComparer<List<string>>(
                    (a, b) => a!.SequenceEqual(b!),
                    v => v.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                    v => v.ToList()));
            e.Property(p => p.ReplacedOrigins).HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new(),
                new ValueComparer<List<string>>(
                    (a, b) => a!.SequenceEqual(b!),
                    v => v.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                    v => v.ToList())).HasDefaultValue(new List<string>());
            e.Property(p => p.ProxyPath).HasDefaultValue("/api");
        });
        model.Entity<ProjectSetting>(e =>
        {
            e.Property(s => s.Key).UseCollation("NOCASE");
            e.HasIndex(s => new { s.ProjectId, s.Key }).IsUnique();
            e.ToTable(t => t.HasCheckConstraint("CK_ProjectSettings_SecretHasNoValue", "NOT IsSecret OR Value IS NULL"));
        });
        model.Entity<Deployment>().HasIndex(d => new { d.ProjectId, d.StartedUtc });
        model.Entity<DeploymentStep>().HasIndex(s => new { s.DeploymentId, s.Order }).IsUnique();
        model.Entity<ManagedResource>(e =>
        {
            e.Property(r => r.Name).UseCollation("NOCASE");
            e.Property(r => r.Scope).UseCollation("NOCASE");
            e.HasIndex(r => new { r.TargetId, r.Type, r.Scope, r.Name }).IsUnique();
            e.HasOne(r => r.Target).WithMany().HasForeignKey(r => r.TargetId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Deployment>().WithMany().HasForeignKey(r => r.CreatedByDeploymentId).OnDelete(DeleteBehavior.SetNull);
        });
        model.Entity<AppSetting>().HasKey(s => s.Key);
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}

/// <summary>Used only by the "dotnet ef" command line.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<DeployAgentDbContext>
{
    public DeployAgentDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<DeployAgentDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
