using System.ComponentModel;
using System.Windows;

namespace DeployAgent.App.Views;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    /// <summary>Darkens the window while a dialog is open over it.</summary>
    public bool IsDimmed
    {
        set => Dim.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        // The taskbar can close this window behind an open dialog, which may be running a deployment.
        if (OwnedWindows.OfType<DialogWindow>().LastOrDefault() is { } dialog)
        {
            e.Cancel = true;
            dialog.Activate();
        }
    }
}
