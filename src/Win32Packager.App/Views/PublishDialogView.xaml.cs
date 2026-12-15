using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Win32Packager.App.Views;

public partial class PublishDialogView : UserControl
{
    public PublishDialogView() => InitializeComponent();

    private void OnReviewHeadingVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is TextBlock heading && heading.IsVisible)
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (heading.IsVisible) heading.Focus();
            }, DispatcherPriority.Input);
    }
}
