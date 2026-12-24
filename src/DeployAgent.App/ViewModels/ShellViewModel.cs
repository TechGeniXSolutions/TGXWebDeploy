using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;

namespace DeployAgent.App.ViewModels;

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly INavigationService _navigation;

    public ShellViewModel(INavigationService navigation, NotificationCenter notifications, StatusViewModel status)
    {
        _navigation = navigation;
        Notifications = notifications;
        Status = status;
        Items =
        [
            new NavigationItem("Home", typeof(HomeViewModel), () => navigation.NavigateAsync<HomeViewModel>()),
            new NavigationItem("Projects", typeof(ProjectsViewModel), () => navigation.NavigateAsync<ProjectsViewModel>()),
            new NavigationItem("Servers", typeof(ServersViewModel), () => navigation.NavigateAsync<ServersViewModel>()),
            new NavigationItem("Activity log", typeof(LogViewModel), () => navigation.NavigateAsync<LogViewModel>()),
            new NavigationItem("Settings", typeof(SettingsViewModel), () => navigation.NavigateAsync<SettingsViewModel>())
        ];
        navigation.CurrentChanged += (_, _) => Refresh();
    }

    public IReadOnlyList<NavigationItem> Items { get; }
    public NotificationCenter Notifications { get; }
    public StatusViewModel Status { get; }
    public PageViewModel? CurrentPage => _navigation.Current;
    public bool CanGoBack => _navigation.CanGoBack;

    public Task StartAsync() => _navigation.NavigateAsync<HomeViewModel>();

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private Task GoBackAsync() => _navigation.GoBackAsync();

    private void Refresh()
    {
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(CanGoBack));
        GoBackCommand.NotifyCanExecuteChanged();
        // A page without its own entry, such as a server check, belongs to the section it was opened from.
        if (Items.FirstOrDefault(i => i.PageType == CurrentPage?.GetType()) is not { } section)
            return;
        foreach (var item in Items)
            item.IsCurrent = item == section;
    }
}

public sealed partial class NavigationItem(string label, Type pageType, Func<Task<bool>> open) : ObservableObject
{
    public string Label { get; } = label;
    public Type PageType { get; } = pageType;

    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    [RelayCommand]
    private Task OpenAsync() => open();
}
