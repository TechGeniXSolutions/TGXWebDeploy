using System.Windows.Controls;

namespace DeployAgent.App.Views;

public partial class ConnectionReportView : UserControl
{
    public ConnectionReportView()
    {
        InitializeComponent();
        // The report appears below the button that asked for it, which may be outside the visible part of a form.
        Loaded += (_, _) => BringIntoView();
    }
}
