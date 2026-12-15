using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Sources;

namespace Win32Packager.Core.Library;

public sealed record UpdateInfo(PackageRecord Record, string? LatestVersion, bool UpdateAvailable, string? Error, string? Compared = null)
{
    public string Source => Record.Source.Type;
    public string? PackageId => Record.Source.Type == "chocolatey" ? Record.Source.ChocolateyId : Record.Source.WingetId;
    public string SourceText => Compared ?? Source;
}

public sealed record LibraryStats(int Packages, int Validated, int Published, int Tenants, int Unvalidated);

/// <summary>The package folders under the output path: one App.json each.</summary>
public sealed class PackageLibrary(string root)
{
    public string Root { get; } = root;

    public IReadOnlyList<PackageRecord> Load(Action<string>? warn = null)
    {
        var result = new List<PackageRecord>();
        if (!Directory.Exists(Root)) return result;
        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            if (!File.Exists(Path.Combine(directory, PackageRecord.FileName))) continue;
            try
            {
                var record = PackageRecord.Load(directory);
                result.Add(record);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or PackagerException or UnauthorizedAccessException)
            {
                warn?.Invoke($"{Path.GetFileName(directory)}: App.json could not be read ({ex.Message}).");
            }
        }
        return result.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ThenByDescending(r => Text.NormalizeVersion(r.DisplayVersion)).ToList();
    }

    public static LibraryStats Stats(IReadOnlyCollection<PackageRecord> records)
    {
        var published = records.Count(r => r.AllPublications.Any());
        var tenants = records.SelectMany(r => r.AllPublications).Select(p => p.TenantId).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var validated = records.Count(r => r.IsValidated);
        return new LibraryStats(records.Count, validated, published, tenants, records.Count - validated);
    }

    /// <summary>Key for "the same app": the name it was asked for, else the source package ID, else the display name.</summary>
    public static string AppKey(PackageRecord record)
    {
        if (record.Source.AppName is { Length: > 0 } appName) return "app:" + Names.Key(appName);
        return record.Source.Type switch
        {
            "winget" => "winget:" + (record.Source.WingetId ?? string.Empty).ToLowerInvariant(),
            "chocolatey" => "chocolatey:" + (record.Source.ChocolateyId ?? string.Empty).ToLowerInvariant(),
            "evergreen" => "evergreen:" + (record.Source.EvergreenName ?? string.Empty).ToLowerInvariant(),
            "github" => "github:" + (record.Source.GitHubRepo ?? string.Empty).ToLowerInvariant(),
            _ => "local:" + record.DisplayName.ToLowerInvariant(),
        };
    }

    /// <summary>The newest build of each app.</summary>
    public static IReadOnlyList<PackageRecord> Newest(IEnumerable<PackageRecord> records)
        => records.GroupBy(AppKey)
            .Select(g => g.OrderByDescending(r => Text.NormalizeVersion(r.DisplayVersion) ?? new Version(0, 0)).First())
            .OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>True for builds that have a source to check: everything except an installer file chosen by hand.</summary>
    public static bool HasUpdateSource(PackageRecord record) => record.Source.Type != "local" || record.Source.AppName is { Length: > 0 };

    /// <summary>
    /// Compares the newest build of each app with the newest stable version across every source (WinGet, the vendor
    /// through Evergreen, GitHub releases, Chocolatey, the catalogue). Evergreen is asked for all apps in one run.
    /// </summary>
    public static async Task<IReadOnlyList<UpdateInfo>> CheckUpdatesAsync(IEnumerable<PackageRecord> records, string? gitHubToken, bool useVendorSources = true, IProgressLog? log = null, CancellationToken cancellationToken = default)
    {
        var newest = Newest(records);
        if (useVendorSources)
        {
            var known = newest.Select(r => r.Source.EvergreenName).Where(n => n is { Length: > 0 }).Cast<string>().ToList();
            try
            {
                var evergreen = new EvergreenSource(gitHubToken, log);
                foreach (var record in newest.Where(r => r.Source.EvergreenName is null && HasUpdateSource(r)))
                {
                    var app = await evergreen.FindAsync([record.Source.AppName, record.DisplayName, record.Source.WingetId?.Split('.').LastOrDefault()], cancellationToken).ConfigureAwait(false);
                    if (app is not null) known.Add(app.Name);
                }
                await evergreen.GetManyAsync(known, cancellationToken).ConfigureAwait(false);
            }
            catch (PackagerException ex)
            {
                log?.Warn("Evergreen: " + ex.Message);
            }
        }
        var results = new List<UpdateInfo>();
        using var gate = new SemaphoreSlim(3);
        var tasks = newest.Select(async record =>
        {
            if (!HasUpdateSource(record)) return new UpdateInfo(record, null, false, null);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var template = RebuildRequest(record, Path.GetDirectoryName(record.Folder) ?? record.Folder, gitHubToken);
                template.UseVendorSources = useVendorSources;
                var outcome = await new LatestResolver(gitHubToken, useVendorSources).ResolveAsync(template, cancellationToken).ConfigureAwait(false);
                var latest = outcome.LatestVersion;
                var builtVersion = Text.NormalizeVersion(record.Source.VendorVersion ?? record.Source.WingetVersion ?? record.Source.ChocolateyVersion) ?? Text.NormalizeVersion(record.DisplayVersion);
                var latestVersion = Text.NormalizeVersion(latest);
                return new UpdateInfo(record, latest, builtVersion is not null && latestVersion is not null && latestVersion > builtVersion, null, outcome.Compared);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpdateInfo(record, null, false, FriendlyError.Explain(ex));
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        foreach (var task in tasks) results.Add(await task.ConfigureAwait(false));
        return results;
    }

    /// <summary>
    /// A request that builds the newest stable version of the same app with the same choices: every source is compared
    /// again, the known package IDs are used directly, and the signer of the earlier build is required.
    /// </summary>
    public static BuildRequest RebuildRequest(PackageRecord app, string outputPath, string? gitHubToken)
    {
        var p = app.BuildParameters;
        var hasParameters = p.Scope is not null || p.Architecture is not null || p.ExpectedPublisher is not null || p.Extra?.Count > 0;
        var request = new BuildRequest
        {
            Kind = BuildSourceKind.Auto,
            AppName = app.Source.AppName ?? app.Source.EvergreenName ?? app.Source.WingetId ?? app.Source.ChocolateyId ?? app.Source.GitHubRepo ?? app.DisplayName,
            KnownWinGetId = app.Source.WingetId,
            KnownChocolateyId = app.Source.ChocolateyId,
            KnownEvergreenName = app.Source.EvergreenName,
            KnownGitHubRepo = app.Source.GitHubRepo,
            OutputPath = outputPath,
            GitHubToken = gitHubToken,
            KnownDependencies = [.. app.DependsOn],
        };
        if (app.Source.Type == "local" && app.Source.AppName is null)
        {
            request.Kind = BuildSourceKind.Local;
            request.InstallerPath = app.Source.OriginalPath;
        }
        if (hasParameters)
        {
            request.Architecture = p.Architecture ?? app.Architecture;
            request.ArchitectureExplicit = p.Architecture is not null;
            request.Scope = p.Scope ?? (app.InstallContext == "user" ? "user" : "machine");
            request.Locale = p.Locale;
            request.DisplayName = p.DisplayName;
            request.Publisher = p.Publisher;
            request.Description = p.Description;
            request.InstallArgs = p.InstallArgs;
            request.UninstallArgs = p.UninstallArgs;
            request.DetectionDisplayName = p.DetectionDisplayName;
            request.AllowUnsigned = p.AllowUnsigned == true;
            request.NoAutoIcon = p.NoAutoIcon == true;
            request.ExpectedPublisher = p.ExpectedPublisher ?? [];
        }
        else
        {
            request.Architecture = app.Architecture;
            request.ArchitectureExplicit = true;
            request.Scope = app.InstallContext == "user" ? "user" : "machine";
            request.DisplayName = app.DisplayName;
            request.Publisher = app.Publisher;
            if (app.Description is { Length: > 0 } d && d != app.DisplayName) request.Description = d;
            request.InstallArgs = string.IsNullOrEmpty(app.InstallArguments) ? null : app.InstallArguments;
            request.UninstallArgs = string.IsNullOrEmpty(app.UninstallArguments) ? null : app.UninstallArguments;
            if (app.Detection.Type == "script" && app.Detection.Status == "Confirmed") request.DetectionDisplayName = app.Detection.DisplayNamePattern;
            if (app.Source.Signature is { IsValid: true, CommonName: { Length: > 0 } cn }) request.ExpectedPublisher = [cn];
        }
        // The signer of the earlier build is required, so a change of publisher stops the update.
        if (request.ExpectedPublisher.Count == 0 && app.Source.Signature is { IsValid: true, CommonName: { Length: > 0 } signer })
            request.ExpectedPublisher = [signer];
        return request;
    }

    public static void Delete(PackageRecord record)
    {
        Files.DeleteDirectory(record.Folder);
        if (Directory.Exists(record.Folder)) throw new PackagerException($"{record.Folder} could not be deleted completely; a file in it is in use.");
    }
}
