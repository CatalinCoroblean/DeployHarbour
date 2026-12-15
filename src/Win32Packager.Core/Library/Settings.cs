using System.Text.Json;
using System.Text.Json.Serialization;
using Win32Packager.Core.Common;
using Win32Packager.Core.Net;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Sources;
using Win32Packager.Core.Testing;

namespace Win32Packager.Core.Library;

public sealed class PublishDefaults
{
    public string Notifications { get; set; } = "showAll";
    public bool SupersedePrevious { get; set; } = true;
    public string SupersedenceType { get; set; } = "update";
    public bool CopyPreviousAssignments { get; set; } = true;
    public bool KeepOnFailure { get; set; }
}

public sealed class RecentTenant
{
    public string Tenant { get; set; } = string.Empty;
    public string? TenantId { get; set; }
    public string? Name { get; set; }
    public string? Account { get; set; }
    public string? LastUsedUtc { get; set; }
}

/// <summary>
/// User settings. A GitHub token is deliberately not part of this file: it is kept for the session only,
/// so a copied profile never carries a credential.
/// </summary>
public sealed class Settings
{
    public string OutputPath { get; set; } = AppPaths.DefaultPackages;
    /// <summary>light, dark or system.</summary>
    public string Theme { get; set; } = "light";
    public bool ReduceMotion { get; set; }
    public string Architecture { get; set; } = "x64";
    public string? Locale { get; set; }
    public string? ClientId { get; set; }
    public bool DeviceCodeSignIn { get; set; }
    public string? SigningCertificateThumbprint { get; set; }
    public string? TimestampServer { get; set; } = "http://timestamp.digicert.com";
    public bool CheckUpdatesOnStart { get; set; } = true;
    /// <summary>Also ask the vendors (Evergreen, GitHub releases) and build whichever source has the newest stable version.</summary>
    public bool UseVendorSources { get; set; } = true;
    public bool IncludeAppPreviews { get; set; }
    public bool IncludePublicAppPreviews { get; set; }
    public string? LastUpdateCheckUtc { get; set; }
    public PublishDefaults PublishDefaults { get; set; } = new();
    public List<RecentTenant> RecentTenants { get; set; } = [];
    /// <summary>Pinned signer per app (WinGet/Chocolatey ID or name), applied to later builds of the same app.</summary>
    public Dictionary<string, List<string>> SignerPins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public static Settings Load()
    {
        try
        {
            var settings = Files.LoadJson<Settings>(AppPaths.Settings) ?? new Settings();
            settings.SignerPins = new Dictionary<string, List<string>>(settings.SignerPins, StringComparer.OrdinalIgnoreCase);
            // 2.x stored a token here; it is dropped on load and never written back.
            settings.Extra?.Remove("gitHubToken");
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A damaged settings file must not stop the app; keep the bad copy for support.
            try { File.Copy(AppPaths.Settings, AppPaths.Settings + ".bad", overwrite: true); } catch (IOException) { }
            return new Settings();
        }
    }

    public void Save() => Files.SaveJsonAtomic(AppPaths.Settings, this);

    public void RememberTenant(string tenant, string tenantId, string name, string account)
    {
        RecentTenants.RemoveAll(t => t.Tenant.Equals(tenant, StringComparison.OrdinalIgnoreCase) || (t.TenantId is not null && t.TenantId == tenantId));
        RecentTenants.Insert(0, new RecentTenant { Tenant = tenant, TenantId = tenantId, Name = name, Account = account, LastUsedUtc = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) });
        if (RecentTenants.Count > 12) RecentTenants.RemoveRange(12, RecentTenants.Count - 12);
    }

    public static string PinKey(BuildRequest request) => request.Kind switch
    {
        BuildSourceKind.WinGet => "winget:" + request.PackageId,
        BuildSourceKind.Chocolatey => "chocolatey:" + request.PackageId,
        BuildSourceKind.Auto => "app:" + Names.Key(request.AppName ?? request.KnownWinGetId ?? request.KnownEvergreenName),
        BuildSourceKind.Vendor => "app:" + Names.Key(request.AppName ?? request.KnownGitHubRepo ?? request.Download?.Url),
        _ => "file:" + Path.GetFileName(request.InstallerPath ?? string.Empty),
    };
}

public sealed record EnvironmentCheckItem(string Name, bool Ok, bool Required, string Detail);

/// <summary>What this machine needs to build, test and publish, checked in one place.</summary>
public static class EnvironmentCheck
{
    public static async Task<IReadOnlyList<EnvironmentCheckItem>> RunAsync(string outputPath, CancellationToken cancellationToken = default)
    {
        var items = new List<EnvironmentCheckItem>
        {
            new("Windows", OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763), true, Environment.OSVersion.VersionString),
            new("Administrator", PackageTester.IsAdministrator(), false, PackageTester.IsAdministrator() ? "Elevated: VM tests of system-context apps can run." : "Not elevated: building and publishing work; the VM test of system-context apps needs Run as administrator."),
            new("Windows PowerShell 5.1", File.Exists(WindowsPowerShell.Path), true, File.Exists(WindowsPowerShell.Path) ? WindowsPowerShell.Path : "Not found; the VM test and script signing need it."),
        };
        var winget = AppSearch.FindWinGet();
        items.Add(new("Evergreen (vendor sources)", EvergreenSource.IsInstalled(), false, EvergreenSource.IsInstalled()
            ? "Installed. The app library refreshes daily."
            : $"Not installed yet. It is downloaded from the PowerShell Gallery to {EvergreenSource.ModulePath} on the first look-up (needs www.powershellgallery.com)."));
        items.Add(new("winget (search)", winget is not null, false, winget ?? "Not installed: search uses Chocolatey only, or GitHub code search with a token. Install App Installer from the Microsoft Store."));
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var drive = new DriveInfo(root);
                items.Add(new("Free space", drive.AvailableFreeSpace > 5L << 30, false, $"{Text.Bytes(drive.AvailableFreeSpace)} free on {root}"));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            items.Add(new("Free space", false, false, ex.Message));
        }
        items.Add(new("Output folder", !Files.IsSyncedFolder(outputPath), false, Files.IsSyncedFolder(outputPath) ? "Synced by OneDrive or similar; a local folder is more reliable." : outputPath));

        var probes = new (string Name, string Uri)[]
        {
            ("GitHub API", "https://api.github.com/"),
            ("WinGet manifests", "https://raw.githubusercontent.com/"),
            ("Chocolatey", "https://community.chocolatey.org/api/v2/"),
            ("PowerShell Gallery (Evergreen)", "https://www.powershellgallery.com/api/v2/"),
            ("Microsoft sign-in", "https://login.microsoftonline.com/"),
            ("Microsoft Graph", "https://graph.microsoft.com/v1.0/"),
        };
        var results = await Task.WhenAll(probes.Select(p => Http.ProbeAsync(p.Uri, cancellationToken))).ConfigureAwait(false);
        for (var i = 0; i < probes.Length; i++) items.Add(new(probes[i].Name, results[i].Ok, false, results[i].Detail));
        return items;
    }
}
