using DeployAgent.App.ViewModels;

namespace DeployAgent.App.Views;

public partial class ProjectWizardWindow : DialogWindow
{
    public ProjectWizardWindow(ProjectWizardViewModel wizard) : base(wizard) => InitializeComponent();
}
