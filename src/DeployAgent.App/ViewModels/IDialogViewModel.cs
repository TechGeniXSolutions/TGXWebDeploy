using CommunityToolkit.Mvvm.Input;

namespace DeployAgent.App.ViewModels;

/// <summary>A form that is shown in a dialog window.</summary>
public interface IDialogViewModel
{
    string Title { get; }

    /// <summary>Asks about unsaved changes, then closes.</summary>
    IAsyncRelayCommand CancelCommand { get; }

    /// <summary>Raised when the dialog should close, after any question about unsaved changes.</summary>
    event EventHandler? CloseRequested;
}
