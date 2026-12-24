using System.Windows;
using System.Windows.Controls;
using DeployAgent.App.ViewModels;

namespace DeployAgent.App.Views;

public partial class WebsitesStepView : UserControl
{
    public WebsitesStepView()
    {
        InitializeComponent();
        Loaded += (_, _) => PublicHostBox.Focus();
    }

    // WPF does not allow binding to a password box.
    private void OnPasswordChanged(object sender, RoutedEventArgs e) =>
        ((WebsitesStepContent)DataContext).Certificates.ImportPassword = PfxPasswordBox.Password;
}
