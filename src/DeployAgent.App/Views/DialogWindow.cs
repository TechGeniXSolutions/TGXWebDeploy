using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using DeployAgent.App.ViewModels;

namespace DeployAgent.App.Views;

/// <summary>A borderless modal window with a heading, a close button and room for a form. Its look is in Styles.xaml.</summary>
public abstract class DialogWindow : Window
{
    private readonly IDialogViewModel _dialog;
    private bool _mayClose;

    protected DialogWindow(IDialogViewModel dialog)
    {
        DataContext = _dialog = dialog;
        Title = dialog.Title;
        MaxHeight = SystemParameters.WorkArea.Height;
        InputBindings.Add(new KeyBinding(dialog.CancelCommand, Key.Escape, ModifierKeys.None));
        dialog.CloseRequested += (_, _) =>
        {
            _mayClose = true;
            Close();
        };
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Heading") is UIElement heading)
        {
            heading.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ButtonState == MouseButtonState.Pressed)
                    DragMove();
            };
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_mayClose)
            return;
        // Alt+F4 takes the same route as Cancel, which asks about unsaved changes. A window cannot be closed again
        // from inside this event, so that has to wait.
        e.Cancel = true;
        Dispatcher.BeginInvoke(() => _dialog.CancelCommand.Execute(null));
    }
}
