using System.Windows.Controls;

namespace DeployAgent.App.Views;

public partial class ProjectStepView : UserControl
{
    public ProjectStepView()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }
}
