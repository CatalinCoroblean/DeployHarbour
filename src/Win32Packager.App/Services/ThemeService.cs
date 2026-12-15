using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Win32Packager.App.Services;

/// <summary>
/// Light and dark palettes on top of the Windows 11 Fluent control theme. Palette entries are copied into
/// the application's own resources, which take precedence over any merged dictionary.
/// </summary>
public static class ThemeService
{
    public static string Current { get; private set; } = "light";

    public static event Action? Changed;

    public static string Resolve(string preference)
    {
        if (preference is "light" or "dark") return preference;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value && value == 0) return "dark";
        }
        catch (System.Security.SecurityException) { }
        return "light";
    }

    public static void Apply(string preference)
    {
        var theme = Resolve(preference);
        var app = Application.Current;
        app.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Theme/{(theme == "dark" ? "Dark" : "Light")}.xaml") };
        foreach (var key in palette.Keys) app.Resources[key] = palette[key];
        Current = theme;
        foreach (Window window in app.Windows) ApplyTitleBar(window);
        Changed?.Invoke();
    }

    /// <summary>Dark title bar to match the dark theme (Windows 10 20H1 and later).</summary>
    public static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var dark = Current == "dark" ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

