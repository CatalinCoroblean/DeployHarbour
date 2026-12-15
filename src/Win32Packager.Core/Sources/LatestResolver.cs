using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;

namespace Win32Packager.Core.Sources;

/// <summary>One source's newest stable version of an app, ready to build.</summary>
public sealed record SourceCandidate(string Source, string? Version, BuildRequest Request, bool HashPublished, int Priority)
{
    public string Text => Version is null ? $"{Source} (version read from the file)" : $"{Source} {Version}";
}

public sealed class ResolveOutcome
{
    public required string AppName { get; init; }
    /// <summary>Best first: a catalogue link, then the highest version; on a tie, the source with the strongest integrity check.</summary>
    public List<SourceCandidate> Candidates { get; } = [];
    public List<string> Problems { get; } = [];
    public string? LatestVersion => Candidates.FirstOrDefault(c => c.Version is not null)?.Version;
    public string Compared => string.Join("; ", Candidates.Select(c => c.Text));
}

/// <summary>
/// Finds the newest stable version of an app across every source that has it: WinGet, the vendor itself (Evergreen),
/// the vendor's GitHub releases, Chocolatey and your catalogue. The build then tries the candidates in order and uses
/// the first that passes every check (hash, signature, pinned signer).
/// </summary>
public sealed class LatestResolver(string? gitHubToken, bool useVendorSources, IProgressLog? log = null)
{
    private readonly IProgressLog _log = log ?? NullLog.Instance;

    public async Task<ResolveOutcome> ResolveAsync(BuildRequest template, CancellationToken cancellationToken = default)
    {
        var name = (template.AppName ?? template.KnownWinGetId ?? template.KnownChocolateyId ?? template.KnownEvergreenName ?? template.KnownGitHubRepo ?? string.Empty).Trim();
        if (name.Length < 2) throw new PackagerException("Type the app name.");
        var outcome = new ResolveOutcome { AppName = name };
        var catalogue = Catalogue.Find(Catalogue.Load(), name, template.KnownWinGetId, template.KnownEvergreenName);

        // ---- 1. Which package is it in each source? --------------------------------------------------
        var wingetId = template.KnownWinGetId;
        var chocoId = template.KnownChocolateyId;
        var searchNames = new List<string?> { name, template.KnownEvergreenName };
        if (wingetId is null && chocoId is null && template.KnownEvergreenName is null && template.KnownGitHubRepo is null && catalogue is null)
        {
            _log.Progress($"Finding '{name}'");
            try
            {
                var found = await new AppSearch(gitHubToken, _log).SearchAsync(name, 50, cancellationToken).ConfigureAwait(false);
                outcome.Problems.AddRange(found.Problems);
                wingetId = AppSearch.SelectMatch(name, found.Matches.Where(m => m.Source == AppSource.WinGet), strict: true)?.Id;
                var choco = AppSearch.SelectMatch(name, found.Matches.Where(m => m.Source == AppSource.Chocolatey), strict: true);
                chocoId = choco?.Id;
                searchNames.AddRange(found.Matches.Where(m => m.Id == wingetId || m.Id == chocoId).Select(m => m.Name));
                if (wingetId is null && chocoId is null && !useVendorSources)
                    AppSearch.SelectBest(name, found.Matches); // throws with suggestions
                if (wingetId is null && WinGetRepository.LooksLikeId(name)) wingetId = name;
            }
            catch (PackagerException ex) when (useVendorSources)
            {
                outcome.Problems.Add(ex.Message);
            }
        }

        // ---- 2. Newest stable version in each source -------------------------------------------------
        WinGetResolved? winget = null;
        if (wingetId is not null)
        {
            try
            {
                winget = await new WinGetRepository(gitHubToken, _log).ResolveAsync(wingetId, null, template.Architecture, template.Scope, template.Locale, cancellationToken).ConfigureAwait(false);
                searchNames.Add(winget.PackageName);
                var request = Concrete(template, BuildSourceKind.WinGet, winget.Id);
                request.Version = winget.Version;
                outcome.Candidates.Add(new SourceCandidate("WinGet", winget.Version, request, HashPublished: true, Priority: 0));
            }
            catch (PackagerException ex) { outcome.Problems.Add("WinGet: " + ex.Message); }
        }

        var hints = winget is null ? null : new SourceHints(
            winget.PackageName, winget.Publisher, winget.ShortDescription, winget.PublisherUrl, winget.EffectiveType,
            winget.SilentSwitches, winget.CustomSwitches,
            winget.DisplayName is { Length: > 0 } arp ? Text.DisplayNamePattern(arp, winget.DisplayVersion ?? winget.Version) : null,
            winget.Scope);

        if (chocoId is not null)
        {
            try
            {
                var entry = await new ChocolateyRepository(_log).GetEntryAsync(chocoId, cancellationToken: cancellationToken).ConfigureAwait(false);
                searchNames.Add(entry.Title);
                var request = Concrete(template, BuildSourceKind.Chocolatey, entry.Id);
                request.Version = entry.Version;
                outcome.Candidates.Add(new SourceCandidate("Chocolatey", entry.Version, request, HashPublished: true, Priority: 5));
            }
            catch (PackagerException ex) { outcome.Problems.Add("Chocolatey: " + ex.Message); }
        }

        if (useVendorSources)
        {
            try
            {
                var evergreen = new EvergreenSource(gitHubToken, _log);
                var app = template.KnownEvergreenName is { } known ? new EvergreenApp(known, known, null) : await evergreen.FindAsync(searchNames, cancellationToken).ConfigureAwait(false);
                if (app is not null)
                {
                    var rows = await evergreen.GetRowsAsync(app.Name, cancellationToken).ConfigureAwait(false);
                    var download = EvergreenSource.Select(app.Name, rows, template.Architecture, template.Scope, template.Locale, out var reason);
                    if (download is null) outcome.Problems.Add(reason);
                    else
                    {
                        var (silent, properties) = EvergreenSource.SplitArguments(EvergreenSource.ManifestArguments(app.Name));
                        download = download with
                        {
                            Name = hints?.Name ?? (app.Application.Length > 0 ? app.Application : null),
                            Publisher = hints?.Publisher,
                            InformationUrl = app.Link ?? hints?.InformationUrl,
                            SilentArgs = download.FileName?.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) == true ? properties : silent,
                        };
                        outcome.Candidates.Add(Vendor(template, download, hints, hashedPriority: 1, unhashedPriority: 3));
                    }
                }
            }
            catch (PackagerException ex) { outcome.Problems.Add("Evergreen: " + ex.Message); }

            var repo = template.KnownGitHubRepo ?? catalogue?.GitHubRepo ?? GitHubReleases.RepoFromUrl(winget?.InstallerUrl);
            if (repo is not null)
            {
                try
                {
                    var download = await new GitHubReleases(gitHubToken, _log).LatestAsync(repo, template.Architecture, catalogue?.AssetPattern ?? template.AssetPattern, cancellationToken).ConfigureAwait(false);
                    if (download is null) outcome.Problems.Add($"GitHub {repo}: the latest release has no installer for {template.Architecture} Windows.");
                    else outcome.Candidates.Add(Vendor(template, download with { Name = hints?.Name, Publisher = hints?.Publisher }, hints, hashedPriority: 2, unhashedPriority: 4));
                }
                catch (PackagerException ex) { outcome.Problems.Add($"GitHub {repo}: {ex.Message}"); }
            }
        }

        if (catalogue?.Url is { Length: > 0 } link)
        {
            var download = new VendorDownload(link, null, null, "Download link", "url", link, Name: hints?.Name ?? catalogue.Name, Publisher: hints?.Publisher);
            var candidate = Vendor(template, download, hints, hashedPriority: -1, unhashedPriority: -1);
            candidate.Request.ExpectedPublisher = [.. catalogue.ExpectedPublisher];
            outcome.Candidates.Add(candidate);
        }
        if (catalogue is not null && template.ExpectedPublisher.Count == 0 && catalogue.ExpectedPublisher.Count > 0)
            foreach (var candidate in outcome.Candidates) candidate.Request.ExpectedPublisher = [.. catalogue.ExpectedPublisher];

        Order(outcome.Candidates);
        foreach (var candidate in outcome.Candidates) candidate.Request.Compared = outcome.Compared;
        if (outcome.Candidates.Count == 0)
        {
            var why = outcome.Problems.Count > 0 ? " " + string.Join(" ", outcome.Problems) : string.Empty;
            throw new PackagerException($"'{name}' was not found in WinGet, Chocolatey or the vendor sources.{why} Add it to the catalogue in Settings, or build from the vendor's installer file.");
        }
        _log.Info($"Newest stable version of {name}: {outcome.Compared}");
        return outcome;
    }

    /// <summary>Catalogue links first, then newest version; equal versions go to the source with the stronger integrity check.</summary>
    internal static void Order(List<SourceCandidate> candidates)
        => candidates.Sort((a, b) =>
        {
            if ((a.Priority < 0) != (b.Priority < 0)) return a.Priority < 0 ? -1 : 1;
            var va = Text.NormalizeVersion(a.Version) ?? new Version(0, 0);
            var vb = Text.NormalizeVersion(b.Version) ?? new Version(0, 0);
            var byVersion = vb.CompareTo(va);
            return byVersion != 0 ? byVersion : a.Priority.CompareTo(b.Priority);
        });

    private static BuildRequest Concrete(BuildRequest template, BuildSourceKind kind, string id)
    {
        var request = template.Clone();
        request.Kind = kind;
        request.PackageId = id;
        request.ExpectedPublisher = [.. template.ExpectedPublisher];
        request.AdditionalFiles = [.. template.AdditionalFiles];
        return request;
    }

    private static SourceCandidate Vendor(BuildRequest template, VendorDownload download, SourceHints? hints, int hashedPriority, int unhashedPriority)
    {
        var request = Concrete(template, BuildSourceKind.Vendor, download.SourceId ?? download.Url);
        request.Download = download;
        request.Hints = hints;
        var hashed = download.Sha256 is not null;
        var label = download.SourceType switch { "evergreen" => "Vendor (Evergreen)", "github" => "GitHub", _ => "Download link" };
        return new SourceCandidate(label, download.Version, request, hashed, hashed ? hashedPriority : unhashedPriority);
    }
}
