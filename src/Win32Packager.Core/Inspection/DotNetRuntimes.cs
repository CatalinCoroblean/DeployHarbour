using System.Text.Json;
using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;

namespace Win32Packager.Core.Inspection;

/// <summary>A shared .NET runtime an installed app needs, read from its *.runtimeconfig.json.</summary>
public sealed record DotNetRequirement(string Framework, Version Version, string Architecture, string File)
{
    public string Major => Version.Major.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The WinGet package that installs this runtime.</summary>
    public string WinGetId => Framework switch
    {
        DotNetRuntimes.WindowsDesktop => $"Microsoft.DotNet.DesktopRuntime.{Major}",
        DotNetRuntimes.AspNetCore => $"Microsoft.DotNet.AspNetCore.{Major}",
        _ => $"Microsoft.DotNet.Runtime.{Major}",
    };

    public string DisplayName => Framework switch
    {
        DotNetRuntimes.WindowsDesktop => $".NET Desktop Runtime {Major}",
        DotNetRuntimes.AspNetCore => $"ASP.NET Core Runtime {Major}",
        _ => $".NET Runtime {Major}",
    };

    public DependencyInfo ToDependency() => new()
    {
        Name = $"{DisplayName} ({Architecture})",
        WinGetId = WinGetId,
        Architecture = Architecture,
        MinimumVersion = Version.ToString(),
        Reason = $"{Framework} {Version} is required by {Path.GetFileName(File)}",
    };
}

/// <summary>
/// Framework-dependent .NET apps (5 and later) ship a *.runtimeconfig.json that names the shared runtimes they need.
/// When that runtime is missing the app does not start: Windows shows "You must install or update .NET to run this
/// application." This finds those requirements in the folders an installer created, and checks them against the
/// runtimes installed on this machine.
/// </summary>
public static class DotNetRuntimes
{
    public const string NetCore = "Microsoft.NETCore.App";
    public const string WindowsDesktop = "Microsoft.WindowsDesktop.App";
    public const string AspNetCore = "Microsoft.AspNetCore.App";

    /// <summary>Reads the shared frameworks from one runtimeconfig.json. Self-contained apps (includedFrameworks) need none.</summary>
    public static IReadOnlyList<(string Framework, Version Version)> ReadRuntimeConfig(string json)
    {
        var result = new List<(string, Version)>();
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!document.RootElement.TryGetProperty("runtimeOptions", out var options) || options.ValueKind != JsonValueKind.Object) return result;
        if (options.TryGetProperty("framework", out var single) && single.ValueKind == JsonValueKind.Object) Add(single);
        if (options.TryGetProperty("frameworks", out var many) && many.ValueKind == JsonValueKind.Array)
            foreach (var item in many.EnumerateArray()) if (item.ValueKind == JsonValueKind.Object) Add(item);
        return result;

        void Add(JsonElement framework)
        {
            var name = framework.TryGetProperty("name", out var n) ? n.GetString() : null;
            var version = framework.TryGetProperty("version", out var v) ? Text.NormalizeVersion(v.GetString()) : null;
            if (!string.IsNullOrWhiteSpace(name) && version is not null) result.Add((name, version));
        }
    }

    /// <summary>
    /// Every shared runtime needed by the apps under these folders, one per framework, major version and architecture
    /// (the highest version asked for). Stops after <paramref name="maxFiles"/> files so a huge folder cannot stall a test.
    /// </summary>
    public static IReadOnlyList<DotNetRequirement> Scan(IEnumerable<string> folders, int maxFiles = 50_000)
    {
        var found = new Dictionary<string, DotNetRequirement>(StringComparer.OrdinalIgnoreCase);
        var seen = 0;
        foreach (var folder in folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*.runtimeconfig.json", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                if (++seen > maxFiles) return [.. found.Values];
                IReadOnlyList<(string Framework, Version Version)> frameworks;
                try { frameworks = ReadRuntimeConfig(File.ReadAllText(file)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }
                if (frameworks.Count == 0) continue;
                var architecture = ArchitectureOf(file);
                foreach (var (framework, version) in frameworks)
                {
                    var key = $"{framework}|{version.Major}|{architecture}";
                    if (!found.TryGetValue(key, out var existing) || version > existing.Version)
                        found[key] = new DotNetRequirement(framework, version, architecture, file);
                }
            }
        }
        return [.. found.Values];
    }

    /// <summary>
    /// The architecture of the app that owns a runtimeconfig.json: its apphost (Name.exe) when there is one, else its
    /// Name.dll. A portable (AnyCPU) dll runs in the 64-bit runtime on 64-bit Windows.
    /// </summary>
    internal static string ArchitectureOf(string runtimeConfigPath)
    {
        var stem = runtimeConfigPath[..^".runtimeconfig.json".Length];
        foreach (var candidate in new[] { stem + ".exe", stem + ".dll" })
        {
            var machine = PeMachine(candidate);
            if (machine is not null) return machine;
        }
        return "x64";
    }

    /// <summary>The machine type in a PE header: x86, x64 or arm64; null when the file is missing or not a PE file.</summary>
    internal static string? PeMachine(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D) return null;
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset > stream.Length - 6) return null;
            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) return null;
            return reader.ReadUInt16() switch
            {
                0x8664 => "x64",
                0xAA64 => "arm64",
                // An IL-only (AnyCPU) assembly is marked x86 too; its apphost .exe, checked first, says what really runs.
                0x014C => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "x64" : "x86",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException) { return null; }
    }

    /// <summary>
    /// True when this machine has the runtime: the same major version, at least the version asked for (the default
    /// roll-forward rule), in the dotnet folder for that architecture.
    /// </summary>
    public static bool IsInstalled(DotNetRequirement requirement, string? programFiles = null, string? programFilesX86 = null)
    {
        programFiles ??= Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        programFilesX86 ??= Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var root = requirement.Architecture switch
        {
            "x86" => Path.Combine(programFilesX86, "dotnet"),
            "arm64" when !string.IsNullOrEmpty(programFiles) => Path.Combine(programFiles, "dotnet"),
            _ => Path.Combine(programFiles, "dotnet"),
        };
        var shared = Path.Combine(root, "shared", requirement.Framework);
        if (!Directory.Exists(shared)) return false;
        return Directory.EnumerateDirectories(shared)
            .Select(d => Text.NormalizeVersion(Path.GetFileName(d)))
            .Any(v => v is not null && v.Major == requirement.Version.Major && v >= requirement.Version);
    }

    /// <summary>Shared folders that other software writes to all the time: only new folders directly under them count.</summary>
    private static readonly HashSet<string> Noisy = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Common Files", "dotnet", "WindowsApps", "ModifiableWindowsApps", "Windows Defender",
        "Windows Defender Advanced Threat Protection", "Windows NT", "Internet Explorer", "Microsoft Update Health Tools",
    };

    /// <summary>
    /// The folders an installer created or changed since <paramref name="sinceUtc"/>: up to 2 levels under Program Files,
    /// Program Files (x86) and the user's local Programs folder, plus any InstallLocation it registered.
    /// </summary>
    public static IReadOnlyList<string> ChangedFolders(DateTime sinceUtc, IEnumerable<string?> installLocations)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        }.Where(r => !string.IsNullOrEmpty(r) && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var root in roots)
        {
            foreach (var level1 in SafeDirectories(root))
            {
                var noisy = Noisy.Contains(Path.GetFileName(level1));
                if (!noisy && Changed(level1, sinceUtc, createdOnly: false)) { result.Add(level1); continue; }
                // A vendor folder that already existed (Program Files\Vendor) with a new product folder under it.
                result.AddRange(SafeDirectories(level1).Where(level2 => Changed(level2, sinceUtc, createdOnly: noisy)));
            }
        }
        foreach (var location in installLocations)
        {
            if (string.IsNullOrWhiteSpace(location)) continue;
            var trimmed = location.Trim().Trim('"');
            if (Directory.Exists(trimmed) && !result.Any(r => trimmed.StartsWith(r, StringComparison.OrdinalIgnoreCase))) result.Add(trimmed);
        }
        return result;
    }

    private static IEnumerable<string> SafeDirectories(string folder)
    {
        try { return Directory.GetDirectories(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool Changed(string folder, DateTime sinceUtc, bool createdOnly)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            return info.CreationTimeUtc >= sinceUtc || (!createdOnly && info.LastWriteTimeUtc >= sinceUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
