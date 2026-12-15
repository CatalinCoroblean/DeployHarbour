using System.IO;
using System.Windows;
using System.Windows.Threading;
using Win32Packager.App.Services;
using Win32Packager.App.ViewModels;
using Win32Packager.Core.Common;
using Win32Packager.Core.Library;

namespace Win32Packager.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Anything unhandled is logged and shown, never a silent crash.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => CrashLog.Write(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => { CrashLog.Write(args.Exception); args.SetObserved(); };

        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == AppUpdater.ApplyFlag)
        {
            _ = ApplyUpdateAsync(e.Args);
            return;
        }

        var settings = Settings.Load();
        ThemeService.Apply(settings.Theme);

        var selfTest = e.Args.Contains("--selftest", StringComparer.OrdinalIgnoreCase);
        if (selfTest)
        {
            SelfTest.Prepare();
            try { AppUpdater.VerifyCurrentIdentityForSelfTest(); }
            catch (Exception ex) { CrashLog.Write(ex); Shutdown(1); return; }
        }
        var main = new MainViewModel(settings);
        var window = new MainWindow { DataContext = main };
        MainWindow = window;
        window.Show();
        if (selfTest)
        {
            _selfTest = true;
            _ = SelfTest.RunAsync(main, window);
            return;
        }
        _ = main.StartAsync();
    }

    private async Task ApplyUpdateAsync(string[] args)
    {
        await AppUpdater.ApplyAsync(args);
        Shutdown();
    }

    private bool _selfTest;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write(e.Exception);
        if (_selfTest) { e.Handled = true; Shutdown(1); return; }
        MessageBox.Show(MainWindow, FriendlyError.Explain(e.Exception) + "\n\nThe details are in the Activity log.", AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}

internal static class CrashLog
{
    public static void Write(Exception? exception)
    {
        if (exception is null) return;
        try
        {
            Directory.CreateDirectory(AppPaths.Logs);
            File.AppendAllText(Path.Combine(AppPaths.Logs, "crash.log"), $"{DateTime.Now:O} {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
