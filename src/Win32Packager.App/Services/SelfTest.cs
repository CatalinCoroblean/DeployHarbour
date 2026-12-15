using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Win32Packager.App.ViewModels;
using Win32Packager.Core.Packaging;

namespace Win32Packager.App.Services;

/// <summary>
/// DeployHarbour.exe --selftest: shows every page and every dialog in both themes, forces a full layout and
/// render of each, then exits 0. Any XAML or binding-setup error ends the process with exit code 1. The CI
/// runs this on the published exe, so a broken screen never reaches a release.
/// </summary>
internal static class SelfTest
{
    private static readonly BindingErrors Errors = new();

    /// <summary>Called before the window exists, so its own bindings are watched too.</summary>
    public static void Prepare()
    {
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(Errors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
    }

    public static async Task RunAsync(MainViewModel main, Window window)
    {
        try
        {
            var previewDirectory = Environment.GetEnvironmentVariable("WIN32PACKAGER_UI_CAPTURE_DIR");
            if (!string.IsNullOrWhiteSpace(previewDirectory)) Directory.CreateDirectory(previewDirectory);
            foreach (var theme in new[] { "light", "dark" })
            {
                ThemeService.Apply(theme);
                foreach (PageViewModel page in new PageViewModel[] { main.Home, main.NewPackage, main.Batch, main.Library, main.ActivityPage, main.SettingsPage })
                {
                    main.CurrentPage = page;
                    await RenderAsync(window);
                    if (!string.IsNullOrWhiteSpace(previewDirectory))
                    {
                        if (page == main.Home)
                        {
                            var originalQuery = main.Home.Query;
                            main.Home.Query = "7-Zip";
                            await RenderAsync(window);
                            Capture(window, Path.Combine(previewDirectory, $"home-{theme}.png"));
                            main.Home.Query = originalQuery;
                        }
                        if (page == main.Library) Capture(window, Path.Combine(previewDirectory, $"library-{theme}.png"));
                    }
                }
                main.NewPackage.Mode = SourceMode.File;
                main.NewPackage.ShowAdvanced = true;
                main.CurrentPage = main.NewPackage;
                await RenderAsync(window);

                var dialogs = new DialogViewModel[]
                {
                    new ConfirmDialog("Self-test", "Confirm dialog", "OK", "Cancel", danger: true, detail: "Detail"),
                    new DeviceCodeDialog("To sign in, use a web browser to open the page https://microsoft.com/devicelogin and enter the code ABCD12345 to authenticate."),
                    new PublishDialogViewModel(main, new[] { new PackageRecord { DisplayName = "Self-test", DisplayVersion = "1.0" } }),
                };
                foreach (var dialog in dialogs)
                {
                    main.Dialog = dialog;
                    await RenderAsync(window);
                    main.Dialog = null;
                }

                var review = new PublishDialogViewModel(main,
                [
                    new()
                    {
                        DisplayName = "7-Zip", DisplayVersion = "24.09",
                        Build = new() { IntuneWinSha256 = new string('a', 64) },
                        Detection = new() { Type = "msiProductCode", Status = "Confirmed" },
                        Validation = new() { Passed = true, TestedAtUtc = "2026-12-15 14:30 UTC" },
                    },
                ]);
                main.Dialog = review;
                await RenderAsync(window);
                await review.ReviewCommand.ExecuteAsync(null);
                await RenderAsync(window);
                if (!review.Findings.Any(f => f.Level == "Block") || review.PublishCommand.CanExecute(null))
                    throw new InvalidOperationException("A review without an Intune tenant must block publishing.");
                review.EditPlanCommand.Execute(null);
                if (review.IsReview) throw new InvalidOperationException("Back to setup did not reset the review.");
                review.ShowSampleReview();
                review.AcceptWarnings = true;
                await RenderAsync(window);
                if (review.PublishCommand.CanExecute(null)) throw new InvalidOperationException("A visual sample must never be publishable.");
                review.AcceptWarnings = false;
                await RenderAsync(window);
                if (!string.IsNullOrWhiteSpace(previewDirectory))
                    Capture(window, Path.Combine(previewDirectory, $"deployment-review-{theme}.png"));
                main.Dialog = null;
            }
            await RenderAsync(window);
            if (Errors.Messages.Count > 0)
            {
                CrashLog.Write(new InvalidOperationException("Binding path errors:" + Environment.NewLine + string.Join(Environment.NewLine, Errors.Messages.Distinct())));
                Application.Current.Shutdown(2);
                return;
            }
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            Application.Current.Shutdown(1);
        }
    }

    private static void Capture(Window window, string destination)
    {
        if (window.Content is not FrameworkElement surface) throw new InvalidOperationException("The window has no visual surface.");
        var dpi = VisualTreeHelper.GetDpi(surface);
        var width = (int)Math.Ceiling(surface.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(surface.ActualHeight * dpi.DpiScaleY);
        var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(destination);
        png.Save(output);
    }

    private static async Task RenderAsync(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }
}

/// <summary>Collects binding path errors ("property not found"), which WPF otherwise only writes to the debug output.</summary>
internal sealed class BindingErrors : TraceListener
{
    public List<string> Messages { get; } = [];

    public override void Write(string? message) { }

    public override void WriteLine(string? message)
    {
        if (message is not null && message.Contains("BindingExpression path error", StringComparison.Ordinal)) Messages.Add(message);
    }
}
