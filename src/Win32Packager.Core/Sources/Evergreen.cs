using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;

namespace Win32Packager.Core.Sources;

public sealed record EvergreenApp(string Name, string Application, string? Link);

/// <summary>
/// Evergreen (PowerShell Gallery) asks each vendor's own update service or download API for the newest version,
/// so it has new releases as soon as the vendor does. It is run in Windows PowerShell; the module is downloaded to
/// %LOCALAPPDATA%\Win32Packager\Modules on first use and its app library is refreshed daily.
/// </summary>
public sealed partial class EvergreenSource(string? gitHubToken = null, IProgressLog? log = null)
{
    private const string Start = "<<<WIN32PACKAGER-JSON";
    private const string End = "WIN32PACKAGER-JSON>>>";
    private static readonly SemaphoreSlim Gate = new(2, 2);
    private static readonly object CacheLock = new();
    private static (DateTime At, IReadOnlyList<EvergreenApp> Apps)? _apps;
    private static readonly Dictionary<string, (DateTime At, IReadOnlyList<JsonObject> Rows)> RowCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly IProgressLog _log = log ?? NullLog.Instance;

    internal const string Prelude = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        try { [Net.WebRequest]::DefaultWebProxy.Credentials = [Net.CredentialCache]::DefaultNetworkCredentials } catch { }
        function Import-PackagerEvergreen {
            # Win32Packager keeps its own copy in %LOCALAPPDATA%. Install-Module -Scope CurrentUser writes to Documents,
            # which OneDrive Known Folder Move redirects and can leave partly synced, so that copy is never relied on.
            $root = Join-Path $env:LOCALAPPDATA 'Win32Packager\Modules'
            $own = Join-Path $root 'Evergreen'
            $failure = $null
            for ($attempt = 0; $attempt -lt 2; $attempt++) {
                if (-not (Test-Path -LiteralPath $own)) {
                    try {
                        if (-not (Get-PackageProvider -ListAvailable -Name NuGet -ErrorAction SilentlyContinue | Where-Object { $_.Version -ge [version]'2.8.5.201' })) {
                            Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Scope CurrentUser -Force | Out-Null
                        }
                        New-Item -ItemType Directory -Path $root -Force | Out-Null
                        Save-Module -Name Evergreen -Path $root -Repository PSGallery -Force
                    } catch {
                        $failure = 'Download from the PowerShell Gallery failed: ' + $_.Exception.Message
                        break
                    }
                }
                $manifest = Get-ChildItem -LiteralPath $own -Filter 'Evergreen.psd1' -Recurse -ErrorAction SilentlyContinue |
                    Sort-Object -Property @{ Expression = { try { [version]$_.Directory.Name } catch { [version]'0.0' } } } -Descending |
                    Select-Object -First 1
                if ($manifest) {
                    try {
                        Import-Module -Name $manifest.FullName -Force
                        $null = Get-EvergreenAppsPath
                        return
                    } catch {
                        $failure = 'The downloaded copy did not load: ' + $_.Exception.Message
                    }
                }
                # Incomplete or damaged copy: remove it and download once more.
                Remove-Module -Name Evergreen -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $own -Recurse -Force -ErrorAction SilentlyContinue
            }
            # The Gallery is not reachable: use any copy installed for this user or the machine that loads.
            foreach ($module in @(Get-Module -ListAvailable -Name Evergreen | Sort-Object -Property Version -Descending)) {
                try {
                    Import-Module -Name $module.Path -Force
                    $null = Get-EvergreenAppsPath
                    return
                } catch {
                    Remove-Module -Name Evergreen -Force -ErrorAction SilentlyContinue
                }
            }
            throw ('Evergreen could not be loaded. ' + $failure + ' Check that www.powershellgallery.com is reachable, or turn vendor sources off in Settings.')
        }
        Import-PackagerEvergreen
        $appsPath = Get-EvergreenAppsPath
        $stamp = Join-Path $appsPath '.evergreen_version'
        $manifests = Join-Path $appsPath 'Manifests'
        if (-not (Test-Path -LiteralPath $manifests) -or -not (Test-Path -LiteralPath $stamp) -or ((Get-Date) - (Get-Item -LiteralPath $stamp).LastWriteTime).TotalHours -gt 24) {
            Update-Evergreen -Confirm:$false *> $null
            if (Test-Path -LiteralPath $stamp) { (Get-Item -LiteralPath $stamp).LastWriteTime = Get-Date }
        }
        function Out-Result($Value) { Write-Output ('<<<WIN32PACKAGER-JSON' + (ConvertTo-Json -InputObject @($Value) -Depth 4 -Compress) + 'WIN32PACKAGER-JSON>>>') }
        """;

    /// <summary>Win32Packager's own copy of Evergreen, outside the OneDrive-redirected Documents folder.</summary>
    public static string ModulePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Win32Packager\Modules\Evergreen");

    /// <summary>True when Win32Packager's copy is present, or a machine-wide copy is (the first look-up downloads it otherwise).</summary>
    public static bool IsInstalled()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return HasManifest(ModulePath) || HasManifest(Path.Combine(programFiles, @"WindowsPowerShell\Modules\Evergreen"));
    }

    private static bool HasManifest(string folder)
    {
        try { return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "Evergreen.psd1", SearchOption.AllDirectories).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Windows PowerShell writes errors to a redirected stderr as CLIXML when started with -EncodedCommand.
    /// Returns the plain error text, or the input unchanged when it is not CLIXML.
    /// </summary>
    internal static string ReadableError(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("#< CLIXML", StringComparison.Ordinal)) return trimmed;
        var parts = Regex.Matches(trimmed, @"<S S=""Error"">(.*?)</S>", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value)
            .Select(v => Regex.Replace(v, "_x([0-9A-Fa-f]{4})_", m => new string((char)Convert.ToInt32(m.Groups[1].Value, 16), 1)))
            .Select(v => System.Net.WebUtility.HtmlDecode(v));
        var joined = string.Concat(parts);
        // The first line is the message; the rest is the position in the script, which means nothing to the user.
        var message = joined.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(message) ? trimmed : message;
    }

    private static string AppsPath =>
        Environment.GetEnvironmentVariable("EVERGREEN_APPS_PATH") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Evergreen");

    private async Task<JsonArray> RunAsync(string body, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var script = "[Console]::OutputEncoding = [Text.Encoding]::UTF8\r\n" + Prelude + "\r\n" + body;
            var info = new ProcessStartInfo(WindowsPowerShell.Path, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            // Evergreen reads the token from the environment for its GitHub-hosted apps; it never appears on a command line.
            if (!string.IsNullOrWhiteSpace(gitHubToken)) info.Environment["GITHUB_TOKEN"] = gitHubToken.Trim();
            var (code, output, error) = await ProcessRunner.RunAsync(info, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            var start = output.IndexOf(Start, StringComparison.Ordinal);
            var end = output.LastIndexOf(End, StringComparison.Ordinal);
            if (code != 0 || start < 0 || end < start)
            {
                var reason = Regex.Replace(ReadableError(error.Trim().Length > 0 ? error : output), @"\s+", " ");
                throw new PackagerException($"Evergreen did not answer: {Net.Http.Trim(reason, 600)}");
            }
            var json = output[(start + Start.Length)..end];
            return JsonNode.Parse(json) as JsonArray ?? [];
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Every app Evergreen supports (cached for 12 hours).</summary>
    public async Task<IReadOnlyList<EvergreenApp>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (CacheLock)
        {
            if (_apps is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromHours(12)) return cached.Apps;
        }
        _log.Progress("Reading the Evergreen app list");
        var rows = await RunAsync("Out-Result (Find-EvergreenApp | Select-Object Name, Application, Link)", cancellationToken).ConfigureAwait(false);
        var apps = rows.OfType<JsonObject>()
            .Select(r => new EvergreenApp(Get(r, "Name") ?? string.Empty, Get(r, "Application") ?? string.Empty, Get(r, "Link")))
            .Where(a => a.Name.Length > 0)
            .ToList();
        lock (CacheLock) _apps = (DateTime.UtcNow, apps);
        return apps;
    }

    /// <summary>The Evergreen app for any of the given names (typed name, WinGet or Chocolatey name), matched on letters and digits.</summary>
    public async Task<EvergreenApp?> FindAsync(IEnumerable<string?> names, CancellationToken cancellationToken = default)
    {
        var keys = names.Select(Names.Key).Where(k => k.Length >= 3).Distinct().ToList();
        if (keys.Count == 0) return null;
        var apps = await ListAsync(cancellationToken).ConfigureAwait(false);
        return Match(apps, keys);
    }

    internal static EvergreenApp? Match(IReadOnlyList<EvergreenApp> apps, IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            var hit = apps.FirstOrDefault(a => Names.Key(a.Name) == key) ?? apps.FirstOrDefault(a => Names.Key(a.Application) == key);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>Apps whose name contains the search term, for the Home search.</summary>
    public async Task<IReadOnlyList<EvergreenApp>> SearchAsync(string term, CancellationToken cancellationToken = default)
    {
        var key = Names.Key(term);
        if (key.Length < 2) return [];
        var apps = await ListAsync(cancellationToken).ConfigureAwait(false);
        return apps.Where(a => Names.Key(a.Name).Contains(key, StringComparison.Ordinal) || Names.Key(a.Application).Contains(key, StringComparison.Ordinal))
            .OrderBy(a => Names.Key(a.Application) == key || Names.Key(a.Name) == key ? 0 : 1)
            .ThenBy(a => a.Application.Length)
            .Take(15)
            .ToList();
    }

    /// <summary>What Get-EvergreenApp returns for one app: one row per version, channel, architecture, language and file type.</summary>
    public async Task<IReadOnlyList<JsonObject>> GetRowsAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (CacheLock)
        {
            if (RowCache.TryGetValue(name, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(30)) return cached.Rows;
        }
        await GetManyAsync([name], cancellationToken).ConfigureAwait(false);
        lock (CacheLock) return RowCache.TryGetValue(name, out var rows) ? rows.Rows : [];
    }

    /// <summary>Several apps in one PowerShell run (update checks). Apps that fail are left out; the reasons are logged.</summary>
    public async Task GetManyAsync(IEnumerable<string> names, CancellationToken cancellationToken = default)
    {
        var wanted = names.Where(n => NameShape().IsMatch(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0) return;
        _log.Progress($"Asking the vendors through Evergreen ({Text.Count(wanted.Count, "app")})");
        var list = string.Join(",", wanted.Select(n => Text.ToPsLiteral(n)));
        var body = $$"""
            $result = foreach ($name in @({{list}})) {
                try {
                    $rows = @(Get-EvergreenApp -Name $name -WarningAction SilentlyContinue)
                    [pscustomobject]@{ App = $name; Rows = $rows; Error = $null }
                } catch {
                    [pscustomobject]@{ App = $name; Rows = @(); Error = $_.Exception.Message }
                }
            }
            Out-Result $result
            """;
        var results = await RunAsync(body, cancellationToken).ConfigureAwait(false);
        foreach (var result in results.OfType<JsonObject>())
        {
            var app = Get(result, "App") ?? string.Empty;
            if (Get(result, "Error") is { Length: > 0 } error) { _log.Warn($"Evergreen {app}: {error}"); continue; }
            List<JsonObject> rows = result["Rows"] switch
            {
                JsonArray array => array.OfType<JsonObject>().Select(r => (JsonObject)r.DeepClone()).ToList(),
                JsonObject single => [(JsonObject)single.DeepClone()],
                _ => [],
            };
            lock (CacheLock) RowCache[app] = (DateTime.UtcNow, rows);
        }
    }

    /// <summary>The install arguments Evergreen's manifest gives for the app, when the library is on disk.</summary>
    public static string? ManifestArguments(string name)
    {
        try
        {
            var path = Path.Combine(AppsPath, "Manifests", name + ".json");
            if (!File.Exists(path)) return null;
            var manifest = JsonNode.Parse(File.ReadAllText(path));
            return manifest?["Install"]?["Physical"]?["Arguments"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- Choosing one row (pure; unit-tested) --------------------------------------------------------

    [GeneratedRegex(@"(?i)\b(beta|dev|developer|canary|preview|insider|insiders|nightly|alpha|rc|release candidate|test|testing|unstable|experimental|next|snapshot|daily)\b")]
    private static partial Regex PreRelease();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,99}$")]
    private static partial Regex NameShape();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex Sha256Hex();

    internal static string? Get(JsonObject row, string property)
    {
        foreach (var (key, value) in row)
        {
            if (!key.Equals(property, StringComparison.OrdinalIgnoreCase) || value is null) continue;
            return value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString().Trim('"');
        }
        return null;
    }

    /// <summary>
    /// The newest stable installer for the architecture and scope: pre-release channels (beta, dev, canary, insider,
    /// preview, nightly...) are never used; MSI is preferred to EXE; the locale, then English, then multilingual.
    /// Returns null with a reason when nothing suits.
    /// </summary>
    internal static VendorDownload? Select(string appName, IReadOnlyList<JsonObject> rows, string architecture, string scope, string? locale, out string reason)
    {
        var usable = new List<(JsonObject Row, Version Version, string Extension, int Score)>();
        var skippedPreRelease = 0;
        foreach (var row in rows)
        {
            var uri = Get(row, "URI") ?? Get(row, "Uri") ?? Get(row, "Url");
            if (uri is null || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps) continue;
            var channelText = string.Join(' ', new[] { "Channel", "Release", "Ring", "Branch", "Edition", "Stream" }.Select(p => Get(row, p)).Where(v => v is not null));
            if (PreRelease().IsMatch(channelText) || (Get(row, "Version") is { } versionText && PreRelease().IsMatch(versionText))) { skippedPreRelease++; continue; }
            var version = Text.NormalizeVersion(Get(row, "Version"));
            if (version is null) continue;
            var type = (Get(row, "Type") ?? Get(row, "InstallerType") ?? string.Empty).ToLowerInvariant();
            var path = parsed.AbsolutePath.ToLowerInvariant();
            var fileName = (Get(row, "Filename") ?? Get(row, "FileName") ?? string.Empty).ToLowerInvariant();
            var extension = type is "msi" or "exe" ? "." + type
                : path.EndsWith(".msi", StringComparison.Ordinal) || fileName.EndsWith(".msi", StringComparison.Ordinal) ? ".msi"
                : path.EndsWith(".exe", StringComparison.Ordinal) || fileName.EndsWith(".exe", StringComparison.Ordinal) ? ".exe"
                : string.Empty;
            if (extension.Length == 0) continue;
            var arch = Names.Architecture(Get(row, "Architecture") ?? Get(row, "Platform"));
            var archScore = Names.ArchitectureScore(arch, architecture);
            if (archScore < 0) continue;

            var score = archScore * 10 + (extension == ".msi" ? 20 : 10);
            var installScope = string.Join(' ', new[] { "InstallerType", "Platform", "Type", "Scope" }.Select(p => Get(row, p)).Where(v => v is not null)).ToLowerInvariant();
            if (installScope.Contains("user", StringComparison.Ordinal)) score += scope == "user" ? 30 : -30;
            if (installScope.Contains("system", StringComparison.Ordinal) || installScope.Contains("machine", StringComparison.Ordinal)) score += scope == "machine" ? 30 : -30;
            if ((Get(row, "Release") ?? string.Empty).Contains("Enterprise", StringComparison.OrdinalIgnoreCase)) score += 5;
            if ((Get(row, "Release") ?? string.Empty).Contains("Consumer", StringComparison.OrdinalIgnoreCase)) score -= 5;
            var language = Get(row, "Language");
            if (language is not null)
            {
                if (!string.IsNullOrEmpty(locale) && language.Equals(locale, StringComparison.OrdinalIgnoreCase)) score += 15;
                else if (language.StartsWith("en", StringComparison.OrdinalIgnoreCase) || language.Equals("English", StringComparison.OrdinalIgnoreCase)) score += 10;
                else if (language is "Multi" or "Neutral" or "MUI" or "Multilingual") score += 8;
                else score -= 20;
            }
            usable.Add((row, version, extension, score));
        }
        if (usable.Count == 0)
        {
            reason = rows.Count == 0
                ? $"Evergreen returned nothing for {appName}."
                : $"Evergreen has no stable MSI or EXE for {architecture} Windows for {appName}" + (skippedPreRelease > 0 ? $" ({Text.Count(skippedPreRelease, "pre-release row")} skipped)." : ".");
            return null;
        }
        var newest = usable.Max(u => u.Version)!;
        var best = usable.Where(u => u.Version == newest).OrderByDescending(u => u.Score).First();
        var hash = new[] { "Sha256", "SHA256", "Hash", "Checksum" }.Select(p => Get(best.Row, p)).FirstOrDefault(h => h is not null && Sha256Hex().IsMatch(h));
        reason = string.Empty;
        var url = (Get(best.Row, "URI") ?? Get(best.Row, "Uri") ?? Get(best.Row, "Url"))!;
        var file = Get(best.Row, "Filename") ?? Get(best.Row, "FileName") ?? Uri.UnescapeDataString(Path.GetFileName(new Uri(url).AbsolutePath));
        if (!file.EndsWith(best.Extension, StringComparison.OrdinalIgnoreCase)) file = Path.GetFileNameWithoutExtension(file) + best.Extension;
        return new VendorDownload(url, Get(best.Row, "Version"), hash?.ToUpperInvariant(), $"Evergreen {appName}", "evergreen", appName,
            FileName: file, Architecture: Names.Architecture(Get(best.Row, "Architecture") ?? Get(best.Row, "Platform")));
    }

    /// <summary>Splits Evergreen's install arguments: for an MSI only PROPERTY=VALUE pairs are kept (switches come from the MSI rules).</summary>
    internal static (string? Silent, string? MsiProperties) SplitArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return (null, null);
        var properties = MsiProperty().Matches(arguments).Select(m => m.Value.Trim()).ToList();
        return (arguments.Trim(), properties.Count == 0 ? null : string.Join(' ', properties));
    }

    [GeneratedRegex(@"(?<=^|\s)[A-Z][A-Z0-9_]*=(""[^""]*""|\S+)")]
    private static partial Regex MsiProperty();
}
