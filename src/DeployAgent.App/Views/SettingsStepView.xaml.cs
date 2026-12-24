using System.Windows;
using System.Windows.Controls;
using DeployAgent.App.ViewModels;

namespace DeployAgent.App.Views;

public partial class SettingsStepView : UserControl
{
    public SettingsStepView() => InitializeComponent();

    private ProjectFormViewModel Form => (ProjectFormViewModel)DataContext;

    // WPF does not allow binding to a password box.
    private void OnSecretChanged(object sender, RoutedEventArgs e)
    {
        if (Form.NewIsSecret)
            Form.NewValue = NewSecretBox.Password;
    }

    // Keep what was typed when switching between the visible and the hidden box.
    private void OnSecretClick(object sender, RoutedEventArgs e) => NewSecretBox.Password = Form.NewIsSecret ? Form.NewValue : "";

    private void OnAddClick(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        NewSecretBox.Clear();
        NewKeyBox.Focus();
    });
}
