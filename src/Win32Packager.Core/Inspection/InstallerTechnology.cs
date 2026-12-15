using System.Text;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Inspection;

/// <summary>Switches for one installer technology. Supported = proven switches used without asking; otherwise Suggest* are offered and the VM test confirms them.</summary>
public sealed record TechnologyDefaults(
    bool Supported,
    string? Install = null,
    string? Uninstall = null,
    string? SuggestInstall = null,
    string? SuggestUninstall = null,
    string? Note = null);

public static class InstallerTechnology
{
    public const string Msi = "msi";
    public const string Msix = "msix";
    public const string Burn = "burn";
    public const string Inno = "inno";
    public const string Nullsoft = "nullsoft";
    public const string InstallShield = "installshield";
    public const string AdvancedInstaller = "advancedinstaller";
    public const string SetupFactory = "setupfactory";
    public const string InstallAware = "installaware";
    public const string Wise = "wise";
    public const string Exe = "exe";

    public static readonly IReadOnlyDictionary<string, TechnologyDefaults> Defaults = new Dictionary<string, TechnologyDefaults>(StringComparer.OrdinalIgnoreCase)
    {
        [Msi] = new(true, "/qn /norestart", "/qn /norestart"),
        [Burn] = new(true, "/quiet /norestart", "/uninstall /quiet /norestart"),
        [Inno] = new(true, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"),
        [Nullsoft] = new(true, "/S", "/S"),
        [InstallShield] = new(false, SuggestInstall: "/s /v\"/qn /norestart\"", SuggestUninstall: "/s",
            Note: "InstallShield: the suggested switches suit Basic MSI and InstallScript MSI projects. A pure InstallScript project needs a recorded response file (setup.exe /r)."),
        [AdvancedInstaller] = new(false, SuggestInstall: "/exenoui /qn /norestart", SuggestUninstall: "/qn",
            Note: "Advanced Installer: the suggested switches suit its EXE bootstrapper. The uninstall normally runs through the MSI entry it registers."),
        [SetupFactory] = new(false, SuggestInstall: "/S", SuggestUninstall: "/S", Note: "Setup Factory: /S is its silent switch."),
        [InstallAware] = new(false, SuggestInstall: "/s", SuggestUninstall: "/s", Note: "InstallAware: /s is its silent switch."),
        [Wise] = new(false, SuggestInstall: "/s", SuggestUninstall: "/s", Note: "Wise: /s is its silent switch."),
        [Exe] = new(false, SuggestInstall: "/S", SuggestUninstall: "/S",
            Note: "Installer type not recognised. /S is the most common silent switch; check the vendor documentation and confirm with the VM test."),
        [Msix] = new(false, Note: "MSIX/APPX packages should be added to Intune as a Line-of-business app, not wrapped as Win32."),
    };

    public static TechnologyDefaults For(string technology)
        => Defaults.TryGetValue(technology, out var value) ? value : Defaults[Exe];

    private static readonly (string Technology, string[] Ascii, string[] Utf16)[] Markers =
    [
        (Burn, [".wixburn"], []),
        (Inno, ["Inno Setup Setup Data", "Inno Setup"], ["Inno Setup"]),
        (Nullsoft, ["Nullsoft.NSIS.exehead", "NullsoftInst"], ["Nullsoft Install System"]),
        (InstallShield, ["InstallShield"], ["InstallShield"]),
        (AdvancedInstaller, ["Advanced Installer"], ["Advanced Installer"]),
        (InstallAware, ["InstallAware"], ["InstallAware"]),
        (SetupFactory, ["Setup Factory"], ["Setup Factory"]),
        (Wise, ["Wise Installation"], ["Wise Installation"]),
    ];

    /// <summary>
    /// Identifies the setup technology. Markers live in the PE headers, the embedded manifest or version
    /// resources of the setup stub, all near the start of the file, so only the first 8 MB is read.
    /// </summary>
    public static string Detect(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        switch (extension)
        {
            case ".msi": return Msi;
            case ".msix" or ".appx" or ".msixbundle" or ".appxbundle": return Msix;
            case ".exe": break;
            default: throw new PackagerException($"Unsupported installer type '{extension}'. Supported: .msi, .exe.");
        }

        byte[] buffer;
        int read;
        using (var stream = Files.OpenReadShared(path))
        {
            buffer = new byte[(int)Math.Min(stream.Length, 8L * 1024 * 1024)];
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }
        return DetectFromBytes(buffer.AsSpan(0, read));
    }

    internal static string DetectFromBytes(ReadOnlySpan<byte> content)
    {
        foreach (var (technology, ascii, utf16) in Markers)
        {
            foreach (var marker in ascii)
            {
                if (content.IndexOf(Encoding.Latin1.GetBytes(marker)) >= 0) return technology;
            }
            foreach (var marker in utf16)
            {
                if (content.IndexOf(Encoding.Unicode.GetBytes(marker)) >= 0) return technology;
            }
        }
        return Exe;
    }

    /// <summary>Installers whose standard silent switch does not give a machine-wide install. Applied only when no install arguments were given.</summary>
    public static readonly IReadOnlyList<(string NamePattern, string Technology, string PresentPattern, string Add, string Note)> Quirks =
    [
        ("^FileZilla(?! Server)", Nullsoft, "(?i)/user=", "/user=all", "FileZilla: added /user=all so it installs for all users."),
    ];
}
