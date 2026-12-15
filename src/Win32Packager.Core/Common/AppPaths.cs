using System.Reflection;

namespace Win32Packager.Core.Common;

public static class AppInfo
{
    public const string Name = "DeployHarbour";

    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(AppInfo).Assembly.GetName().Version?.ToString(3)
        ?? "3.1.0";

    public static string UserAgent => $"{Name}/{Version}";
}

/// <summary>Where settings, logs, caches and the package library live.</summary>
public static class AppPaths
{
    /// <summary>The user's roaming profile, or ProgramData when there is none (SYSTEM, services).</summary>
    public static string DataRoot
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            // Keep the existing profile directory so rebranding does not reset preferences or the library.
            return Path.Combine(root, "Win32Packager");
        }
    }

    public static string Settings => Path.Combine(DataRoot, "settings.json");
    public static string Logs => Path.Combine(DataRoot, "Logs");
    public static string TokenCache => Path.Combine(DataRoot, "msal.cache");
    public static string DefaultPackages => @"C:\Packages";

    public static string EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
