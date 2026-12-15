using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Win32Packager.Core.Common;
using Win32Packager.Core.Net;

namespace Win32Packager.Core.Sources;

public enum AppSource { WinGet, Chocolatey, Evergreen }

/// <summary>One search hit from WinGet or Chocolatey.</summary>
public sealed record AppMatch(string Name, string Id, string Version, AppSource Source, string Match = "", bool Truncated = false, long Downloads = 0)
{
    public string SourceLabel => Source switch { AppSource.WinGet => "WinGet", AppSource.Chocolatey => "Chocolatey", _ => "Vendor (Evergreen)" };
}

public sealed record SearchResult(IReadOnlyList<AppMatch> Matches, IReadOnlyList<string> Problems);

/// <summary>Finds apps by name across WinGet and the Chocolatey community repository, and picks the one meant.</summary>
public sealed partial class AppSearch(string? gitHubToken = null, IProgressLog? log = null)
{
    private const int NoResultsExitCode = -1978335212; // APPINSTALLER_CLI_ERROR_NO_APPLICATIONS_FOUND
    private readonly IProgressLog _log = log ?? NullLog.Instance;

    // ---- WinGet ----------------------------------------------------------------------------------------

    public static string? FindWinGet()
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), "winget.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
        return File.Exists(alias) ? alias : null;
    }

    /// <summary>Parses the fixed-width table winget prints. Column positions come from the header line, so any UI language works.</summary>
    internal static IReadOnlyList<AppMatch> ParseWinGetTable(string text)
    {
        var lines = text.Split('\n')
            .Select(raw => raw.Split('\r').LastOrDefault(part => part.Trim().Length > 0) ?? string.Empty)
            .Select(line => line.TrimEnd())
            .ToList();
        var dash = -1;
        for (var i = 1; i < lines.Count; i++)
        {
            if (DashLine().IsMatch(lines[i])) { dash = i; break; }
        }
        if (dash < 1) return [];
        var starts = NonSpace().Matches(lines[dash - 1]).Select(m => m.Index).ToList();
        if (starts.Count < 4) return [];
        var hasMatch = starts.Count >= 5;
        var result = new List<AppMatch>();
        for (var i = dash + 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0 || line.Length <= starts[1]) continue;
            var cells = new string[starts.Count];
            for (var c = 0; c < starts.Count; c++)
            {
                var start = starts[c];
                if (start >= line.Length) { cells[c] = string.Empty; continue; }
                var end = c + 1 < starts.Count ? Math.Min(starts[c + 1], line.Length) : line.Length;
                cells[c] = line[start..end].Trim();
            }
            var id = cells[1];
            if (id.Length == 0 || id.Any(char.IsWhiteSpace)) continue;
            var truncated = id.EndsWith('…') || id.EndsWith("...", StringComparison.Ordinal);
            result.Add(new AppMatch(cells[0], id, cells[2], AppSource.WinGet, hasMatch ? cells[3] : string.Empty, truncated));
        }
        return result;
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunWinGetAsync(string executable, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new PackagerException("winget could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new PackagerException("winget did not answer within 90 seconds.");
        }
        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<AppMatch>> SearchWinGetAsync(string query, int count = 30, CancellationToken cancellationToken = default)
    {
        var term = query.Trim();
        if (term.Length < 2) throw new PackagerException("Type at least 2 characters.");
        var winget = FindWinGet();
        if (winget is not null)
        {
            var arguments = new List<string> { "search", "--query", term, "--source", "winget", "--count", count.ToString(System.Globalization.CultureInfo.InvariantCulture), "--accept-source-agreements", "--disable-interactivity" };
            var result = await RunWinGetAsync(winget, arguments, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0 && (result.Output + result.Error).Contains("disable-interactivity", StringComparison.OrdinalIgnoreCase))
            {
                arguments.Remove("--disable-interactivity"); // winget older than 1.4
                result = await RunWinGetAsync(winget, arguments, cancellationToken).ConfigureAwait(false);
            }
            var rows = ParseWinGetTable(result.Output);
            if (rows.Count > 0) return rows;
            if (result.ExitCode is 0 or NoResultsExitCode) return [];
            throw new PackagerException($"winget search failed (exit code {result.ExitCode}): {Regex.Replace(result.Output + " " + result.Error, @"\s+", " ").Trim()}");
        }
        if (string.IsNullOrWhiteSpace(gitHubToken))
            throw new PackagerException("winget is not installed on this machine. Install App Installer from the Microsoft Store, add a GitHub token in Settings for code search, or type the exact package ID.");

        // GitHub code search needs a token; it finds locale manifests that mention the term.
        var q = Uri.EscapeDataString($"\"{term}\" repo:microsoft/winget-pkgs path:manifests filename:.locale.");
        var json = await Http.GetStringAsync($"https://api.github.com/search/code?q={q}&per_page=100", _log,
            new Dictionary<string, string> { ["Authorization"] = "Bearer " + gitHubToken.Trim(), ["Accept"] = "application/vnd.github+json" },
            cancellationToken: cancellationToken).ConfigureAwait(false) ?? "{}";
        using var document = JsonDocument.Parse(json);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<AppMatch>();
        if (document.RootElement.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                var id = IdFromManifestPath(item.GetProperty("path").GetString() ?? string.Empty);
                if (id is null || !seen.Add(id)) continue;
                found.Add(new AppMatch(id.Split('.')[^1], id, string.Empty, AppSource.WinGet, "winget-pkgs"));
                if (found.Count >= count) break;
            }
        }
        return found;
    }

    internal static string? IdFromManifestPath(string path)
    {
        var parts = path.Split('/');
        if (parts.Length < 6 || parts[0] != "manifests") return null;
        return string.Join('.', parts[2..^2]);
    }

    // ---- Both sources -------------------------------------------------------------------------------

    /// <summary>WinGet results first, then Chocolatey. A failing source is reported, not fatal, unless both fail.</summary>
    public async Task<SearchResult> SearchAsync(string query, int count = 30, CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        var rows = new List<AppMatch>();
        var wingetTask = SearchWinGetAsync(query, count, cancellationToken);
        var chocolateyTask = new ChocolateyRepository(_log).SearchAsync(query, count, cancellationToken);
        try { rows.AddRange(await wingetTask.ConfigureAwait(false)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("WinGet: " + FriendlyError.Explain(ex)); }
        try
        {
            rows.AddRange((await chocolateyTask.ConfigureAwait(false))
                .Select(p => new AppMatch(p.Title.Length > 0 ? p.Title : p.Id, p.Id, p.Version, AppSource.Chocolatey, Downloads: p.DownloadCount)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("Chocolatey: " + FriendlyError.Explain(ex)); }
        if (rows.Count == 0 && problems.Count == 2) throw new PackagerException(string.Join(" ", problems));
        return new SearchResult(rows, problems);
    }

    /// <summary>
    /// The result the user meant, within one source: exact ID, then exact name (when unique), then the last ID
    /// segment. With <paramref name="strict"/>, returns null instead of guessing or throwing.
    /// </summary>
    public static AppMatch? SelectMatch(string query, IEnumerable<AppMatch> results, bool strict = false)
    {
        var term = query.Trim();
        var usable = results.Where(r => r.Id.Length > 0 && !r.Truncated).ToList();
        if (usable.Count == 0)
        {
            if (strict) return null;
            throw new PackagerException($"'{term}' is not in WinGet. Download the installer from the vendor and use an installer file instead.");
        }
        static bool Same(string a, string b) => a.Trim().Equals(b, StringComparison.OrdinalIgnoreCase);
        var byId = usable.FirstOrDefault(r => Same(r.Id, term));
        if (byId is not null) return byId;
        var byName = usable.Where(r => Same(r.Name, term)).ToList();
        if (byName.Count == 1) return byName[0];
        var byPackage = (byName.Count > 1 ? byName : usable).Where(r => Same(r.Id.Split('.')[^1], term)).ToList();
        if (byPackage.Count == 1) return byPackage[0];
        if (strict) return null;
        if (usable.Count == 1) return usable[0];
        throw new PackagerException($"Several apps match '{term}': {string.Join(", ", usable.Take(5).Select(r => $"{r.Name} ({r.Id})"))}. Use the exact name or ID.");
    }

    /// <summary>Across sources: an exact match in WinGet wins, then an exact match in Chocolatey, then a single result.</summary>
    public static AppMatch SelectBest(string query, IEnumerable<AppMatch> results)
    {
        var term = query.Trim();
        var usable = results.Where(r => r.Id.Length > 0 && !r.Truncated).ToList();
        foreach (var source in new[] { AppSource.WinGet, AppSource.Chocolatey })
        {
            var exact = SelectMatch(term, usable.Where(r => r.Source == source), strict: true);
            if (exact is not null) return exact;
        }
        if (usable.Count == 1) return usable[0];
        if (usable.Count == 0) throw new PackagerException($"'{term}' is not in WinGet or Chocolatey. Use the vendor's installer file.");
        throw new PackagerException($"Several apps match '{term}': {string.Join(", ", usable.Take(6).Select(r => $"{r.Name} ({r.SourceLabel} {r.Id})"))}. Use the exact name or ID.");
    }

    /// <summary>Turns a typed name into one package: WinGet when it has the app, otherwise Chocolatey.</summary>
    public async Task<AppMatch> ResolveNameAsync(string name, CancellationToken cancellationToken = default)
    {
        var term = name.Trim();
        SearchResult found;
        try
        {
            found = await SearchAsync(term, 50, cancellationToken).ConfigureAwait(false);
        }
        catch (PackagerException) when (WinGetRepository.LooksLikeId(term))
        {
            return new AppMatch(term, term, string.Empty, AppSource.WinGet);
        }
        if (found.Matches.Count == 0 && WinGetRepository.LooksLikeId(term)) return new AppMatch(term, term, string.Empty, AppSource.WinGet);
        return SelectBest(term, found.Matches);
    }

    [GeneratedRegex("^-{10,}$")]
    private static partial Regex DashLine();

    [GeneratedRegex(@"\S+")]
    private static partial Regex NonSpace();
}
