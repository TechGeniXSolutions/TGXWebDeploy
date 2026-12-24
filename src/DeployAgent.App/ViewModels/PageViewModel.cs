using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DeployAgent.App.ViewModels;

/// <summary>The main action of a page, shown at the right end of its heading row.</summary>
public sealed record PageAction(string Label, ICommand Command);

public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>Top-level pages are reached from the top bar and have no Back button.</summary>
    public virtual bool IsTopLevel => false;

    /// <summary>False for pages that bring their own heading.</summary>
    public virtual bool ShowsHeading => true;

    public virtual PageAction? Action => null;

    public virtual Task OnNavigatedToAsync(object? parameter) => Task.CompletedTask;

    public virtual Task<bool> CanLeaveAsync() => Task.FromResult(true);
}
