using System.Text.Json;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace DeployAgent.Infrastructure.Storage;

public sealed class DeploymentRecorder(IDbContextFactory<DeployAgentDbContext> contexts) : IDeploymentRecorder
{
    public async Task<int> StartAsync(DeploymentRequest request, string version, IReadOnlyList<IDeploymentStep> steps)
    {
        await using var db = await contexts.CreateDbContextAsync();
        var deployment = new Deployment
        {
            ProjectId = request.ProjectId,
            Version = version,
            StartedUtc = DateTime.UtcNow,
            Status = DeploymentStatus.Running,
            WindowsUser = $@"{Environment.UserDomainName}\{Environment.UserName}",
            BackendReleasePath = $@"{request.InstallRoot}\backend\releases\{version}",
            FrontendReleasePath = $@"{request.InstallRoot}\frontend\releases\{version}",
            // Listed one by one, so that nothing secret can slip in when the request grows.
            SettingsSnapshot = JsonSerializer.Serialize(new
            {
                request.ProjectName, request.ServerName, request.Connection.Host, request.InstallRoot,
                BackendSource = request.Backend.Path, FrontendSource = request.Frontend.Path,
                BackendSite = request.BackendSite, FrontendSite = request.FrontendSite, request.PersistentFolders, request.OpenFirewall,
                Database = request.Database is not { } database ? null : new { database.Name, Server = database.Admin.Server, database.RuntimeServer, database.Mode, database.Schema, database.SchemaSource },
                SettingNames = request.Variables.Select(v => v.Name), request.BackendInfo.EntryPoint, Runtime = request.BackendInfo.Runtime?.ToString()
            }),
            Steps = [.. steps.Select((s, i) => new DeploymentStep { Order = i, StepId = s.Id, Title = s.Title, Status = StepStatus.Pending })]
        };
        db.Deployments.Add(deployment);
        await db.SaveChangesAsync();
        return deployment.Id;
    }

    public async Task UpdateStepAsync(int deploymentId, string stepId, StepStatus status, TimeSpan? duration = null, string? error = null)
    {
        await using var db = await contexts.CreateDbContextAsync();
        var step = await db.DeploymentSteps.SingleAsync(s => s.DeploymentId == deploymentId && s.StepId == stepId);
        step.Status = status;
        step.DurationMilliseconds = (long?)duration?.TotalMilliseconds ?? step.DurationMilliseconds;
        step.Error = error ?? step.Error;
        await db.SaveChangesAsync();
    }

    public async Task SaveUndoStateAsync(int deploymentId, string stepId, string state)
    {
        await using var db = await contexts.CreateDbContextAsync();
        await db.DeploymentSteps.Where(s => s.DeploymentId == deploymentId && s.StepId == stepId)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.UndoState, state));
    }

    public async Task LogAsync(int deploymentId, DeploymentLogEntry entry)
    {
        await using var db = await contexts.CreateDbContextAsync();
        db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentId = deploymentId, TimestampUtc = entry.TimestampUtc, Level = entry.Level, Message = entry.Message
        });
        await db.SaveChangesAsync();
    }

    public async Task CompleteAsync(int deploymentId, DeploymentStatus status)
    {
        await using var db = await contexts.CreateDbContextAsync();
        await db.Deployments.Where(d => d.Id == deploymentId)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, status).SetProperty(d => d.EndedUtc, DateTime.UtcNow));
    }

    public async Task<int> MarkInterruptedAsync()
    {
        await using var db = await contexts.CreateDbContextAsync();
        return await db.Deployments.Where(d => d.Status == DeploymentStatus.Running || d.Status == DeploymentStatus.Pending)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, DeploymentStatus.Interrupted));
    }
}
