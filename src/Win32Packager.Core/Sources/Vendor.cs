namespace Win32Packager.Core.Sources;

/// <summary>A download straight from a vendor (through Evergreen, GitHub Releases or a catalogue link).</summary>
public sealed record VendorDownload(
    string Url,
    string? Version,
    string? Sha256,
    string Origin,
    string SourceType,
    string? SourceId,
    string? FileName = null,
    string? Architecture = null,
    string? SilentArgs = null,
    string? Name = null,
    string? Publisher = null,
    string? InformationUrl = null)
{
    /// <summary>The version is read from the downloaded file (a fixed "latest" link has no version until it is downloaded).</summary>
    public bool VersionFromFile => string.IsNullOrWhiteSpace(Version);
}

/// <summary>
/// What WinGet's manifest says about an app, carried over when another source has a newer version of the same app:
/// names, switches and the Apps and Features name rarely change between versions.
/// </summary>
public sealed record SourceHints(
    string? Name = null,
    string? Publisher = null,
    string? Description = null,
    string? InformationUrl = null,
    string? Technology = null,
    string? SilentSwitches = null,
    string? CustomSwitches = null,
    string? ArpPattern = null,
    string? Scope = null);

public static class Names
{
    /// <summary>Letters and digits only, lower case: '7-Zip' = '7zip', 'Notepad++' = 'notepad'.</summary>
    public static string Key(string? value)
        => new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static string Architecture(string? value)
    {
        var v = (value ?? string.Empty).ToLowerInvariant();
        if (v.Contains("arm64", StringComparison.Ordinal) || v.Contains("aarch64", StringComparison.Ordinal)) return "arm64";
        if (v.Contains("x64", StringComparison.Ordinal) || v.Contains("amd64", StringComparison.Ordinal) || v.Contains("x86_64", StringComparison.Ordinal)
            || v.Contains("win64", StringComparison.Ordinal) || v.Contains("64-bit", StringComparison.Ordinal) || v.Contains("64bit", StringComparison.Ordinal)) return "x64";
        if (v.Contains("x86", StringComparison.Ordinal) || v.Contains("win32", StringComparison.Ordinal) || v.Contains("32-bit", StringComparison.Ordinal)
            || v.Contains("32bit", StringComparison.Ordinal) || v.Contains("i386", StringComparison.Ordinal) || v.Contains("i686", StringComparison.Ordinal) || v == "x32") return "x86";
        return "neutral";
    }

    /// <summary>How well an installer architecture suits the wanted one: higher is better, below zero cannot run.</summary>
    public static int ArchitectureScore(string installer, string wanted) => (wanted, installer) switch
    {
        _ when installer == wanted => 100,
        (_, "neutral") => 80,
        ("x64", "x86") => 40,
        ("arm64", "x64") => 50,
        ("arm64", "x86") => 30,
        _ => -1,
    };
}
