using System.Windows;
using DeployAgent.App.ViewModels;
using DeployAgent.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAgent.App.Services;

public interface IProjectWizard
{
    /// <summary>Opens the wizard for a project, or for a new one when the id is null. Returns true when it was saved.</summary>
    /// <param name="deployOnly">Start with choosing files, for a project that is already set up.</param>
    Task<bool> OpenAsync(int? projectId, bool deployOnly = false);
}

public interface IServerEditor
{
    /// <summary>Lets the user edit a server, or create one when the id is null. Returns its id when it was saved.</summary>
    Task<int?> OpenAsync(int? serverId);
}

public sealed class ProjectWizardDialog(IServiceProvider services) : IProjectWizard
{
    public async Task<bool> OpenAsync(int? projectId, bool deployOnly = false)
    {
        var wizard = services.GetRequiredService<ProjectWizardViewModel>();
        await wizard.LoadAsync(projectId, deployOnly);
        FrontWindow.ShowModal(new ProjectWizardWindow(wizard));
        return wizard.IsSaved;
    }
}

public sealed class ServerEditorDialog(IServiceProvider services) : IServerEditor
{
    public async Task<int?> OpenAsync(int? serverId)
    {
        var editor = services.GetRequiredService<ServerEditorViewModel>();
        await editor.LoadAsync(serverId);
        FrontWindow.ShowModal(new ServerEditorWindow(editor));
        return editor.SavedId;
    }
}

internal static class FrontWindow
{
    /// <summary>
    /// Finds the window that new dialogs and message boxes must belong to. Closing one enables its owner again, so using
    /// the main window while a dialog is open would let the user click behind that dialog.
    /// </summary>
    public static Window? Find()
    {
        var window = Application.Current.MainWindow is { IsVisible: true } main ? main : null;
        while (window?.OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible) is { } dialog)
            window = dialog;
        return window;
    }

    /// <summary>Shows a dialog over the front window, which is dimmed meanwhile.</summary>
    public static void ShowModal(DialogWindow dialog)
    {
        var owner = Find();
        dialog.Owner = owner;
        Dim(owner, true);
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            Dim(owner, false);
        }
    }

    private static void Dim(Window? window, bool dimmed)
    {
        if (window is MainWindow main)
            main.IsDimmed = dimmed;
        else if (window is not null)
            window.Opacity = dimmed ? 0.6 : 1;
    }
}
