using Win32Packager.Core.Common;

namespace Win32Packager.Core.Packaging;

/// <summary>
/// Another app this package needs on the device first, such as the .NET Desktop Runtime. It is built as its own
/// package (from WinGet), installed first by the VM test, and published as an Intune dependency that installs
/// automatically.
/// </summary>
public sealed class DependencyInfo
{
    public string Name { get; set; } = string.Empty;
    public string? WinGetId { get; set; }
    public string Architecture { get; set; } = "x64";
    public string? MinimumVersion { get; set; }
    /// <summary>Why it is needed: the WinGet manifest, or the runtimeconfig.json the VM test found.</summary>
    public string Reason { get; set; } = string.Empty;
    /// <summary>The library folder of the built dependency package; null until it is built.</summary>
    public string? PackageFolder { get; set; }

    public string Key => $"{WinGetId ?? Name}|{Architecture}".ToLowerInvariant();

    public string Label => MinimumVersion is { Length: > 0 } minimum ? $"{Name} ({minimum} or later)" : Name;
}

public static class Dependencies
{
    /// <summary>Adds a dependency, or raises the minimum version of the one already listed. Returns true when the list changed.</summary>
    public static bool Merge(List<DependencyInfo> list, DependencyInfo item)
    {
        var existing = list.FirstOrDefault(d => d.Key == item.Key);
        if (existing is null)
        {
            list.Add(item);
            return true;
        }
        if (Text.CompareVersions(item.MinimumVersion, existing.MinimumVersion) > 0)
        {
            existing.MinimumVersion = item.MinimumVersion;
            existing.Reason = item.Reason;
            // A build older than the new minimum no longer satisfies it.
            if (existing.PackageFolder is { } folder && TryLoad(folder) is { } built && Text.CompareVersions(built.DisplayVersion, item.MinimumVersion) < 0)
                existing.PackageFolder = null;
            return true;
        }
        return false;
    }

    /// <summary>The built package of a dependency: its recorded folder, or a folder of the same name beside the app (a moved library).</summary>
    public static PackageRecord? Resolve(PackageRecord owner, DependencyInfo dependency)
    {
        if (dependency.PackageFolder is not { Length: > 0 } folder) return null;
        if (TryLoad(folder) is { } record) return record;
        var root = Path.GetDirectoryName(owner.Folder);
        return root is null ? null : TryLoad(Path.Combine(root, Path.GetFileName(folder.TrimEnd('\\', '/'))));
    }

    /// <summary>The newest library build that satisfies a dependency: same WinGet ID and architecture, at least the minimum version.</summary>
    public static PackageRecord? FindInLibrary(IEnumerable<PackageRecord> records, DependencyInfo dependency)
        => records
            .Where(r => dependency.WinGetId is not null && string.Equals(r.Source.WingetId, dependency.WinGetId, StringComparison.OrdinalIgnoreCase))
            .Where(r => string.Equals(r.Architecture, dependency.Architecture, StringComparison.OrdinalIgnoreCase))
            .Where(r => dependency.MinimumVersion is null || Text.CompareVersions(r.DisplayVersion, dependency.MinimumVersion) >= 0)
            .OrderByDescending(r => Text.NormalizeVersion(r.DisplayVersion) ?? new Version(0, 0))
            .FirstOrDefault();

    /// <summary>Dependencies that have no built package yet.</summary>
    public static IReadOnlyList<DependencyInfo> Unbuilt(PackageRecord record)
        => record.DependsOn.Where(d => Resolve(record, d) is null).ToList();

    private static PackageRecord? TryLoad(string folder)
    {
        try { return File.Exists(Path.Combine(folder, PackageRecord.FileName)) ? PackageRecord.Load(folder) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or PackagerException) { return null; }
    }
}
