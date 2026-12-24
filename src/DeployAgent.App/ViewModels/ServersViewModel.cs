using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using Microsoft.Extensions.Logging;

namespace DeployAgent.App.ViewModels;

/// <summary>The saved profiles of remote servers.</summary>
public sealed partial class ServersViewModel(
    IServerRepository serverStore, IServerEditor editor, CredentialVault vault, INavigationService navigation, IDialogService dialogs,
    INotifier notifier, StatusMonitor monitor, ILogger<ServersViewModel> logger) : PageViewModel
{
    public override string Title => "Servers";
    public override bool IsTopLevel => true;
    public override PageAction Action => new("_Create", CreateCommand);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial IReadOnlyList<ServerCard> Servers { get; private set; } = [];

    public bool IsEmpty => Servers.Count == 0;

    public override Task OnNavigatedToAsync(object? parameter) => LoadAsync();

    private async Task LoadAsync() => Servers = [.. (await serverStore.ListAsync()).Select(s => new ServerCard(s))];

    [RelayCommand]
    private Task CreateAsync() => EditServerAsync(null);

    [RelayCommand]
    private Task EditAsync(ServerCard card) => EditServerAsync(card.Id);

    private async Task EditServerAsync(int? id)
    {
        if (await editor.OpenAsync(id) is not null)
            await LoadAsync();
    }

    [RelayCommand]
    private Task CheckAsync(ServerCard card) => navigation.NavigateAsync<ServerViewModel>(new ServerParameter(card.Id, card.Name));

    [RelayCommand]
    private async Task DeleteAsync(ServerCard card)
    {
        if (!await dialogs.ConfirmAsync("Remove server",
            $"Remove \"{card.Name}\" and its saved sign-in from GenixDeploy?\n\nThis cannot be undone. Nothing on the server is changed."))
            return;
        try
        {
            await serverStore.DeleteAsync(card.Id);
        }
        catch (ServerInUseException ex)
        {
            await dialogs.ShowErrorAsync("Server not removed", ex.Message);
            return;
        }
        await vault.CleanUpAsync();
        logger.LogInformation("Removed server {Server}", card.Name);
        notifier.Notify(NotificationKind.Info, "Server removed", card.Name);
        await LoadAsync();
        monitor.RequestRefresh();
    }
}

public sealed class ServerCard(ServerSummary server)
{
    public int Id => server.Id;
    public string Name => server.Name;
    public string Address => $"{server.Host}, WinRM port {server.Port} over {(server.UseHttps ? "HTTPS" : "HTTP")}";
    public string Usage => server.ProjectCount switch
    {
        0 => "Not used by a project yet",
        1 => "Used by 1 project",
        var count => $"Used by {count} projects"
    };
}
