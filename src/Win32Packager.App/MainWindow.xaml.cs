using System.ComponentModel;
using System.Windows;
using Win32Packager.App.Services;
using Win32Packager.App.ViewModels;

namespace Win32Packager.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this);
    }

    /// <summary>Closing while work runs asks first: a stopped build is discarded, a stopped upload deletes the half-created app.</summary>
    protected override async void OnClosing(CancelEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.Jobs.IsBusy || _confirmedClose)
        {
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        var leave = await vm.ConfirmAsync("Work is still running", $"'{vm.Jobs.Current?.Name}' is running and {vm.Jobs.PendingCount} more are queued. Close and stop them?", "Stop and close", danger: true);
        if (!leave) return;
        vm.Jobs.ClearPending();
        if (vm.Jobs.Current is { } job)
        {
            vm.Jobs.Stop(job);
            await Task.WhenAny(job.Completion, Task.Delay(TimeSpan.FromSeconds(15)));
        }
        _confirmedClose = true;
        Close();
    }

    private bool _confirmedClose;
}
