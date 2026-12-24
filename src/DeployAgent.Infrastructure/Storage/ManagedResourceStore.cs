using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace DeployAgent.Infrastructure.Storage;

public sealed class ManagedResourceStore(IDbContextFactory<DeployAgentDbContext> contexts) : IManagedResourceStore
{
    public async Task<IReadOnlySet<string>> ListAsync(int projectId, ManagedResourceType type, CancellationToken ct = default, string scope = "")
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var names = await db.ManagedResources
            .Where(r => r.ProjectId == projectId && r.Type == type && r.Scope == scope && db.Projects.Any(p => p.Id == projectId && p.TargetId == r.TargetId))
            .Select(r => r.Name).ToListAsync(ct);
        return names.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task AddAsync(int projectId, int deploymentId, ManagedResourceType type, string name, string scope = "")
    {
        await using var db = await contexts.CreateDbContextAsync();
        var targetId = await db.Projects.Where(p => p.Id == projectId).Select(p => p.TargetId).SingleAsync();
        var existing = await db.ManagedResources.SingleOrDefaultAsync(r => r.TargetId == targetId && r.Type == type && r.Scope == scope && r.Name == name);
        if (existing is null)
        {
            db.ManagedResources.Add(new ManagedResource
            {
                TargetId = targetId, ProjectId = projectId, CreatedByDeploymentId = deploymentId, Type = type, Scope = scope, Name = name, CreatedUtc = DateTime.UtcNow
            });
        }
        else
        {
            // Left over from a project that was removed here, or whose resource was deleted on the server by hand.
            existing.ProjectId = projectId;
        }
        await db.SaveChangesAsync();
    }

    public async Task RemoveAsync(int projectId, ManagedResourceType type, string name, string scope = "")
    {
        await using var db = await contexts.CreateDbContextAsync();
        await db.ManagedResources.Where(r => r.ProjectId == projectId && r.Type == type && r.Scope == scope && r.Name == name).ExecuteDeleteAsync();
    }
}
