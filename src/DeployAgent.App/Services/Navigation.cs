using DeployAgent.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAgent.App.Services;

public interface INavigationService
{
    PageViewModel? Current { get; }
    bool CanGoBack { get; }
    event EventHandler? CurrentChanged;

    /// <summary>Opens a page. Returns false when the current page refused to close.</summary>
    Task<bool> NavigateAsync<TPage>(object? parameter = null) where TPage : PageViewModel;
    Task<bool> GoBackAsync();
}

public sealed class NavigationService(IServiceProvider services) : INavigationService
{
    private readonly record struct Entry(Type Page, object? Parameter);

    private readonly Stack<Entry> _back = new();
    private Entry? _currentEntry;
    private bool _busy;

    public PageViewModel? Current { get; private set; }
    public bool CanGoBack => _back.Count > 0;
    public event EventHandler? CurrentChanged;

    public Task<bool> NavigateAsync<TPage>(object? parameter = null) where TPage : PageViewModel =>
        OpenAsync(new Entry(typeof(TPage), parameter), goingBack: false);

    public Task<bool> GoBackAsync() =>
        _back.TryPeek(out var entry) ? OpenAsync(entry, goingBack: true) : Task.FromResult(false);

    private async Task<bool> OpenAsync(Entry entry, bool goingBack)
    {
        if (_busy)
            return false;
        _busy = true;
        try
        {
            if (Current is not null && !await Current.CanLeaveAsync())
                return false;

            // Load before switching, so a failed load leaves the user on a working page.
            var page = (PageViewModel)services.GetRequiredService(entry.Page);
            await page.OnNavigatedToAsync(entry.Parameter);

            if (goingBack)
                _back.Pop();
            else if (page.IsTopLevel)
                _back.Clear();
            else if (_currentEntry is { } previous)
                _back.Push(previous);
            _currentEntry = entry;
            Current = page;
        }
        finally
        {
            _busy = false;
        }
        CurrentChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
