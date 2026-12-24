using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;

namespace DeployAgent.App.ViewModels;

public sealed partial class HomeViewModel(INavigationService navigation, IProjectWizard wizard) : PageViewModel
{
    public override string Title => "Home";
    public override bool IsTopLevel => true;
    public override bool ShowsHeading => false;

    [RelayCommand]
    private async Task NewProjectAsync()
    {
        if (await wizard.OpenAsync(null))
            await navigation.NavigateAsync<ProjectsViewModel>();
    }

    [RelayCommand]
    private Task ShowProjectsAsync() => navigation.NavigateAsync<ProjectsViewModel>();
}
