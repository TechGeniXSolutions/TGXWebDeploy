using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DeployAgent.Infrastructure.Storage;

public sealed class ServerRepository(IDbContextFactory<DeployAgentDbContext> contexts) : IServerRepository
{
    private const int SqliteConstraintUnique = 2067;

    public async Task<IReadOnlyList<ServerSummary>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Targets.Where(t => t.Kind == TargetKind.Remote).OrderBy(t => t.Name)
            .Select(t => new ServerSummary(t.Id, t.Name, t.Host, t.WinRmPort, t.UseHttps, db.Projects.Count(p => p.TargetId == t.Id), t.AcceptedCertificate))
            .ToListAsync(ct);
    }

    public async Task<ServerInput?> GetInputAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Targets.Where(t => t.Id == id && t.Kind == TargetKind.Remote)
            .Select(t => new ServerInput
            {
                Id = t.Id, Name = t.Name, Host = t.Host, Port = t.WinRmPort, UseHttps = t.UseHttps,
                AcceptedCertificate = t.AcceptedCertificate ?? ""
            })
            .SingleOrDefaultAsync(ct);
    }

    public async Task<string?> GetCredentialReferenceAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Targets.Where(t => t.Id == id).Select(t => t.CredentialReference).SingleOrDefaultAsync(ct);
    }

    public async Task<int> SaveAsync(ServerInput input, CredentialChange? credential = null, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        Target target;
        if (input.Id is { } id)
        {
            target = await db.Targets.SingleOrDefaultAsync(t => t.Id == id && t.Kind == TargetKind.Remote, ct)
                ?? throw new InvalidOperationException("This server no longer exists.");
        }
        else
        {
            target = new Target { Kind = TargetKind.Remote };
            db.Targets.Add(target);
        }

        target.Name = input.Name.Trim();
        target.Host = input.Host.Trim();
        target.WinRmPort = input.Port ?? throw new ArgumentException("The port is missing.", nameof(input));
        target.UseHttps = input.UseHttps;
        target.AcceptedCertificate = input.UseHttps && input.AcceptedCertificate.Length > 0 ? input.AcceptedCertificate : null;
        target.AllowUntrustedCertificate = false;
        if (credential is not null)
            target.CredentialReference = credential.Reference;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteExtendedErrorCode: SqliteConstraintUnique } inner)
        {
            throw new DuplicateServerException(inner.Message.Contains("Targets.Name")
                ? $"A server named \"{target.Name}\" already exists."
                : $"{target.Host} on port {target.WinRmPort} is already saved under another name.", ex);
        }
        return target.Id;
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var projects = await db.Projects.Where(p => p.TargetId == id).OrderBy(p => p.Name).Select(p => p.Name).ToListAsync(ct);
        if (projects.Count > 0)
            throw new ServerInUseException($"These projects use it: {string.Join(", ", projects)}. Choose another server for them first.");
        if (await db.ManagedResources.AnyAsync(r => r.TargetId == id, ct))
            throw new ServerInUseException("GenixDeploy created websites or other items on this server and needs the server to keep track of them.");
        await db.Targets.Where(t => t.Id == id && t.Kind == TargetKind.Remote).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
