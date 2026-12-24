using CommunityToolkit.Mvvm.ComponentModel;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;

namespace DeployAgent.App.ViewModels;

public sealed record HistoryParameter(int ProjectId, string ProjectName);

public sealed partial class HistoryViewModel(IDeploymentRepository deployments) : PageViewModel
{
    private string _projectName = "";

    public override string Title => $"History of {_projectName}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial IReadOnlyList<HistoryRow> Deployments { get; private set; } = [];

    public bool IsEmpty => Deployments.Count == 0;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var (id, name) = (HistoryParameter)parameter!;
        _projectName = name;
        Deployments = [.. (await deployments.ListAsync(id)).Select(d => new HistoryRow(d))];
    }
}

public sealed class HistoryRow(DeploymentSummary deployment)
{
    public string Version => deployment.Version;
    public string Status => StatusDisplay.Text(deployment.Status);
    public string Started => deployment.StartedUtc.ToLocalTime().ToString("g");
    public string Duration => deployment.EndedUtc is { } end ? (end - deployment.StartedUtc).ToString(@"hh\:mm\:ss") : "";
    public string User => deployment.WindowsUser;
}
