using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using Microsoft.Extensions.Logging;

namespace DeployAgent.App.ViewModels;

public sealed partial class ProjectsViewModel(
    IProjectRepository projects, IProjectWizard wizard, INavigationService navigation, IDialogService dialogs, INotifier notifier,
    ILogger<ProjectsViewModel> logger) : PageViewModel
{
    public override string Title => "Projects";
    public override bool IsTopLevel => true;
    public override PageAction Action => new("_Create", CreateCommand);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial IReadOnlyList<ProjectCard> Projects { get; private set; } = [];

    public bool IsEmpty => Projects.Count == 0;

    public override Task OnNavigatedToAsync(object? parameter) => LoadAsync();

    private async Task LoadAsync() => Projects = [.. (await projects.ListAsync()).Select(p => new ProjectCard(p))];

    [RelayCommand]
    private Task CreateAsync() => OpenAsync(null);

    [RelayCommand]
    private Task EditAsync(ProjectCard card) => OpenAsync(card.Id);

    [RelayCommand]
    private Task DeployAsync(ProjectCard card) => OpenAsync(card.Id, deployOnly: true);

    private async Task OpenAsync(int? id, bool deployOnly = false)
    {
        if (await wizard.OpenAsync(id, deployOnly))
            await LoadAsync();
    }

    [RelayCommand]
    private Task CheckServerAsync(ProjectCard card) =>
        navigation.NavigateAsync<ServerViewModel>(new ServerParameter(card.ServerId, card.ServerName));

    [RelayCommand]
    private Task ShowHistoryAsync(ProjectCard card) =>
        navigation.NavigateAsync<HistoryViewModel>(new HistoryParameter(card.Id, card.Name));

    [RelayCommand]
    private async Task DeleteAsync(ProjectCard card)
    {
        var confirmed = await dialogs.ConfirmAsync("Remove project",
            $"Remove \"{card.Name}\" and its deployment history from GenixDeploy?\n\n"
            + "This cannot be undone. Websites, databases and files on the server are not changed.");
        if (!confirmed)
            return;

        await projects.DeleteAsync(card.Id);
        logger.LogInformation("Removed project {Project}", card.Name);
        notifier.Notify(NotificationKind.Info, "Project removed", card.Name);
        await LoadAsync();
    }
}

public sealed class ProjectCard(ProjectSummary summary)
{
    public int Id => summary.Id;
    public string Name => summary.Name;
    public string TargetText => summary.TargetKind == TargetKind.Local ? "This computer" : $"Remote server {summary.TargetName}";
    public int? ServerId => summary.ServerId;
    public string ServerName => summary.TargetName;
    public string BackendUrl => summary.BackendUrl;
    public string FrontendUrl => summary.FrontendUrl;
    public DeploymentStatus? Status => summary.LastStatus;
    public string StatusGlyph => StatusDisplay.Glyph(summary.LastStatus);
    public string StatusText => summary.LastDeployedUtc is { } when
        ? $"{StatusDisplay.Text(summary.LastStatus)}, {when.ToLocalTime():g}"
        : StatusDisplay.Text(summary.LastStatus);
}

public static class StatusDisplay
{
    public static string Text(DeploymentStatus? status) => status switch
    {
        null => "Not deployed yet",
        DeploymentStatus.Pending => "Waiting to start",
        DeploymentStatus.Running => "In progress",
        DeploymentStatus.RolledBack => "Rolled back",
        DeploymentStatus.NeedsAttention => "Deployed, but does not work",
        _ => status.Value.ToString()
    };

    // Segoe Fluent Icons / Segoe MDL2 Assets.
    public static string Glyph(DeploymentStatus? status) => status switch
    {
        DeploymentStatus.Succeeded => "\uE73E",
        DeploymentStatus.Failed or DeploymentStatus.Cancelled => "\uE711",
        DeploymentStatus.Interrupted or DeploymentStatus.NeedsAttention => "\uE7BA",
        DeploymentStatus.RolledBack => "\uE7A7",
        DeploymentStatus.Running or DeploymentStatus.Pending => "\uE895",
        _ => "\uE946"
    };
}
