using System.Windows;
using System.Windows.Controls;
using DeployAgent.App.ViewModels;

namespace DeployAgent.App.Views;

public partial class DatabaseStepView : UserControl
{
    public DatabaseStepView()
    {
        InitializeComponent();
        // The view is new each time the step opens, but passwords typed before are still in the form.
        Loaded += (_, _) => (AdminPasswordBox.Password, RuntimePasswordBox.Password) = (Form.AdminPassword, Form.RuntimePassword);
    }

    private DatabaseFormViewModel Form => (DatabaseFormViewModel)DataContext;

    // WPF does not allow binding to a password box.
    private void OnAdminPasswordChanged(object sender, RoutedEventArgs e) => Form.AdminPassword = AdminPasswordBox.Password;
    private void OnRuntimePasswordChanged(object sender, RoutedEventArgs e) => Form.RuntimePassword = RuntimePasswordBox.Password;
}
