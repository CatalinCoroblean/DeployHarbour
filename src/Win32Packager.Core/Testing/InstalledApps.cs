using Microsoft.Win32;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Testing;

public sealed record InstalledApp(
    string KeyName, string RegistryView, string Hive, string DisplayName, string? DisplayVersion, string? Publisher,
    string? UninstallString, string? QuietUninstallString, string? InstallLocation, bool SystemComponent, bool WindowsInstaller)
{
    public string Key => $"{Hive}|{RegistryView}|{KeyName}";
}

/// <summary>The same registry walk as the device-side Find-InstalledApplication: HKLM in both views, then HKCU.</summary>
public static class InstalledApps
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    public static IReadOnlyList<InstalledApp> Find(string displayNamePattern = "*", string? productCode = null)
    {
        var locations = new List<(RegistryHive Hive, RegistryView View)>();
        if (Environment.Is64BitOperatingSystem)
        {
            locations.Add((RegistryHive.LocalMachine, RegistryView.Registry64));
            locations.Add((RegistryHive.LocalMachine, RegistryView.Registry32));
        }
        else
        {
            locations.Add((RegistryHive.LocalMachine, RegistryView.Registry32));
        }
        locations.Add((RegistryHive.CurrentUser, RegistryView.Default));

        var results = new List<InstalledApp>();
        foreach (var (hive, view) in locations)
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(UninstallKey);
            if (uninstall is null) continue;
            foreach (var subName in uninstall.GetSubKeyNames())
            {
                using var sub = uninstall.OpenSubKey(subName);
                if (sub is null) continue;
                var displayName = sub.GetValue("DisplayName")?.ToString();
                if (string.IsNullOrWhiteSpace(displayName)) continue;
                if (productCode is not null)
                {
                    if (!subName.Equals(productCode, StringComparison.OrdinalIgnoreCase)) continue;
                }
                else if (!Text.WildcardMatch(displayNamePattern, displayName))
                {
                    continue;
                }
                results.Add(new InstalledApp(
                    subName, view.ToString(), hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM", displayName,
                    sub.GetValue("DisplayVersion")?.ToString(), sub.GetValue("Publisher")?.ToString(),
                    sub.GetValue("UninstallString")?.ToString(), sub.GetValue("QuietUninstallString")?.ToString(),
                    sub.GetValue("InstallLocation")?.ToString(),
                    sub.GetValue("SystemComponent")?.ToString() == "1", sub.GetValue("WindowsInstaller")?.ToString() == "1"));
            }
        }
        return results;
    }
}
