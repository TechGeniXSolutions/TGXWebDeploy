using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;
using DeployAgent.Infrastructure.Storage;

namespace DeployAgent.App.ViewModels;

public sealed record ThemeOption(AppTheme Theme, string Label)
{
    // Screen readers announce list items by their text form.
    public override string ToString() => Label;
}

public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly IThemeService _themes;

    public SettingsViewModel(IThemeService themes, AppDataFolder folder)
    {
        _themes = themes;
        DataFolder = folder.Root;
        SelectedTheme = Themes.First(t => t.Theme == themes.Theme);
    }

    public override string Title => "Settings";
    public override bool IsTopLevel => true;
    public string DataFolder { get; }

    public IReadOnlyList<ThemeOption> Themes { get; } =
    [
        new(AppTheme.System, "Same as Windows"), new(AppTheme.Light, "Light"), new(AppTheme.Dark, "Dark")
    ];

    [ObservableProperty]
    public partial ThemeOption SelectedTheme { get; set; }

    partial void OnSelectedThemeChanged(ThemeOption value)
    {
        if (value.Theme != _themes.Theme)
            ApplyThemeCommand.Execute(value.Theme);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ApplyThemeAsync(AppTheme theme) => _themes.SetAsync(theme);
}
