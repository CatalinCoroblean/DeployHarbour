using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Win32Packager.Core.Common;
using Win32Packager.Core.Net;
using Win32Packager.Core.Packaging;

namespace Win32Packager.Core.Sources;

/// <summary>One installer chosen from a WinGet manifest, with everything the build needs.</summary>
public sealed class WinGetResolved
{
    public required string Id { get; init; }
    public required string Version { get; init; }
    public string? PackageName { get; init; }
    public string? Publisher { get; init; }
    public string? ShortDescription { get; init; }
    public string? PublisherUrl { get; init; }
    public required string InstallerUrl { get; init; }
    public required string InstallerSha256 { get; init; }
    public required string InstallerType { get; init; }
    public string? NestedInstallerType { get; init; }
    public string? NestedInstallerPath { get; init; }
    public string? ElevationRequirement { get; init; }
    public IReadOnlyList<ReturnCodeEntry> ReturnCodes { get; init; } = [];
    public IReadOnlyList<string> Dependencies { get; init; } = [];
    /// <summary>The PackageDependencies of the chosen installer: WinGet ID and minimum version.</summary>
    public IReadOnlyList<(string Id, string? MinimumVersion)> PackageDependencies { get; init; } = [];
    public string? MinimumOSVersion { get; init; }
    public string? Architecture { get; init; }
    public string? Scope { get; init; }
    public string? SilentSwitches { get; init; }
    public string? CustomSwitches { get; init; }
    public string? ProductCode { get; init; }
    public string? DisplayName { get; init; }
    public string? DisplayVersion { get; init; }
    public string? UpgradeBehavior { get; init; }
    public required string ManifestUrl { get; init; }
    /// <summary>Set when the requested scope had no installer and the other scope was used.</summary>
    public string? ScopeNote { get; init; }

    public string EffectiveType => InstallerType == "zip" ? NestedInstallerType ?? "zip" : InstallerType;
}

/// <summary>
/// Resolves installers straight from the microsoft/winget-pkgs repository, so the packaging host does not need
/// winget.exe (unreliable under SYSTEM and service accounts) to build.
/// </summary>
public sealed partial class WinGetRepository(string? gitHubToken = null, IProgressLog? log = null)
{
    private const string Api = "https://api.github.com/repos/microsoft/winget-pkgs";
    private const string Raw = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master";

    public static readonly string[] SupportedTypes = ["msi", "wix", "burn", "inno", "nullsoft", "exe"];
    private static readonly string[] TypePreference = ["wix", "msi", "burn", "inno", "nullsoft", "exe"];
    private static readonly string[] InheritedKeys =
    [
        "InstallerType", "NestedInstallerType", "Scope", "InstallerSwitches", "ProductCode", "UpgradeBehavior",
        "InstallerLocale", "AppsAndFeaturesEntries", "ElevationRequirement", "InstallModes", "MinimumOSVersion", "Platform",
        "NestedInstallerFiles", "ExpectedReturnCodes", "Dependencies",
    ];

    private readonly IProgressLog _log = log ?? NullLog.Instance;

    public static string ManifestPath(string id)
    {
        if (!IdPattern().IsMatch(id)) throw new PackagerException($"Not a valid WinGet package identifier: {id}");
        return "manifests/" + char.ToLowerInvariant(id[0]) + "/" + string.Join('/', id.Split('.'));
    }

    public static bool LooksLikeId(string text) => IdPattern().IsMatch(text.Trim());

    // ---- GitHub access -------------------------------------------------------------------------------

    private Dictionary<string, string> Headers(bool api)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (api) headers["Accept"] = "application/vnd.github+json";
        if (!string.IsNullOrWhiteSpace(gitHubToken)) headers["Authorization"] = "Bearer " + gitHubToken.Trim();
        return headers;
    }

    private async Task<string?> GetAsync(string uri, bool api, CancellationToken cancellationToken)
    {
        try
        {
            return await Http.GetStringAsync(uri, _log, Headers(api), allowNotFound: true, timeout: TimeSpan.FromSeconds(120), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            throw new PackagerException($"GitHub refused the request ({(int)ex.StatusCode!}), most likely the rate limit of 60 requests an hour without a token. Add a GitHub token in Settings (a fine-grained token with no permissions is enough). URI: {uri}", ex);
        }
    }

    private async Task<JsonElement?> GetJsonAsync(string uri, CancellationToken cancellationToken)
    {
        var text = await GetAsync(uri, api: true, cancellationToken).ConfigureAwait(false);
        if (text is null) return null;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    // ---- Package ID and versions ---------------------------------------------------------------------

    /// <summary>The repository's spelling of the ID (folders are case-sensitive, IDs are not) and its versions, newest first.</summary>
    public async Task<(string Id, IReadOnlyList<string> Versions)> GetVersionsAsync(string id, CancellationToken cancellationToken = default)
    {
        id = id.Trim();
        JsonElement? listing = null;
        if (LooksLikeId(id))
            listing = await GetJsonAsync($"{Api}/contents/{ManifestPath(id)}?ref=master", cancellationToken).ConfigureAwait(false);
        if (listing is null)
        {
            var canonical = await ResolveIdSpellingAsync(id, cancellationToken).ConfigureAwait(false);
            id = canonical;
            listing = await GetJsonAsync($"{Api}/contents/{ManifestPath(id)}?ref=master", cancellationToken).ConfigureAwait(false)
                ?? throw new PackagerException($"WinGet package '{id}' was not found in microsoft/winget-pkgs.");
        }

        var dirs = listing.Value.ValueKind == JsonValueKind.Array
            ? listing.Value.EnumerateArray().Where(e => e.GetProperty("type").GetString() == "dir").Select(e => e.GetProperty("name").GetString() ?? string.Empty).ToList()
            : [];
        // Version folders start with a digit; sibling folders such as 'ESR' or 'de' are other packages.
        var versions = dirs.Where(d => d.Length > 0 && char.IsDigit(d[0])).ToList();
        if (versions.Count == 0)
        {
            var children = dirs.Take(8).Select(d => $"{id}.{d}").ToList();
            if (children.Count > 0) throw new PackagerException($"'{id}' is a group of packages, not a package. Did you mean: {string.Join(", ", children)}?");
            throw new PackagerException($"No version folders found for '{id}'.");
        }
        versions.Sort((a, b) =>
        {
            var byVersion = (Text.NormalizeVersion(b) ?? new Version(0, 0)).CompareTo(Text.NormalizeVersion(a) ?? new Version(0, 0));
            return byVersion != 0 ? byVersion : string.CompareOrdinal(b, a);
        });
        return (id, versions);
    }

    private async Task<IReadOnlyList<(string Path, string Sha)>> TreeAsync(string sha, CancellationToken cancellationToken)
    {
        // The trees API has no 1,000-entry cap, unlike the contents API; letters such as 'm' have thousands of publishers.
        var tree = await GetJsonAsync($"{Api}/git/trees/{sha}", cancellationToken).ConfigureAwait(false);
        if (tree is null || !tree.Value.TryGetProperty("tree", out var items)) return [];
        return items.EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "tree")
            .Select(e => (e.GetProperty("path").GetString() ?? string.Empty, e.GetProperty("sha").GetString() ?? string.Empty))
            .ToList();
    }

    /// <summary>Maps what was typed (any case) to the repository's folder names, e.g. putty.putty to PuTTY.PuTTY. Throws with suggestions.</summary>
    public async Task<string> ResolveIdSpellingAsync(string id, CancellationToken cancellationToken = default)
    {
        var segments = id.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || !char.IsLetterOrDigit(segments[0][0])) throw new PackagerException("Enter a WinGet package ID, for example Zoom.Zoom.");
        var letter = char.ToLowerInvariant(segments[0][0]).ToString();
        var root = await GetJsonAsync($"{Api}/contents/manifests?ref=master", cancellationToken).ConfigureAwait(false);
        string? letterSha = null;
        if (root is { ValueKind: JsonValueKind.Array } folders)
        {
            foreach (var folder in folders.EnumerateArray())
            {
                if (folder.GetProperty("name").GetString() == letter) { letterSha = folder.GetProperty("sha").GetString(); break; }
            }
        }
        if (letterSha is null) throw new PackagerException($"No WinGet packages start with '{letter}'.");
        var children = await TreeAsync(letterSha, cancellationToken).ConfigureAwait(false);
        var canonical = new List<string>();
        foreach (var segment in segments)
        {
            var match = children.FirstOrDefault(c => c.Path.Equals(segment, StringComparison.OrdinalIgnoreCase));
            if (match.Path is null or "")
            {
                var suggestions = new List<string>();
                foreach (var near in children.Where(c => c.Path.Contains(segment, StringComparison.OrdinalIgnoreCase)).Take(4))
                {
                    if (canonical.Count == 0)
                    {
                        foreach (var package in (await TreeAsync(near.Sha, cancellationToken).ConfigureAwait(false)).Take(3)) suggestions.Add($"{near.Path}.{package.Path}");
                    }
                    else
                    {
                        suggestions.Add(string.Join('.', canonical) + "." + near.Path);
                    }
                }
                if (suggestions.Count > 0) throw new PackagerException($"WinGet package '{id}' was not found. Did you mean: {string.Join(", ", suggestions.Take(6))}?");
                throw new PackagerException($"WinGet package '{id}' was not found in microsoft/winget-pkgs.");
            }
            canonical.Add(match.Path);
            children = await TreeAsync(match.Sha, cancellationToken).ConfigureAwait(false);
        }
        if (canonical.Count < 2)
        {
            var packages = children.Take(6).Select(c => $"{canonical[0]}.{c.Path}").ToList();
            if (packages.Count > 0) throw new PackagerException($"'{id}' is a publisher. Did you mean: {string.Join(", ", packages)}?");
            throw new PackagerException($"WinGet package '{id}' was not found in microsoft/winget-pkgs.");
        }
        return string.Join('.', canonical);
    }

    // ---- Manifests -----------------------------------------------------------------------------------

    public async Task<WinGetResolved> ResolveAsync(string id, string? version = null, string architecture = "x64", string scope = "machine", string? locale = null, CancellationToken cancellationToken = default)
    {
        var (canonical, versions) = await GetVersionsAsync(id, cancellationToken).ConfigureAwait(false);
        id = canonical;
        if (string.IsNullOrWhiteSpace(version)) version = versions[0];
        else if (!versions.Contains(version, StringComparer.OrdinalIgnoreCase))
            throw new PackagerException($"Version {version} of {id} is not in WinGet. Newest versions: {string.Join(", ", versions.Take(5))}.");
        else version = versions.First(v => v.Equals(version, StringComparison.OrdinalIgnoreCase));

        var baseUri = $"{Raw}/{ManifestPath(id)}/{version}";
        var rootYaml = await GetAsync($"{baseUri}/{id}.yaml", api: false, cancellationToken).ConfigureAwait(false)
            ?? throw new PackagerException($"Version {version} of {id} was not found ({baseUri}/{id}.yaml).");
        var root = YamlMap.Parse(rootYaml);
        YamlMap installerManifest, localeManifest;
        if (string.Equals(root.Str("ManifestType"), "singleton", StringComparison.OrdinalIgnoreCase))
        {
            installerManifest = root;
            localeManifest = root;
        }
        else
        {
            var installerYaml = await GetAsync($"{baseUri}/{id}.installer.yaml", api: false, cancellationToken).ConfigureAwait(false)
                ?? throw new PackagerException($"Installer manifest not found: {baseUri}/{id}.installer.yaml");
            installerManifest = YamlMap.Parse(installerYaml);
            var defaultLocale = root.Str("DefaultLocale") ?? "en-US";
            var localeYaml = await GetAsync($"{baseUri}/{id}.locale.{defaultLocale}.yaml", api: false, cancellationToken).ConfigureAwait(false)
                ?? throw new PackagerException($"Default locale manifest not found: {baseUri}/{id}.locale.{defaultLocale}.yaml");
            localeManifest = YamlMap.Parse(localeYaml);
        }

        var (installer, scopeNote) = SelectInstaller(installerManifest, architecture, scope, locale);
        if (scopeNote is not null) _log.Warn(scopeNote);
        var type = installer.Str("InstallerType") ?? "exe";
        var nestedPath = type == "zip" ? installer.Maps("NestedInstallerFiles").FirstOrDefault()?.Str("RelativeFilePath") : null;

        var dependencies = new List<string>();
        var packageDependencies = new List<(string, string?)>();
        foreach (var dependency in installer.Map("Dependencies")?.Maps("PackageDependencies") ?? [])
        {
            var dependencyId = dependency.Str("PackageIdentifier");
            if (dependencyId is null) continue;
            var minimum = dependency.Str("MinimumVersion");
            dependencies.Add(minimum is null ? dependencyId : $"{dependencyId} (>= {minimum})");
            packageDependencies.Add((dependencyId, minimum));
        }

        var switches = installer.Map("InstallerSwitches");
        var entry = installer.Maps("AppsAndFeaturesEntries").FirstOrDefault();
        var productCode = installer.Str("ProductCode") ?? entry?.Str("ProductCode");
        var sha = installer.Str("InstallerSha256");
        if (sha is null || !Sha256Pattern().IsMatch(sha)) throw new PackagerException($"Manifest for {id} {version} has no valid InstallerSha256.");

        return new WinGetResolved
        {
            Id = id,
            Version = version,
            PackageName = localeManifest.Str("PackageName"),
            Publisher = localeManifest.Str("Publisher"),
            ShortDescription = localeManifest.Str("ShortDescription"),
            PublisherUrl = localeManifest.Str("PublisherUrl"),
            InstallerUrl = installer.Str("InstallerUrl") ?? throw new PackagerException($"Manifest for {id} {version} has no InstallerUrl."),
            InstallerSha256 = sha.ToUpperInvariant(),
            InstallerType = type,
            NestedInstallerType = type == "zip" ? installer.Str("NestedInstallerType") : null,
            NestedInstallerPath = nestedPath,
            ElevationRequirement = installer.Str("ElevationRequirement"),
            ReturnCodes = ConvertReturnCodes(installer.Maps("ExpectedReturnCodes")),
            Dependencies = dependencies,
            PackageDependencies = packageDependencies,
            MinimumOSVersion = installer.Str("MinimumOSVersion"),
            Architecture = installer.Str("Architecture"),
            Scope = installer.Str("Scope"),
            SilentSwitches = switches?.Str("Silent"),
            CustomSwitches = switches?.Str("Custom"),
            ProductCode = productCode,
            DisplayName = entry?.Str("DisplayName"),
            DisplayVersion = entry?.Str("DisplayVersion"),
            UpgradeBehavior = installer.Str("UpgradeBehavior"),
            ManifestUrl = baseUri,
            ScopeNote = scopeNote,
        };
    }

    // ---- Installer selection (pure; unit-tested) ----------------------------------------------------

    internal static YamlMap Merge(YamlMap manifest, YamlMap installer)
    {
        var merged = new YamlMap();
        foreach (var key in InheritedKeys)
        {
            if (manifest.TryGetValue(key, out var value) && value is not null) merged[key] = value;
        }
        foreach (var (key, value) in installer)
        {
            if (key.Equals("InstallerSwitches", StringComparison.OrdinalIgnoreCase) && merged.Map("InstallerSwitches") is { } inherited && value is YamlMap own)
            {
                var switches = new YamlMap(inherited);
                foreach (var (k, v) in own) switches[k] = v;
                merged[key] = switches;
            }
            else
            {
                merged[key] = value;
            }
        }
        return merged;
    }

    /// <summary>The technology that actually runs: for a zip, the nested installer's type. Null when unsupported.</summary>
    internal static string? EffectiveType(YamlMap installer)
    {
        var type = installer.Str("InstallerType") ?? string.Empty;
        if (type != "zip") return SupportedTypes.Contains(type) ? type : null;
        var nested = installer.Str("NestedInstallerType") ?? string.Empty;
        return SupportedTypes.Contains(nested) && installer.Maps("NestedInstallerFiles").Count() == 1 ? nested : null;
    }

    /// <summary>False only when the manifest lists install modes and none of them is silent.</summary>
    internal static bool HasSilentMode(YamlMap installer)
    {
        var modes = installer.Strings("InstallModes").Select(m => m.ToLowerInvariant()).ToList();
        return modes.Count == 0 || modes.Contains("silent") || modes.Contains("silentwithprogress");
    }

    /// <summary>WinGet ExpectedReturnCodes mapped to the Intune return code types that change what Intune does.</summary>
    internal static IReadOnlyList<ReturnCodeEntry> ConvertReturnCodes(IEnumerable<YamlMap> entries)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["packageInUse"] = "retry", ["packageInUseByApplication"] = "retry", ["installInProgress"] = "retry",
            ["fileInUse"] = "retry", ["noNetwork"] = "retry",
            ["rebootRequiredToFinish"] = "softReboot", ["rebootRequiredForInstall"] = "softReboot",
            ["rebootInitiated"] = "hardReboot", ["alreadyInstalled"] = "success",
        };
        var standard = ReturnCodeEntry.Standard.Select(r => r.ReturnCode).ToHashSet();
        var result = new List<ReturnCodeEntry>();
        foreach (var entry in entries)
        {
            var code = YamlMap.Int(entry.Str("InstallerReturnCode"));
            var response = entry.Str("ReturnResponse") ?? string.Empty;
            if (code is null or 0 || standard.Contains(code.Value) || result.Any(r => r.ReturnCode == code) || !map.TryGetValue(response, out var type)) continue;
            result.Add(new ReturnCodeEntry(code.Value, type));
        }
        return result;
    }

    /// <summary>
    /// Picks the best installer the way winget does: the requested architecture first, then those Windows runs on it
    /// (x64 runs x86; ARM64 runs x64 and x86 under emulation). The requested scope first; when the vendor publishes
    /// none for it, the other scope (Claude desktop, for example, has only a per-user installer).
    /// </summary>
    internal static (YamlMap Installer, string? ScopeNote) SelectInstaller(YamlMap manifest, string architecture = "x64", string scope = "machine", string? locale = null)
    {
        var raw = manifest.Maps("Installers").ToList();
        if (raw.Count == 0) throw new PackagerException("The manifest has no installers.");
        string[] order = architecture switch
        {
            "x64" => ["x64", "x86"],
            "arm64" => ["arm64", "x64", "x86"],
            _ => ["x86"],
        };
        var merged = raw.Select(i => Merge(manifest, i)).ToList();
        string[] scopes = [scope, scope == "machine" ? "user" : "machine"];

        foreach (var scopeWanted in scopes)
        {
            foreach (var wanted in order)
            {
                YamlMap? best = null;
                var bestScore = int.MinValue;
                foreach (var i in merged)
                {
                    var type = EffectiveType(i);
                    var arch = i.Str("Architecture") ?? string.Empty;
                    var scopeValue = i.Str("Scope");
                    var installerLocale = i.Str("InstallerLocale");
                    if (type is null || !HasSilentMode(i)) continue;
                    if (arch != wanted && arch != "neutral") continue;
                    if (scopeValue is not null && scopeValue != scopeWanted) continue;
                    if (!string.IsNullOrEmpty(locale) && installerLocale is not null && !installerLocale.Equals(locale, StringComparison.OrdinalIgnoreCase)) continue;
                    var score = 0;
                    if (arch == wanted) score += 100;
                    if (scopeValue == scopeWanted) score += 50;
                    if (!string.IsNullOrEmpty(locale) && string.Equals(installerLocale, locale, StringComparison.OrdinalIgnoreCase)) score += 25;
                    score += 10 - Array.IndexOf(TypePreference, type);
                    if (i.Str("InstallerType") == "zip") score -= 8; // a plain installer beats the same one in a zip
                    if (score > bestScore) { bestScore = score; best = i; }
                }
                if (best is null) continue;
                string? note = null;
                if (scopeWanted != scope)
                {
                    best = new YamlMap(best) { ["Scope"] = scopeWanted };
                    note = scopeWanted == "user"
                        ? "The vendor publishes only a per-user installer, so the app installs in user context."
                        : "The vendor publishes only a machine-wide installer, so the app installs in system context.";
                }
                return (best, note);
            }
        }

        var available = string.Join(", ", merged.Select(i => $"{i.Str("Architecture")}/{i.Str("InstallerType")}/{i.Str("Scope") ?? "any"}/{i.Str("InstallerLocale")}"));
        var hint = string.Empty;
        var noSilent = merged.Count(i => !HasSilentMode(i));
        if (noSilent > 0) hint = $" {Text.Count(noSilent, "installer")} {(noSilent == 1 ? "has" : "have")} no silent install mode, which Intune needs.";
        var anySupported = merged.Any(i => EffectiveType(i) is not null);
        if (!anySupported && merged.Any(i => i.Str("InstallerType") is "msix" or "appx"))
            hint += " This app is only published as MSIX: add it in Intune as a Microsoft Store app (new) or a line-of-business app instead.";
        if (!anySupported && merged.Any(i => i.Str("InstallerType") == "portable"))
            hint += " This app is only published as a portable executable, with no installer.";
        throw new PackagerException($"No supported installer for {architecture} Windows. Available (architecture/type/scope/locale): {available}. Supported types: {string.Join(", ", SupportedTypes)}, and zip containing one of them.{hint}");
    }

    // ---- Download --------------------------------------------------------------------------------------

    /// <summary>Downloads over HTTPS only and checks the manifest SHA-256. A mismatch deletes the file and stops the build.</summary>
    public async Task<string> DownloadAsync(WinGetResolved resolved, string destinationFolder, CancellationToken cancellationToken = default)
    {
        var uri = new Uri(resolved.InstallerUrl);
        if (uri.Scheme != Uri.UriSchemeHttps) throw new PackagerException($"Refusing a non-HTTPS installer URL: {resolved.InstallerUrl}");
        var name = SafeFileChars().Replace(Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath)), "_");
        var expected = resolved.InstallerType is "msi" or "wix" ? ".msi" : resolved.InstallerType == "zip" ? ".zip" : ".exe";
        if (!Path.GetExtension(name).Equals(expected, StringComparison.OrdinalIgnoreCase)) name = Path.GetFileNameWithoutExtension(name) + expected;
        if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name))) name = "setup" + expected;
        var target = Path.Combine(destinationFolder, name);

        _log.Info($"Downloading {resolved.InstallerUrl}");
        await Http.DownloadAsync(resolved.InstallerUrl, target, _log, cancellationToken: cancellationToken).ConfigureAwait(false);
        var actual = await Files.Sha256Async(target, cancellationToken).ConfigureAwait(false);
        if (!actual.Equals(resolved.InstallerSha256, StringComparison.OrdinalIgnoreCase))
        {
            var kind = InstallerFile.Detect(target);
            File.Delete(target);
            if (kind == FileKind.Html)
                throw new PackagerException($"The vendor returned a web page instead of the installer ({resolved.InstallerUrl}). The link has moved; the WinGet manifest is normally corrected within days.");
            throw new PackagerException($"The download does not match the WinGet manifest (expected SHA-256 {resolved.InstallerSha256}, got {actual}); the file was deleted. " +
                "The vendor has replaced the file behind an unversioned link since the manifest was published. Nothing was built. Try again in a few days, or choose an earlier version.");
        }
        _log.Info($"SHA-256 verified against the WinGet manifest ({actual})");
        InstallerFile.Assert(target, resolved.InstallerUrl, expected switch { ".msi" => FileKind.Msi, ".zip" => FileKind.Zip, _ => FileKind.Exe });
        return target;
    }

    /// <summary>Extracts a zip safely (no entry may point outside the folder) and returns the named installer and the files beside it.</summary>
    public static (string Installer, IReadOnlyList<string> Companions) ExpandNested(string zipPath, string relativePath, string destination)
    {
        var root = Path.GetFullPath(destination).TrimEnd('\\') + "\\";
        Directory.CreateDirectory(root);
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var target = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', '\\')));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new PackagerException($"Zip entry '{entry.FullName}' points outside the extraction folder.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
        }
        var installer = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', '\\')));
        if (!installer.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(installer))
            throw new PackagerException($"The zip does not contain '{relativePath}', which the WinGet manifest names as the installer.");
        var folder = Path.GetDirectoryName(installer)!;
        var companions = Directory.EnumerateFileSystemEntries(folder).Where(p => !p.Equals(installer, StringComparison.OrdinalIgnoreCase)).ToList();
        return (installer, companions);
    }

    [GeneratedRegex(@"^[\w\-+]+(\.[\w\-+]+)+$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"[^A-Za-z0-9._()+ -]")]
    private static partial Regex SafeFileChars();
}
