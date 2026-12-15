using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Win32Packager.Core.Common;
using Win32Packager.Core.Net;

namespace Win32Packager.Core.Sources;

/// <summary>
/// The newest release of a vendor's own GitHub repository. The "latest release" endpoint excludes drafts and
/// pre-releases, and GitHub publishes a SHA-256 digest for every release file, which the download is checked against.
/// </summary>
public sealed partial class GitHubReleases(string? gitHubToken = null, IProgressLog? log = null)
{
    private readonly IProgressLog _log = log ?? NullLog.Instance;

    /// <summary>owner/repo from a release download link (WinGet often points at GitHub releases), or null.</summary>
    public static string? RepoFromUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var match = ReleaseUrl().Match(url);
        return match.Success ? $"{match.Groups[1].Value}/{match.Groups[2].Value}" : null;
    }

    public static bool IsRepo(string? value) => value is not null && RepoShape().IsMatch(value.Trim());

    public async Task<VendorDownload?> LatestAsync(string repo, string architecture, string? assetPattern = null, CancellationToken cancellationToken = default)
    {
        repo = repo.Trim().Trim('/');
        if (!IsRepo(repo)) throw new PackagerException($"'{repo}' is not a GitHub repository (owner/name).");
        var headers = new Dictionary<string, string> { ["Accept"] = "application/vnd.github+json" };
        if (!string.IsNullOrWhiteSpace(gitHubToken)) headers["Authorization"] = "Bearer " + gitHubToken.Trim();
        string? json;
        try
        {
            json = await Http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest", _log, headers, allowNotFound: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            throw new PackagerException("GitHub refused the request, most likely the rate limit of 60 requests an hour without a token. Add a GitHub token in Settings.", ex);
        }
        if (json is null) return null;
        return Select(repo, JsonNode.Parse(json) as JsonObject ?? new JsonObject(), architecture, assetPattern);
    }

    /// <summary>The installer file of a release for the architecture: MSI before EXE, never portable or debug builds.</summary>
    internal static VendorDownload? Select(string repo, JsonObject release, string architecture, string? assetPattern)
    {
        if (release["draft"]?.GetValue<bool>() == true || release["prerelease"]?.GetValue<bool>() == true) return null;
        var tag = release["tag_name"]?.GetValue<string>() ?? string.Empty;
        var versionMatch = VersionInTag().Match(tag);
        if (!versionMatch.Success) versionMatch = VersionInTag().Match(release["name"]?.GetValue<string>() ?? string.Empty);
        if (!versionMatch.Success) return null;
        Regex? pattern = string.IsNullOrWhiteSpace(assetPattern) ? null : new Regex(assetPattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

        (JsonObject Asset, int Score)? best = null;
        foreach (var asset in (release["assets"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = asset["name"]?.GetValue<string>() ?? string.Empty;
            var url = asset["browser_download_url"]?.GetValue<string>() ?? string.Empty;
            var lower = name.ToLowerInvariant();
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            if (!lower.EndsWith(".msi", StringComparison.Ordinal) && !lower.EndsWith(".exe", StringComparison.Ordinal)) continue;
            if (pattern is not null && !pattern.IsMatch(name)) continue;
            if (pattern is null && NotAnInstaller().IsMatch(lower)) continue;
            var archScore = Names.ArchitectureScore(Names.Architecture(lower), architecture);
            if (archScore < 0) continue;
            var score = archScore * 10 + (lower.EndsWith(".msi", StringComparison.Ordinal) ? 20 : 10) + (InstallerWord().IsMatch(lower) ? 5 : 0);
            if (best is null || score > best.Value.Score) best = (asset, score);
        }
        if (best is null) return null;
        var chosen = best.Value.Asset;
        var digest = chosen["digest"]?.GetValue<string>();
        string? sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToUpperInvariant() : null;
        var fileName = chosen["name"]!.GetValue<string>();
        return new VendorDownload(chosen["browser_download_url"]!.GetValue<string>(), versionMatch.Groups[1].Value, sha, $"GitHub {repo}", "github", repo,
            FileName: fileName, Architecture: Names.Architecture(fileName.ToLowerInvariant()),
            InformationUrl: release["html_url"]?.GetValue<string>());
    }

    [GeneratedRegex(@"^https://github\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/releases/download/", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseUrl();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoShape();

    [GeneratedRegex(@"(\d+(?:\.\d+){1,3})")]
    private static partial Regex VersionInTag();

    [GeneratedRegex(@"portable|debug|symbols|pdb|unsigned|nightly|beta|preview|-rc|\brc\d|uninstall|update(r)?\.exe$|helper|plugin")]
    private static partial Regex NotAnInstaller();

    [GeneratedRegex(@"setup|install")]
    private static partial Regex InstallerWord();
}
