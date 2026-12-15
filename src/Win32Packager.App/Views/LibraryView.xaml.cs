using System.Windows;
using System.Windows.Controls;
using Win32Packager.App.ViewModels;

namespace Win32Packager.App.Views;

public partial class LibraryView : UserControl
{
    public LibraryView() => InitializeComponent();

    private void OnRowChecked(object sender, RoutedEventArgs e)
    {
        if (DataContext is LibraryViewModel vm) vm.SelectionChanged();
    }
}
