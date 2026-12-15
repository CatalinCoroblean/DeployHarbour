using System.Text.Json;
using System.Text.Json.Serialization;
using Win32Packager.Core.Common;
using Win32Packager.Core.Inspection;

namespace Win32Packager.Core.Packaging;

/// <summary>
/// App.json: everything about one build. The schema is the one the PowerShell version wrote (schemaVersion 1),
/// so packages built by 2.x appear in the library and can be tested, published and updated by 3.x.
/// Unknown properties are kept on save.
/// </summary>
public sealed class PackageRecord
{
    public const string FileName = "App.json";

    public int SchemaVersion { get; set; } = 1;
    public string DisplayName { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string DisplayVersion { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? InformationUrl { get; set; }
    public string IntuneWinFile { get; set; } = string.Empty;
    public string SetupFile { get; set; } = string.Empty;
    public string InstallCommandLine { get; set; } = string.Empty;
    public string UninstallCommandLine { get; set; } = string.Empty;
    public string? InstallArguments { get; set; }
    public string? UninstallArguments { get; set; }
    /// <summary>"system" or "user".</summary>
    public string InstallContext { get; set; } = "system";
    public string RestartBehavior { get; set; } = "basedOnReturnCode";
    public int MaxRunTimeInMinutes { get; set; } = 60;
    public List<ReturnCodeEntry> ReturnCodes { get; set; } = [];
    public string Architecture { get; set; } = "x64";
    public DetectionInfo Detection { get; set; } = new();
    public bool UninstallVerified { get; set; }
    public bool ScriptsSigned { get; set; }
    public string? LogoFile { get; set; }
    public SourceInfo Source { get; set; } = new();
    public BuildInfo Build { get; set; } = new();
    public ValidationInfo? Validation { get; set; }
    public BuildParameters BuildParameters { get; set; } = new();
    /// <summary>Apps that must be on the device first; each is built as its own package and published as an Intune dependency.</summary>
    public List<DependencyInfo> DependsOn { get; set; } = [];
    public PublishInfo? Publish { get; set; }
    public List<PublishInfo> Publications { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore]
    public string Folder { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsValidated => Validation?.Passed == true;

    [JsonIgnore]
    public string IntuneWinPath => Path.Combine(Folder, IntuneWinFile);

    [JsonIgnore]
    public IEnumerable<PublishInfo> AllPublications
        => Publications.Count > 0 ? Publications : Publish is null ? [] : [Publish];

    public static PackageRecord Load(string folder)
    {
        var path = Path.Combine(folder, FileName);
        var record = Files.LoadJson<PackageRecord>(path) ?? throw new PackagerException($"{path} is empty or not valid JSON.");
        record.Folder = Path.GetFullPath(folder);
        record.Repair();
        return record;
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(Folder)) throw new InvalidOperationException("Folder is not set.");
        Files.SaveJsonAtomic(Path.Combine(Folder, FileName), this);
    }

    /// <summary>
    /// Versions 2.0 to 2.3.1 wrote "NoAutoIcon" as the application name. Recovered from, in order: the build
    /// parameters, the 'Application :' header of the generated scripts, the MSI ProductName. Returns true when changed.
    /// </summary>
    public bool Repair()
    {
        if (!string.Equals(DisplayName, "NoAutoIcon", StringComparison.Ordinal)) return false;
        var recovered = BuildParameters.DisplayName;
        if (string.IsNullOrWhiteSpace(recovered) || recovered == "NoAutoIcon")
        {
            foreach (var script in new[] { Path.Combine(Folder, "Source", "install.ps1"), Path.Combine(Folder, "Detection.ps1") })
            {
                if (!File.Exists(script)) continue;
                foreach (var line in File.ReadLines(script).Take(10))
                {
                    var index = line.IndexOf("Application :", StringComparison.Ordinal);
                    if (index < 0) continue;
                    var value = line[(index + "Application :".Length)..].Trim().Replace("# >", "#>", StringComparison.Ordinal);
                    if (value.Length > 0 && value != "NoAutoIcon") { recovered = value; break; }
                }
                if (!string.IsNullOrWhiteSpace(recovered) && recovered != "NoAutoIcon") break;
            }
        }
        if ((string.IsNullOrWhiteSpace(recovered) || recovered == "NoAutoIcon") && Source.Msi?.ProductName is { Length: > 0 } productName)
            recovered = productName;
        if (string.IsNullOrWhiteSpace(recovered) || recovered == "NoAutoIcon") return false;
        DisplayName = recovered;
        return true;
    }

    public string ReturnCodeType(int code)
        => ReturnCodes.FirstOrDefault(r => r.ReturnCode == code)?.Type ?? "failed";
}

public sealed record ReturnCodeEntry(int ReturnCode, string Type)
{
    /// <summary>The standard Windows Installer codes Intune's own templates use.</summary>
    public static IReadOnlyList<ReturnCodeEntry> Standard { get; } =
    [
        new(0, "success"),
        new(1707, "success"),
        new(3010, "softReboot"),
        new(1641, "hardReboot"),
        new(1618, "retry"),
    ];
}

public sealed class DetectionInfo
{
    /// <summary>"msiProductCode" or "script".</summary>
    public string Type { get; set; } = "script";
    /// <summary>"Confirmed", "Manifest" or "Guessed". A guessed rule is never published.</summary>
    public string Status { get; set; } = "Guessed";
    public string? ProductCode { get; set; }
    public string? ProductVersion { get; set; }
    public string? ScriptFile { get; set; }
    public string? DisplayNamePattern { get; set; }
    public string? MinimumVersion { get; set; }
    public string? Source { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class SourceInfo
{
    /// <summary>"local", "winget" or "chocolatey".</summary>
    public string Type { get; set; } = "local";
    public string? FileName { get; set; }
    public string? Sha256 { get; set; }
    public string? Technology { get; set; }
    public SignatureInfo? Signature { get; set; }
    public bool PublisherPinned { get; set; }
    public MsiInfo? Msi { get; set; }
    public string? OriginalPath { get; set; }
    public string? WingetId { get; set; }
    public string? WingetVersion { get; set; }
    public string? Url { get; set; }
    public string? ManifestUrl { get; set; }
    public bool? ManifestSha256Verified { get; set; }
    public string? ChocolateyId { get; set; }
    public string? ChocolateyVersion { get; set; }
    public string? PackageUrl { get; set; }
    public string? Integrity { get; set; }
    public List<string>? Dependencies { get; set; }
    public string? MinimumOSVersion { get; set; }
    /// <summary>The app as the user named it; update checks compare every source under this name.</summary>
    public string? AppName { get; set; }
    /// <summary>What each source offered when this build was made, for example "Vendor (Evergreen) 24.09; WinGet 24.08".</summary>
    public string? Compared { get; set; }
    public string? VendorOrigin { get; set; }
    public string? EvergreenName { get; set; }
    public string? GitHubRepo { get; set; }
    public string? VendorVersion { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class BuildInfo
{
    public string Tool { get; set; } = AppInfo.Name;
    public string ToolVersion { get; set; } = AppInfo.Version;
    public string BuiltAtUtc { get; set; } = string.Empty;
    public string? BuiltBy { get; set; }
    public string? BuiltOn { get; set; }
    public string IntuneWinSha256 { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class ValidationInfo
{
    public bool Passed { get; set; }
    public string? Machine { get; set; }
    public string? Os { get; set; }
    public string? Account { get; set; }
    public string? TestedAtUtc { get; set; }
    public List<TestStep> Steps { get; set; } = [];
}

public sealed class TestStep
{
    public string Step { get; set; } = string.Empty;
    public int? ExitCode { get; set; }
    public string Result { get; set; } = string.Empty;
    public int Seconds { get; set; }
}

/// <summary>The choices a build was made with, so an update rebuilds the newer version the same way. PascalCase keys, as 2.x wrote them.</summary>
public sealed class BuildParameters
{
    [JsonPropertyName("Architecture")] public string? Architecture { get; set; }
    [JsonPropertyName("Scope")] public string? Scope { get; set; }
    [JsonPropertyName("Locale")] public string? Locale { get; set; }
    [JsonPropertyName("DisplayName")] public string? DisplayName { get; set; }
    [JsonPropertyName("Publisher")] public string? Publisher { get; set; }
    [JsonPropertyName("Description")] public string? Description { get; set; }
    [JsonPropertyName("InstallArgs")] public string? InstallArgs { get; set; }
    [JsonPropertyName("UninstallArgs")] public string? UninstallArgs { get; set; }
    [JsonPropertyName("DetectionDisplayName")] public string? DetectionDisplayName { get; set; }
    [JsonPropertyName("AllowUnsigned")] public bool? AllowUnsigned { get; set; }
    [JsonPropertyName("NoAutoIcon")] public bool? NoAutoIcon { get; set; }
    [JsonPropertyName("ExpectedPublisher")] public List<string>? ExpectedPublisher { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class PublishInfo
{
    public string AppId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public string? TenantName { get; set; }
    public string? Account { get; set; }
    public string PublishedAtUtc { get; set; } = string.Empty;
    public string? Assignments { get; set; }
    public string? SupersededAppId { get; set; }
    public string? SupersededVersion { get; set; }
    public string? SupersedenceType { get; set; }
    public List<string> Warnings { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}
