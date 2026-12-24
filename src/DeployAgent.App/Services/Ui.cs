using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using DeployAgent.Core.Abstractions;
using Microsoft.Win32;

namespace DeployAgent.App.Services;

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string question);
    Task ShowErrorAsync(string title, string message);
}

public sealed class MessageBoxDialogService : IDialogService
{
    public Task<bool> ConfirmAsync(string title, string question) =>
        Task.FromResult(Show(title, question, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);

    public Task ShowErrorAsync(string title, string message)
    {
        Show(title, message, MessageBoxButton.OK, MessageBoxImage.Error, MessageBoxResult.OK);
        return Task.CompletedTask;
    }

    private static MessageBoxResult Show(
        string title, string text, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult) =>
        FrontWindow.Find() is { } owner
            ? MessageBox.Show(owner, text, title, buttons, image, defaultResult)
            : MessageBox.Show(text, title, buttons, image, defaultResult);
}

public interface IUiDispatcher
{
    void Post(Action action);
}

public sealed class WpfDispatcher : IUiDispatcher
{
    public void Post(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);
}

public enum AppTheme { System, Light, Dark }

public interface IThemeService
{
    AppTheme Theme { get; }
    Task LoadAsync();
    Task SetAsync(AppTheme theme);
}

public sealed class ThemeService(IAppSettingsStore settings) : IThemeService
{
    private const string Key = "Theme";

    private bool _isDark = true;

    public AppTheme Theme { get; private set; } = AppTheme.Dark;

    public async Task LoadAsync()
    {
        Theme = Enum.TryParse<AppTheme>(await settings.GetAsync(Key), out var saved) && Enum.IsDefined(saved) ? saved : AppTheme.Dark;
        Apply();
        SystemEvents.UserPreferenceChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Theme == AppTheme.System && IsDark() != _isDark)
                Apply();
        });
    }

    public async Task SetAsync(AppTheme theme)
    {
        Theme = theme;
        Apply();
        await settings.SetAsync(Key, theme.ToString());
    }

    private void Apply()
    {
        var app = Application.Current;
        _isDark = IsDark();
        app.ThemeMode = _isDark ? ThemeMode.Dark : ThemeMode.Light;
        var dictionaries = app.Resources.MergedDictionaries;
        var palette = dictionaries.First(d => d.Contains("B.Window"));
        dictionaries[dictionaries.IndexOf(palette)] = new ResourceDictionary
        {
            Source = new Uri($"Themes/Palette.{(_isDark ? "Dark" : "Light")}.xaml", UriKind.Relative)
        };

        // A theme change recreates the controls inside lists such as the navigation, but WPF keeps reporting the old,
        // hidden ones to screen readers until the cached children are reset.
        app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            foreach (Window window in app.Windows)
            {
                if (UIElementAutomationPeer.FromElement(window) is { } peer)
                    ResetChildren(peer);
            }
        });
    }

    private bool IsDark() => Theme switch
    {
        AppTheme.Dark => true,
        AppTheme.Light => false,
        _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0
    };

    private static void ResetChildren(AutomationPeer peer)
    {
        peer.ResetChildrenCache();
        foreach (var child in peer.GetChildren() ?? [])
            ResetChildren(child);
    }
}
