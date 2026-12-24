using System.Windows;
using DeployAgent.App.ViewModels;

namespace DeployAgent.App.Views;

public partial class ServerEditorWindow : DialogWindow
{
    private readonly ServerEditorViewModel _editor;

    public ServerEditorWindow(ServerEditorViewModel editor) : base(editor)
    {
        _editor = editor;
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }

    // WPF does not allow binding to a password box.
    private void OnPasswordChanged(object sender, RoutedEventArgs e) => _editor.Password = PasswordBox.Password;
}
