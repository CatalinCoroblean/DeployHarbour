using System.Text.RegularExpressions;
using Win32Packager.Core.Common;
using Win32Packager.Core.Inspection;
using Win32Packager.Core.Net;
using Win32Packager.Core.Sources;

namespace Win32Packager.Core.Packaging;

/// <summary>Auto compares every source and builds the newest stable version; the others build from one source.</summary>
public enum BuildSourceKind { Local, WinGet, Chocolatey, Vendor, Auto }

/// <summary>Everything a build can be told. Null means "work it out".</summary>
public sealed class BuildRequest
{
    public BuildSourceKind Kind { get; set; } = BuildSourceKind.Local;
    public string? InstallerPath { get; set; }
    public string? ExpectedSha256 { get; set; }
    public string? PackageId { get; set; }
    public string? Version { get; set; }
    public string? Locale { get; set; }
    public required string OutputPath { get; set; }
    public string Architecture { get; set; } = "x64";
    public bool ArchitectureExplicit { get; set; }
    public string Scope { get; set; } = "machine";
    public string? DisplayName { get; set; }
    public string? Publisher { get; set; }
    public string? AppVersion { get; set; }
    public string? Description { get; set; }
    public string? InstallArgs { get; set; }
    public string? UninstallArgs { get; set; }
    public string? DetectionDisplayName { get; set; }
    public string? DetectionMinimumVersion { get; set; }
    public List<string> ExpectedPublisher { get; set; } = [];
    public bool AllowUnsigned { get; set; }
    public List<string> AdditionalFiles { get; set; } = [];
    public string? LogoPath { get; set; }
    public bool NoAutoIcon { get; set; }
    public string? SigningCertificateThumbprint { get; set; }
    public string? TimestampServer { get; set; }
    public bool Force { get; set; }
    public string? GitHubToken { get; set; }

    /// <summary>The app as the user named it; the key for comparing sources and for update checks.</summary>
    public string? AppName { get; set; }
    public string? KnownWinGetId { get; set; }
    public string? KnownChocolateyId { get; set; }
    public string? KnownEvergreenName { get; set; }
    public string? KnownGitHubRepo { get; set; }
    public string? AssetPattern { get; set; }
    /// <summary>Ask the vendors too (Evergreen, GitHub releases), not only WinGet and Chocolatey.</summary>
    public bool UseVendorSources { get; set; } = true;
    public VendorDownload? Download { get; set; }
    public SourceHints? Hints { get; set; }
    /// <summary>Dependencies an earlier build or VM test found; an update or rebuild keeps them.</summary>
    public List<DependencyInfo> KnownDependencies { get; set; } = [];
    /// <summary>What each source offered when this build was chosen, recorded in App.json.</summary>
    public string? Compared { get; set; }

    public BuildRequest Clone() => (BuildRequest)MemberwiseClone();
}

public sealed record BuildResult(
    string Path, string IntuneWinFile, string DisplayName, string Version, string Technology, string InstallCommand,
    string DetectionStatus, bool PublisherPinned, string InstallContext, IReadOnlyList<string> Dependencies, bool Signed,
    PackageRecord Record);

/// <summary>
/// Builds a verified Intune Win32 package (.intunewin + App.json) from a local MSI/EXE, WinGet or Chocolatey. Fails closed:
/// downloads must match their published hash, the installer must be validly signed unless AllowUnsigned is set,
/// a publisher pin must match exactly, and silent switches are never invented for an unknown technology.
/// </summary>
public sealed class PackageBuilder(IProgressLog? log = null)
{
    private readonly IProgressLog _ui = log ?? NullLog.Instance;

    /// <summary>
    /// Builds the request. For Auto, every source is asked for its newest stable version and the candidates are tried
    /// newest first: a candidate that fails a check (hash, signature, pinned signer, no usable installer) is reported and
    /// the next one is tried, so a bad download never stops the build while a trustworthy source remains.
    /// </summary>
    public async Task<BuildResult> BuildAsync(BuildRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Kind != BuildSourceKind.Auto) return await BuildOneAsync(request, finalAttempt: true, cancellationToken).ConfigureAwait(false);
        var outcome = await new LatestResolver(request.GitHubToken, request.UseVendorSources, _ui).ResolveAsync(request, cancellationToken).ConfigureAwait(false);
        foreach (var problem in outcome.Problems) _ui.Info(problem);
        Exception? last = null;
        for (var i = 0; i < outcome.Candidates.Count; i++)
        {
            var candidate = outcome.Candidates[i];
            var final = i == outcome.Candidates.Count - 1;
            _ui.Info($"Trying {candidate.Text}");
            try
            {
                return await BuildOneAsync(candidate.Request, final, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!final && IsSourceFailure(ex))
            {
                last = ex;
                _ui.Warn($"{candidate.Text} was not used: {ex.Message} Trying the next source.");
            }
        }
        throw last ?? new PackagerException("No source could be built.");
    }

    /// <summary>Failures that belong to one source's download, not to the request or the machine.</summary>
    private static bool IsSourceFailure(Exception ex) => ex switch
    {
        OperationCanceledException => false,
        BuildExistsException or SwitchesNeededException => false,
        UnsignedInstallerException => true,
        PackagerException p => !p.Message.Contains(" free;", StringComparison.Ordinal) && !p.Message.Contains("could not be removed", StringComparison.Ordinal),
        HttpRequestException or IOException => true,
        _ => false,
    };

    private async Task<BuildResult> BuildOneAsync(BuildRequest request, bool finalAttempt, CancellationToken cancellationToken)
    {
        string? buildDir = null;
        var createdBuildDir = false;
        var completed = false;
        using var staging = new TempDirectory();
        var log = new FileLog(staging.Combine("Build-Log.txt"), _ui);
        try
        {
            log.Info($"Win32Packager {AppInfo.Version} on {Environment.MachineName} by {Environment.UserDomainName}\\{Environment.UserName}");
            Files.EnsureFreeSpace(staging.Path, 2L << 30, "Downloading and packaging");
            if (Directory.Exists(request.OutputPath)) Files.EnsureFreeSpace(request.OutputPath, 1L << 30, "The package");
            if (Files.IsSyncedFolder(request.OutputPath))
                log.Warn("The output folder is synced by OneDrive or a similar client, which locks files while they upload. A local folder such as C:\\Packages is more reliable.");

            // ---- 1. Acquire the installer ----------------------------------------------------------
            var meta = new Meta();
            var source = new SourceInfo
            {
                Type = request.Kind == BuildSourceKind.Vendor ? request.Download?.SourceType ?? "url" : request.Kind.ToString().ToLowerInvariant(),
                AppName = request.AppName,
                Compared = request.Compared,
            };
            var vendorUnhashed = false;
            var companions = new List<string>();
            var extraReturnCodes = new List<ReturnCodeEntry>();
            var dependsOn = new List<DependencyInfo>();
            foreach (var known in request.KnownDependencies)
                Dependencies.Merge(dependsOn, new DependencyInfo { Name = known.Name, WinGetId = known.WinGetId, Architecture = known.Architecture, MinimumVersion = known.MinimumVersion, Reason = known.Reason, PackageFolder = known.PackageFolder });
            var hashVerified = false;
            var scopeFinal = request.Scope;
            string installerFile;
            string technology;

            switch (request.Kind)
            {
                case BuildSourceKind.WinGet:
                {
                    var repo = new WinGetRepository(request.GitHubToken, log);
                    var resolved = await repo.ResolveAsync(request.PackageId ?? throw new PackagerException("No WinGet package ID."), request.Version, request.Architecture, request.Scope, request.Locale, cancellationToken).ConfigureAwait(false);
                    log.Info($"Resolved {resolved.Id} {resolved.Version}: {resolved.InstallerType} {resolved.Architecture} ({resolved.InstallerUrl})");
                    installerFile = await repo.DownloadAsync(resolved, staging.Path, cancellationToken).ConfigureAwait(false);
                    hashVerified = true;
                    if (resolved.InstallerType == "zip")
                    {
                        var (nested, others) = WinGetRepository.ExpandNested(installerFile, resolved.NestedInstallerPath ?? throw new PackagerException("The manifest names no installer inside the zip."), staging.Combine("zip"));
                        File.Delete(installerFile);
                        installerFile = nested;
                        companions.AddRange(others);
                        log.Info($"Installer {resolved.NestedInstallerPath} taken from the zip, with {Text.Count(companions.Count, "file")} beside it");
                    }
                    extraReturnCodes.AddRange(resolved.ReturnCodes);
                    foreach (var code in extraReturnCodes) log.Info($"Return code {code.ReturnCode} is treated as {code.Type}, as the WinGet manifest describes");
                    if (resolved.Dependencies.Count > 0)
                    {
                        log.Info($"{resolved.PackageName} needs {string.Join(", ", resolved.Dependencies)}. Each is built as its own package and published as an Intune dependency.");
                        source.Dependencies = [.. resolved.Dependencies];
                        foreach (var (dependencyId, minimum) in resolved.PackageDependencies)
                        {
                            Dependencies.Merge(dependsOn, new DependencyInfo
                            {
                                Name = dependencyId,
                                WinGetId = dependencyId,
                                Architecture = resolved.Architecture is "x86" or "x64" or "arm64" ? resolved.Architecture : request.Architecture,
                                MinimumVersion = minimum,
                                Reason = "Listed in the WinGet manifest",
                            });
                        }
                    }
                    if (resolved.ElevationRequirement == "elevationProhibited" && request.Scope == "machine")
                    {
                        scopeFinal = "user";
                        log.Warn("The installer refuses to run as administrator, so the app installs in user context.");
                    }
                    if (resolved.Scope is "machine" or "user" && resolved.Scope != request.Scope) scopeFinal = resolved.Scope;
                    source.MinimumOSVersion = resolved.MinimumOSVersion;
                    meta.Name = resolved.PackageName;
                    meta.Publisher = resolved.Publisher;
                    meta.Version = resolved.Version;
                    meta.Description = resolved.ShortDescription;
                    meta.InformationUrl = resolved.PublisherUrl;
                    meta.ProductCode = resolved.ProductCode;
                    meta.ArpDisplayName = resolved.DisplayName;
                    meta.ArpDisplayVersion = resolved.DisplayVersion;
                    meta.SilentSwitches = resolved.SilentSwitches;
                    meta.CustomSwitches = resolved.CustomSwitches;
                    meta.Architecture = resolved.Architecture;
                    source.WingetId = resolved.Id;
                    source.WingetVersion = resolved.Version;
                    source.Url = resolved.InstallerUrl;
                    source.ManifestUrl = resolved.ManifestUrl;
                    source.ManifestSha256Verified = true;
                    technology = resolved.EffectiveType switch
                    {
                        "msi" or "wix" => InstallerTechnology.Msi,
                        "exe" => InstallerTechnology.Detect(installerFile),
                        var other => other,
                    };
                    break;
                }
                case BuildSourceKind.Chocolatey:
                {
                    var choco = await new ChocolateyRepository(log).SaveInstallerAsync(request.PackageId ?? throw new PackagerException("No Chocolatey package ID."), request.Version, request.Architecture, staging.Path, cancellationToken).ConfigureAwait(false);
                    installerFile = choco.InstallerFile;
                    hashVerified = true;
                    meta.Name = choco.Title;
                    meta.Publisher = choco.Publisher;
                    meta.Version = choco.Version;
                    meta.Description = choco.Summary;
                    meta.InformationUrl = choco.ProjectUrl;
                    meta.Architecture = choco.Architecture;
                    if (choco.SoftwareName is { Length: > 0 } softwareName)
                    {
                        if (softwareName.IndexOfAny(['*', '?']) >= 0) meta.ArpPattern = softwareName;
                        else meta.ArpDisplayName = softwareName;
                    }
                    source.ChocolateyId = choco.Id;
                    source.ChocolateyVersion = choco.Version;
                    source.Url = choco.Origin;
                    source.PackageUrl = choco.PackageUrl;
                    source.Integrity = "Package SHA-512 from the feed; installer " + choco.Checksum;
                    if (choco.FileType == "msi" || installerFile.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                    {
                        technology = InstallerTechnology.Msi;
                        // Package scripts pass msiexec switches; keep only the extra properties.
                        meta.CustomSwitches = string.Join(' ', choco.SilentArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(a => !MsiexecSwitch().IsMatch(a)));
                    }
                    else
                    {
                        technology = InstallerTechnology.Detect(installerFile);
                        if (choco.SilentArgs.Length > 0) meta.SilentSwitches = choco.SilentArgs;
                    }
                    break;
                }
                case BuildSourceKind.Vendor:
                {
                    var download = request.Download;
                    if (download is null && request.KnownGitHubRepo is { } repo)
                    {
                        download = await new GitHubReleases(request.GitHubToken, log).LatestAsync(repo, request.Architecture, request.AssetPattern, cancellationToken).ConfigureAwait(false)
                            ?? throw new PackagerException($"The latest release of {repo} has no installer for {request.Architecture} Windows.");
                    }
                    if (download is null) throw new PackagerException("No download was given.");
                    if (!Uri.TryCreate(download.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                        throw new PackagerException($"Refusing a non-HTTPS download: {download.Url}");
                    var temp = staging.Combine("download.bin");
                    log.Info($"Downloading {download.Url} ({download.Origin})");
                    await Http.DownloadAsync(download.Url, temp, log, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var kind = InstallerFile.Assert(temp, download.Url);
                    if (kind is not FileKind.Msi and not FileKind.Exe)
                        throw new PackagerException($"The download from {download.Url} is not an MSI or EXE installer (it looks like '{kind.ToString().ToLowerInvariant()}').");
                    var extension = kind == FileKind.Msi ? ".msi" : ".exe";
                    var leaf = download.FileName ?? Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
                    leaf = SafeFileName().Replace(Path.GetFileNameWithoutExtension(leaf), "_").Trim('_', '.', ' ');
                    if (leaf.Length == 0) leaf = "setup";
                    installerFile = staging.Combine(leaf + extension);
                    File.Move(temp, installerFile, overwrite: true);
                    if (download.Sha256 is { Length: > 0 } expected)
                    {
                        var actual = await Files.Sha256Async(installerFile, cancellationToken).ConfigureAwait(false);
                        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                            throw new PackagerException($"The download does not match the SHA-256 published by {download.Origin} (expected {expected}, got {actual}); the file was deleted.");
                        log.Info($"SHA-256 verified against {download.Origin}");
                        hashVerified = true;
                    }
                    else
                    {
                        vendorUnhashed = true;
                        log.Info($"{download.Origin} publishes no hash; the Authenticode signature is the check for this download.");
                    }
                    var hints = request.Hints;
                    meta.Name = download.Name ?? hints?.Name;
                    meta.Publisher = download.Publisher ?? hints?.Publisher;
                    meta.Version = download.Version;
                    meta.Description = hints?.Description;
                    meta.InformationUrl = download.InformationUrl ?? hints?.InformationUrl;
                    meta.Architecture = download.Architecture is null or "neutral" ? null : download.Architecture;
                    meta.ArpPattern = hints?.ArpPattern;
                    source.Url = download.Url;
                    source.VendorOrigin = download.Origin;
                    source.EvergreenName = download.SourceType == "evergreen" ? download.SourceId : null;
                    source.GitHubRepo = download.SourceType == "github" ? download.SourceId : null;
                    source.VendorVersion = download.Version;
                    source.Integrity = hashVerified ? $"SHA-256 published by {download.Origin}" : $"No published hash; trusted by the Authenticode signature";
                    technology = kind == FileKind.Msi ? InstallerTechnology.Msi : InstallerTechnology.Detect(installerFile);
                    if (technology == InstallerTechnology.Msi)
                    {
                        meta.CustomSwitches = download.SilentArgs ?? (hints?.Technology is "msi" or "wix" ? hints.CustomSwitches : null);
                    }
                    else
                    {
                        // Switches from the same vendor's WinGet manifest stay valid while the installer technology is the same.
                        var hintFits = hints?.Technology is { } t && (t == technology || (t == "exe" && technology != InstallerTechnology.Msi));
                        meta.SilentSwitches = download.SilentArgs ?? (hintFits ? hints!.SilentSwitches : null);
                        meta.CustomSwitches = hintFits ? hints!.CustomSwitches : null;
                    }
                    if (hints?.Scope is "user" && request.Scope == "machine" && download.SourceType != "evergreen") scopeFinal = "user";
                    break;
                }
                default:
                {
                    var item = new FileInfo(request.InstallerPath ?? throw new PackagerException("No installer file."));
                    if (!item.Exists) throw new PackagerException($"{item.FullName} was not found.");
                    if (item.Length == 0) throw new PackagerException($"{item.Name} is empty.");
                    installerFile = staging.Combine(item.Name);
                    Files.WithRetry(() => File.Copy(item.FullName, installerFile, overwrite: true));
                    // Files from a browser or email carry the internet zone mark, which can block or prompt on devices.
                    Files.Unblock(installerFile);
                    var kind = InstallerFile.Detect(installerFile);
                    if (kind is not FileKind.Msi and not FileKind.Exe)
                        throw new PackagerException($"{item.Name} is not an MSI or EXE installer (its content looks like '{kind.ToString().ToLowerInvariant()}').");
                    if (!string.IsNullOrWhiteSpace(request.ExpectedSha256))
                    {
                        var actual = await Files.Sha256Async(installerFile, cancellationToken).ConfigureAwait(false);
                        if (!actual.Equals(request.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                            throw new PackagerException($"SHA-256 mismatch. Expected {request.ExpectedSha256}, the file is {actual}.");
                        log.Info("SHA-256 matches the expected value");
                        hashVerified = true;
                    }
                    source.OriginalPath = item.FullName;
                    technology = InstallerTechnology.Detect(installerFile);
                    break;
                }
            }
            if (scopeFinal != request.Scope)
                log.Warn(scopeFinal == "user"
                    ? "The app installs in user context: the vendor publishes only a per-user installer, or the installer refuses to run as administrator."
                    : "The vendor publishes only a machine-wide installer, so the app installs in system context.");

            cancellationToken.ThrowIfCancellationRequested();
            var installerName = Path.GetFileName(installerFile);
            source.FileName = installerName;
            source.Sha256 = await Files.Sha256Async(installerFile, cancellationToken).ConfigureAwait(false);
            source.Technology = technology;
            log.Info($"Installer technology: {technology}");
            if (technology == InstallerTechnology.Msix) throw new PackagerException(InstallerTechnology.For(InstallerTechnology.Msix).Note!);

            // ---- 2. Trust: Authenticode and publisher pin -------------------------------------------
            var signature = Authenticode.Verify(installerFile);
            log.Info($"Signature: {signature.Status}; signer '{signature.CommonName}'; thumbprint {signature.Thumbprint}");
            if (!signature.IsValid && vendorUnhashed)
                throw new UnsignedInstallerException($"The installer is not validly signed: {signature.Status} ({signature.StatusMessage}). A vendor download with no published hash is only built when it carries a valid signature.", hashVerified: false);
            if (!signature.IsValid)
            {
                if (!request.AllowUnsigned)
                {
                    var how = hashVerified
                        ? " Its hash matches the published source, which is the only check winget itself applies to unsigned installers. To build it on that basis, choose Build without signature."
                        : " Build without signature only an installer you have verified another way.";
                    throw new UnsignedInstallerException($"The installer is not validly signed: {signature.Status} ({signature.StatusMessage}).{how}", hashVerified);
                }
                log.Warn("The signature is not valid; continuing because building without a signature was chosen.");
            }
            var pinned = false;
            if (request.ExpectedPublisher.Count > 0)
            {
                if (!signature.IsValid || !Authenticode.MatchesPin(signature, request.ExpectedPublisher))
                    throw new PackagerException($"Signer '{signature.CommonName}' ({signature.Thumbprint}) does not match the pinned publisher '{string.Join("', '", request.ExpectedPublisher)}'.");
                pinned = true;
                log.Info("The signer matches the pinned publisher");
            }
            else if (signature.IsValid)
            {
                log.Warn($"Publisher not pinned. Pin '{signature.CommonName}' for future builds of this app; updates pin it automatically.");
            }
            source.Signature = signature;
            source.PublisherPinned = pinned;

            // ---- 3. Metadata ------------------------------------------------------------------------
            if (technology == InstallerTechnology.Msi)
            {
                var msi = MsiDatabase.ReadInfo(installerFile);
                if (string.IsNullOrEmpty(msi.ProductCode)) throw new PackagerException("The MSI has no ProductCode.");
                meta.Name = Text.FirstValue(meta.Name, msi.ProductName);
                meta.Publisher = Text.FirstValue(meta.Publisher, msi.Manufacturer);
                meta.Version = Text.FirstValue(msi.ProductVersion, meta.Version);
                meta.ProductCode = msi.ProductCode;
                meta.Architecture ??= msi.Architecture;
                if (msi.ALLUSERS is not "1" and not "2" && scopeFinal == "machine")
                    log.Warn("The MSI does not set ALLUSERS and can install per-user. Add ALLUSERS=1 to the install arguments if the VM test shows a per-user install.");
                source.Msi = msi;
            }
            else
            {
                var exe = ExeVersionInfo.Read(installerFile);
                meta.Name = Text.FirstValue(meta.Name, exe.ProductName);
                meta.Publisher = Text.FirstValue(meta.Publisher, exe.CompanyName);
                meta.Version = Text.FirstValue(meta.Version, exe.ProductVersion, exe.FileVersion);
            }
            var name = Text.FirstValue(request.DisplayName, meta.Name) ?? throw new PackagerException("Could not determine the application name. Enter a display name.");
            var vendor = Text.FirstValue(request.Publisher, meta.Publisher) ?? throw new PackagerException("Could not determine the publisher. Enter a publisher.");
            var finalVersion = Text.FirstValue(request.AppVersion, meta.Version) ?? throw new PackagerException("Could not determine the version. Enter a version.");
            var architecture = request.ArchitectureExplicit || meta.Architecture is null or "neutral" ? request.Architecture : meta.Architecture;
            log.Info($"Application: {name} | Publisher: {vendor} | Version: {finalVersion} | Architecture: {architecture}");

            // ---- 4. Commands and detection ----------------------------------------------------------
            var defaults = InstallerTechnology.For(technology);
            var uninstallVerified = true;
            string installArguments, uninstallArguments, installCommand, uninstallCommand;
            DetectionInfo detection;
            if (technology == InstallerTechnology.Msi)
            {
                installArguments = request.InstallArgs ?? ("/qn /norestart " + meta.CustomSwitches).Trim();
                uninstallArguments = request.UninstallArgs ?? "/qn /norestart";
                installCommand = $"msiexec /i \"{installerName}\" {installArguments}".Trim();
                uninstallCommand = $"msiexec /x {meta.ProductCode} {uninstallArguments}".Trim();
                detection = new DetectionInfo { Type = "msiProductCode", Status = "Confirmed", ProductCode = meta.ProductCode, ProductVersion = finalVersion, Source = "MSI ProductCode" };
            }
            else
            {
                if (request.InstallArgs is not null) installArguments = request.InstallArgs;
                else if (meta.SilentSwitches is { Length: > 0 }) installArguments = (meta.SilentSwitches + " " + meta.CustomSwitches).Trim();
                else if (defaults.Supported) installArguments = (defaults.Install + " " + meta.CustomSwitches).Trim();
                else
                {
                    var hint = defaults.Note ?? "Silent switches for this installer are not known.";
                    if (defaults.SuggestInstall is not null) hint += $" Try the install arguments '{defaults.SuggestInstall}' and confirm with the VM test.";
                    throw new SwitchesNeededException(hint, defaults.SuggestInstall, defaults.SuggestUninstall);
                }
                if (request.InstallArgs is null)
                {
                    foreach (var quirk in InstallerTechnology.Quirks)
                    {
                        if (Regex.IsMatch(name, quirk.NamePattern) && technology == quirk.Technology && !Regex.IsMatch(installArguments, quirk.PresentPattern))
                        {
                            installArguments = (installArguments + " " + quirk.Add).Trim();
                            log.Info(quirk.Note);
                        }
                    }
                }
                if (request.UninstallArgs is not null) uninstallArguments = request.UninstallArgs;
                else if (defaults.Supported) uninstallArguments = defaults.Uninstall ?? string.Empty;
                else
                {
                    uninstallArguments = string.Empty;
                    uninstallVerified = false;
                    log.Warn("No known uninstall switches; uninstall relies on the registry QuietUninstallString. Confirm with the VM test or enter uninstall arguments.");
                }

                string pattern, status, detectionSource;
                if (!string.IsNullOrWhiteSpace(request.DetectionDisplayName)) { pattern = request.DetectionDisplayName; status = "Confirmed"; detectionSource = "Detection display name"; }
                else if (meta.ArpPattern is not null) { pattern = meta.ArpPattern; status = "Manifest"; detectionSource = request.Kind == BuildSourceKind.Vendor ? "WinGet Apps and Features name (earlier version)" : "Chocolatey softwareName"; }
                else if (meta.ArpDisplayName is not null)
                {
                    pattern = Text.DisplayNamePattern(meta.ArpDisplayName, Text.FirstValue(meta.ArpDisplayVersion, finalVersion));
                    status = meta.ArpDisplayVersion is null ? "Guessed" : "Manifest";
                    detectionSource = "WinGet AppsAndFeaturesEntries";
                }
                else { pattern = Text.EscapeWildcard(name) + "*"; status = "Guessed"; detectionSource = "Application name"; }
                var minimumVersion = Text.FirstValue(request.DetectionMinimumVersion, meta.ArpDisplayVersion, finalVersion) ?? string.Empty;
                if (status == "Guessed")
                    log.Warn($"The detection rule is a guess ('{pattern}' >= {minimumVersion}). Run the VM test with 'Learn detection' before publishing.");
                installCommand = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\\install.ps1";
                uninstallCommand = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\\uninstall.ps1";
                detection = new DetectionInfo { Type = "script", Status = status, ScriptFile = "Detection.ps1", DisplayNamePattern = pattern, MinimumVersion = minimumVersion, Source = detectionSource };
            }
            log.Info($"Install:   {installCommand}");
            log.Info($"Uninstall: {uninstallCommand}");

            // ---- 5. Build folder --------------------------------------------------------------------
            var outputRoot = Path.GetFullPath(request.OutputPath);
            buildDir = Path.Combine(outputRoot, $"{Text.SafeName(vendor)}_{Text.SafeName(name)}_{Text.SafeName(finalVersion)}");
            if (Directory.Exists(buildDir))
            {
                if (!request.Force) throw new BuildExistsException(buildDir);
                Files.DeleteDirectory(buildDir);
                if (Directory.Exists(buildDir)) throw new PackagerException($"The existing build folder could not be removed (a file in it is in use): {buildDir}");
            }
            var sourceDir = Path.Combine(buildDir, "Source");
            Directory.CreateDirectory(sourceDir);
            createdBuildDir = true;
            var installerTarget = Path.Combine(sourceDir, installerName);
            Files.WithRetry(() => File.Move(installerFile, installerTarget));
            foreach (var companion in companions)
            {
                if (Directory.Exists(companion)) Files.CopyDirectory(companion, Path.Combine(sourceDir, Path.GetFileName(companion)));
                else File.Copy(companion, Path.Combine(sourceDir, Path.GetFileName(companion)), overwrite: true);
            }
            foreach (var additional in request.AdditionalFiles.Where(f => !string.IsNullOrWhiteSpace(f)))
            {
                if (Directory.Exists(additional)) Files.CopyDirectory(additional, Path.Combine(sourceDir, Path.GetFileName(additional.TrimEnd('\\'))));
                else if (File.Exists(additional)) File.Copy(additional, Path.Combine(sourceDir, Path.GetFileName(additional)), overwrite: true);
                else throw new PackagerException($"Additional file not found: {additional}");
                log.Info($"Added {Path.GetFileName(additional.TrimEnd('\\'))} to Source");
            }
            var contentBytes = Files.FolderSize(sourceDir);
            if (contentBytes > 30L << 30) throw new PackagerException($"The content is {Text.Bytes(contentBytes)}; Intune accepts Win32 apps up to 30 GB.");
            Files.EnsureFreeSpace(outputRoot, (long)(contentBytes * 1.2) + (200L << 20), "The .intunewin");

            var scripts = new List<string>();
            if (technology != InstallerTechnology.Msi)
            {
                var installScript = Path.Combine(sourceDir, "install.ps1");
                var uninstallScript = Path.Combine(sourceDir, "uninstall.ps1");
                var detectionScript = Path.Combine(buildDir, "Detection.ps1");
                Files.WriteUtf8Bom(installScript, ScriptTemplates.Install(name, installerName, installArguments, detection.DisplayNamePattern!));
                Files.WriteUtf8Bom(uninstallScript, ScriptTemplates.Uninstall(name, detection.DisplayNamePattern!, technology, uninstallArguments));
                Files.WriteUtf8Bom(detectionScript, ScriptTemplates.Detection(name, detection.DisplayNamePattern!, detection.MinimumVersion ?? string.Empty));
                scripts.AddRange([installScript, uninstallScript, detectionScript]);
            }
            var signed = false;
            if (!string.IsNullOrWhiteSpace(request.SigningCertificateThumbprint) && scripts.Count > 0)
            {
                await ScriptSigner.SignAsync(scripts, request.SigningCertificateThumbprint, request.TimestampServer, log, cancellationToken).ConfigureAwait(false);
                signed = true;
            }

            string? logoFile = null;
            if (!string.IsNullOrWhiteSpace(request.LogoPath))
            {
                var extension = Path.GetExtension(request.LogoPath).ToLowerInvariant();
                if (extension is not ".png" and not ".jpg" and not ".jpeg") throw new PackagerException("The logo must be PNG or JPEG.");
                logoFile = "logo" + extension;
                File.Copy(request.LogoPath, Path.Combine(buildDir, logoFile), overwrite: true);
            }
            else if (!request.NoAutoIcon)
            {
                if (InstallerIcon.TrySavePng(installerTarget, Path.Combine(buildDir, "logo.png"), log))
                {
                    logoFile = "logo.png";
                    log.Info("App icon taken from the installer");
                }
                else
                {
                    log.Info("The installer carries no icon; no app icon set");
                }
            }

            // ---- 6. .intunewin -----------------------------------------------------------------------
            var intuneWinName = $"{Text.SafeName(name)}_{Text.SafeName(finalVersion)}.intunewin";
            log.Progress("Encrypting the package");
            var package = await Task.Run(() => IntuneWin.Create(sourceDir, installerName, Path.Combine(buildDir, intuneWinName), name, source.Msi, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
            log.Info($"Created {intuneWinName} ({Text.Bytes(new FileInfo(package.OutputFile).Length)}, SHA-256 {package.Sha256}); self-check passed");

            // ---- 7. App.json --------------------------------------------------------------------------
            // The choices this build was made with, so an update rebuilds the newer version the same way.
            var parameters = new BuildParameters
            {
                Architecture = request.ArchitectureExplicit ? request.Architecture : null,
                Scope = request.Scope,
                Locale = request.Locale,
                DisplayName = request.DisplayName,
                Publisher = request.Publisher,
                Description = request.Description,
                InstallArgs = request.InstallArgs,
                UninstallArgs = request.UninstallArgs,
                DetectionDisplayName = request.DetectionDisplayName,
                AllowUnsigned = request.AllowUnsigned ? true : null,
                NoAutoIcon = request.NoAutoIcon ? true : null,
            };
            if (pinned) parameters.ExpectedPublisher = [.. request.ExpectedPublisher];
            else if (signature.IsValid && signature.CommonName is { Length: > 0 } signerName) parameters.ExpectedPublisher = [signerName];
            var record = new PackageRecord
            {
                Folder = buildDir,
                DisplayName = name,
                Publisher = vendor,
                DisplayVersion = finalVersion,
                Description = Text.FirstValue(request.Description, meta.Description, name),
                InformationUrl = meta.InformationUrl,
                IntuneWinFile = intuneWinName,
                SetupFile = installerName,
                InstallCommandLine = installCommand,
                UninstallCommandLine = uninstallCommand,
                InstallArguments = installArguments,
                UninstallArguments = uninstallArguments,
                InstallContext = scopeFinal == "machine" ? "system" : "user",
                ReturnCodes = [.. ReturnCodeEntry.Standard, .. extraReturnCodes],
                Architecture = architecture,
                Detection = detection,
                UninstallVerified = uninstallVerified,
                ScriptsSigned = signed,
                LogoFile = logoFile,
                Source = source,
                Build = new BuildInfo
                {
                    BuiltAtUtc = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                    BuiltBy = $"{Environment.UserDomainName}\\{Environment.UserName}",
                    BuiltOn = Environment.MachineName,
                    IntuneWinSha256 = package.Sha256,
                },
                BuildParameters = parameters,
                DependsOn = dependsOn,
            };
            record.Save();
            log.Info($"Package ready: {buildDir}");
            File.Copy(log.Path, Path.Combine(buildDir, "Build-Log.txt"), overwrite: true);
            completed = true;
            return new BuildResult(buildDir, package.OutputFile, name, finalVersion, technology, installCommand, detection.Status, pinned,
                record.InstallContext, source.Dependencies ?? [], signature.IsValid, record);
        }
        catch (Exception ex)
        {
            log.Error("FAILED: " + (ex is OperationCanceledException ? "stopped by the user" : ex.Message));
            if (finalAttempt) try
            {
                Directory.CreateDirectory(request.OutputPath);
                var failedLog = Path.Combine(request.OutputPath, $"Win32Packager-failed-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                File.Copy(log.Path, failedLog, overwrite: true);
                _ui.Warn($"Build failed; log kept at {failedLog}");
            }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException) { }
            throw;
        }
        finally
        {
            // Never leave a half-built package that could be mistaken for a good one.
            if (createdBuildDir && !completed && buildDir is not null) Files.DeleteDirectory(buildDir);
        }
    }

    private sealed class Meta
    {
        public string? Name, Publisher, Version, Description, InformationUrl, ProductCode, ArpDisplayName, ArpDisplayVersion, SilentSwitches, CustomSwitches, Architecture, ArpPattern;
    }

    private static Regex MsiexecSwitch() => new(@"^(?i)(/qn|/quiet|/passive|/norestart|/qb!?-?|/i|/x)$");

    private static Regex SafeFileName() => new(@"[^A-Za-z0-9._()+ -]");
}

/// <summary>The installer technology has no proven silent switches; the UI offers the suggested ones for the VM test to confirm.</summary>
public sealed class SwitchesNeededException(string message, string? suggestInstall, string? suggestUninstall) : PackagerException(message)
{
    public string? SuggestInstall { get; } = suggestInstall;
    public string? SuggestUninstall { get; } = suggestUninstall;
}

/// <summary>A build of this version already exists; the UI offers to replace it.</summary>
public sealed class BuildExistsException(string folder) : PackagerException($"This version is already built: {folder}. Replace it, or open it in the Library.")
{
    public string Folder { get; } = folder;
}
