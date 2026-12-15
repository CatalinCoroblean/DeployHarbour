using Win32Packager.Core.Common;

namespace Win32Packager.Core.Sources;

/// <summary>
/// Your own list of vendor sources, for apps the public sources do not have (or have late): a GitHub repository,
/// or a fixed HTTPS link that always serves the newest installer. A link has no published hash, so its entry
/// must name the signer; the build stops if the download is signed by anyone else.
/// </summary>
public sealed class CatalogueEntry
{
    public string Name { get; set; } = string.Empty;
    public string? GitHubRepo { get; set; }
    public string? Url { get; set; }
    /// <summary>Regular expression for the release file name, when a GitHub release has several installers.</summary>
    public string? AssetPattern { get; set; }
    public List<string> ExpectedPublisher { get; set; } = [];

    public string SourceText => GitHubRepo is { Length: > 0 } repo ? "GitHub " + repo : Url ?? string.Empty;
    public string SignerText => ExpectedPublisher.Count == 0 ? "any valid signer" : string.Join(", ", ExpectedPublisher);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new PackagerException("Give the app a name.");
        var hasRepo = !string.IsNullOrWhiteSpace(GitHubRepo);
        var hasUrl = !string.IsNullOrWhiteSpace(Url);
        if (hasRepo == hasUrl) throw new PackagerException("Give either a GitHub repository (owner/name) or a download link, not both.");
        if (hasRepo && !GitHubReleases.IsRepo(GitHubRepo)) throw new PackagerException($"'{GitHubRepo}' is not a GitHub repository (owner/name).");
        if (hasUrl && (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            throw new PackagerException("The download link must be an HTTPS address.");
        if (hasUrl && ExpectedPublisher.Count == 0)
            throw new PackagerException("A download link has no published hash, so it needs the signer's name (as shown in the installer's digital signature).");
        if (!string.IsNullOrWhiteSpace(AssetPattern))
        {
            try { _ = new System.Text.RegularExpressions.Regex(AssetPattern); }
            catch (ArgumentException ex) { throw new PackagerException($"The file pattern is not a valid regular expression: {ex.Message}"); }
        }
    }
}

public static class Catalogue
{
    public static string Path => System.IO.Path.Combine(AppPaths.DataRoot, "catalogue.json");

    public static List<CatalogueEntry> Load()
    {
        try { return Files.LoadJson<List<CatalogueEntry>>(Path) ?? []; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    public static void Save(IEnumerable<CatalogueEntry> entries) => Files.SaveJsonAtomic(Path, entries.ToList());

    public static CatalogueEntry? Find(IEnumerable<CatalogueEntry> entries, params string?[] names)
    {
        var keys = names.Select(Names.Key).Where(k => k.Length > 0).ToList();
        return entries.FirstOrDefault(e => keys.Contains(Names.Key(e.Name)));
    }
}
