using System.Windows;
using System.Windows.Controls;
using Win32Packager.App.ViewModels;

namespace Win32Packager.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // PasswordBox cannot be bound; the token goes straight to the session and is never saved.
        Loaded += (_, _) => { if (DataContext is SettingsViewModel vm && vm.GitHubToken is { } token && Token.Password.Length == 0) Token.Password = token; };
    }

    private void OnTokenChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm) vm.GitHubToken = Token.Password;
    }
}
