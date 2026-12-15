using System.Security.Cryptography;
using System.Text.Json;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Updating;

public sealed record AppRelease(string Tag, Version Version, bool IsPreview);

/// <summary>Parses only DeployHarbour release manifests. No credentials, downloads or writes.</summary>
public static class ReleaseManifest
{
    public const string Repository = "https://github.com/CatalinCoroblean/Win32Packager";
    public const string Executable = "DeployHarbour.exe";
    public const string Checksum = Executable + ".sha256";
    public const long MaxExecutableBytes = 300 * 1024 * 1024;

    public static AppRelease? Choose(string json, Version currentVersion, bool includePreviews)
    {
        using var results = JsonDocument.Parse(json);
        var candidates = new List<AppRelease>();
        foreach (var entry in results.RootElement.EnumerateArray())
        {
            if (entry.GetProperty("draft").GetBoolean()) continue;
            var preview = entry.GetProperty("prerelease").GetBoolean();
            if (preview && !includePreviews) continue;
            var tag = entry.GetProperty("tag_name").GetString();
            if (tag is null || tag.Length > 32 || !tag.StartsWith('v') ||
                !Version.TryParse(tag[1..], out var version) || version.Build < 0 ||
                version.Revision >= 0 || tag != $"v{version}" || version <= currentVersion) continue;
            var assets = entry.GetProperty("assets").EnumerateArray().ToList();
            if (!HasAsset(assets, Executable, MaxExecutableBytes) || !HasAsset(assets, Checksum, 1024)) continue;
            candidates.Add(new(tag, version, preview));
        }
        return candidates.OrderByDescending(c => c.Version).ThenBy(c => c.IsPreview).FirstOrDefault();
    }

    private static bool HasAsset(IEnumerable<JsonElement> assets, string name, long maximum)
        => assets.Count(asset => asset.GetProperty("name").GetString() == name &&
            asset.GetProperty("state").GetString() == "uploaded" &&
            asset.GetProperty("size").GetInt64() is > 0 && asset.GetProperty("size").GetInt64() <= maximum) == 1;

    public static string ParseChecksum(string checksum)
    {
        if (checksum.Length > 1024) throw new PackagerException("The release checksum was too large.");
        var fields = checksum.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2 || fields[1] != Executable || fields[0].Length != 64 || fields[0].Any(c => !Uri.IsHexDigit(c)))
            throw new PackagerException("The release did not include a valid checksum for DeployHarbour.exe.");
        return fields[0].ToUpperInvariant();
    }

    public static async Task VerifyAsync(string path, string checksum, CancellationToken cancellationToken = default)
    {
        await using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > MaxExecutableBytes) throw new PackagerException("The update executable has an unexpected size.");
        var actual = await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(checksum)))
            throw new PackagerException("The update did not match its SHA-256 checksum. Nothing was installed.");
    }
}
