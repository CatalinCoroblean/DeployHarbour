using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using Win32Packager.Core.Common;
using Win32Packager.Core.Net;

namespace Win32Packager.Core.Sources;

public sealed record ChocolateyEntry(
    string Id, string Title, string Version, string Summary, string Authors, string ProjectUrl,
    string PackageHash, string HashAlgorithm, long DownloadCount, string DownloadUrl);

public sealed class ChocolateyInstaller
{
    public required string InstallerFile { get; init; }
    public required string Id { get; init; }
    public required string Version { get; init; }
    public string? Title { get; init; }
    public string? Publisher { get; init; }
    public string? Summary { get; init; }
    public string? ProjectUrl { get; init; }
    public string FileType { get; init; } = string.Empty;
    public string SilentArgs { get; init; } = string.Empty;
    public string? SoftwareName { get; init; }
    public string? Architecture { get; init; }
    public required string Origin { get; init; }
    public required string Checksum { get; init; }
    public required string PackageUrl { get; init; }
}

/// <summary>
/// The Chocolatey community repository as a second source, for apps that are not in WinGet.
/// Trust: the .nupkg is checked against the SHA-512 the feed publishes; an installer it downloads is checked
/// against the checksum in the package script; the installer must still pass the Authenticode check and the
/// publisher pin. The package script is never run.
/// </summary>
public sealed partial class ChocolateyRepository(IProgressLog? log = null)
{
    private const string Api = "https://community.chocolatey.org/api/v2";
    private readonly IProgressLog _log = log ?? NullLog.Instance;

    private async Task<string?> FeedAsync(string uri, CancellationToken cancellationToken)
    {
        try
        {
            return await Http.GetStringAsync(uri, _log, allowNotFound: true, timeout: TimeSpan.FromSeconds(120), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.Forbidden)
        {
            throw new PackagerException("The Chocolatey community repository is rate-limiting requests from this address. Wait a few minutes and try again.", ex);
        }
    }

    /// <summary>Atom/OData v2 feed or single entry to package entries. Unapproved packages are dropped.</summary>
    internal static IReadOnlyList<ChocolateyEntry> ParseFeed(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        var doc = new XmlDocument { XmlResolver = null };
        using (var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            doc.Load(reader);
        var ns = new XmlNamespaceManager(doc.NameTable);
        ns.AddNamespace("a", "http://www.w3.org/2005/Atom");
        ns.AddNamespace("d", "http://schemas.microsoft.com/ado/2007/08/dataservices");
        ns.AddNamespace("m", "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata");
        var result = new List<ChocolateyEntry>();
        foreach (XmlNode entry in doc.SelectNodes("//a:entry", ns)!)
        {
            string Get(string path) => entry.SelectSingleNode(path, ns)?.InnerText ?? string.Empty;
            var approved = Get("m:properties/d:IsApproved");
            var status = Get("m:properties/d:PackageStatus");
            if (approved == "false" || (status.Length > 0 && status != "Approved")) continue;
            _ = long.TryParse(Get("m:properties/d:DownloadCount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var downloads);
            var content = entry.SelectSingleNode("a:content", ns) as XmlElement;
            result.Add(new ChocolateyEntry(
                Get("a:title"), Get("m:properties/d:Title"), Get("m:properties/d:Version"), Get("m:properties/d:Summary"),
                Get("a:author/a:name"), Get("m:properties/d:ProjectUrl"), Get("m:properties/d:PackageHash"),
                Get("m:properties/d:PackageHashAlgorithm"), downloads, content?.GetAttribute("src") ?? string.Empty));
        }
        return result;
    }

    public async Task<IReadOnlyList<ChocolateyEntry>> SearchAsync(string query, int top = 30, CancellationToken cancellationToken = default)
    {
        var term = query.Replace("'", "''", StringComparison.Ordinal).Trim();
        var uri = $"{Api}/Search()?$filter=IsLatestVersion&searchTerm='{Uri.EscapeDataString(term)}'&targetFramework=''&includePrerelease=false&$top={top}";
        var xml = await FeedAsync(uri, cancellationToken).ConfigureAwait(false);
        return xml is null ? [] : ParseFeed(xml).OrderByDescending(e => e.DownloadCount).ToList();
    }

    /// <summary>The latest approved version of a package, or the given version.</summary>
    public async Task<ChocolateyEntry> GetEntryAsync(string id, string? version = null, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(version))
        {
            var xml = await FeedAsync($"{Api}/Packages(Id='{Uri.EscapeDataString(id)}',Version='{Uri.EscapeDataString(version)}')", cancellationToken).ConfigureAwait(false);
            return (xml is null ? null : ParseFeed(xml).FirstOrDefault())
                ?? throw new PackagerException($"Chocolatey package '{id}' version {version} was not found or is not approved.");
        }
        var found = await SearchAsync(id, 50, cancellationToken).ConfigureAwait(false);
        return found.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new PackagerException($"Chocolatey package '{id}' was not found or has no approved version.");
    }

    internal static Dictionary<string, string> ParseNuspec(string xml)
    {
        var doc = new XmlDocument { XmlResolver = null };
        using (var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            doc.Load(reader);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "id", "version", "title", "authors", "summary", "description", "projectUrl", "iconUrl" })
            result[name] = doc.SelectSingleNode($"//*[local-name()='metadata']/*[local-name()='{name}']")?.InnerText.Trim() ?? string.Empty;
        return result;
    }

    public static (string Algorithm, string Expected, string Actual, bool Passed) VerifyChecksum(string path, string expected, string? type)
    {
        var algorithm = !string.IsNullOrWhiteSpace(type) ? type.ToLowerInvariant()
            : expected.Length switch { 128 => "sha512", 64 => "sha256", 40 => "sha1", _ => "md5" };
        using var stream = Files.OpenReadShared(path);
#pragma warning disable CA5350, CA5351 // MD5/SHA-1 are only compared against what the package publishes; the signature check is the control.
        var hash = algorithm switch
        {
            "md5" => MD5.HashData(stream),
            "sha1" => SHA1.HashData(stream),
            "sha256" => SHA256.HashData(stream),
            "sha512" => SHA512.HashData(stream),
            _ => throw new PackagerException($"Unknown checksum type '{type}'."),
        };
#pragma warning restore CA5350, CA5351
        var actual = Convert.ToHexString(hash);
        return (algorithm, expected.ToUpperInvariant(), actual, actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Extracts the .nuspec and tools\ only, refusing any entry that would land outside the destination.</summary>
    internal static void ExpandPackage(string nupkg, string destination)
    {
        var root = Path.GetFullPath(destination).TrimEnd('\\') + "\\";
        using var zip = ZipFile.OpenRead(nupkg);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var name = Uri.UnescapeDataString(entry.FullName).Replace('/', '\\');
            if (!name.StartsWith("tools\\", StringComparison.OrdinalIgnoreCase) && !NuspecAtRoot().IsMatch(name)) continue;
            var target = Path.GetFullPath(Path.Combine(root, name));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new PackagerException($"Package entry '{entry.FullName}' points outside the package folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>Downloads a Chocolatey package, verifies it, and puts its installer in <paramref name="destination"/>.</summary>
    public async Task<ChocolateyInstaller> SaveInstallerAsync(string id, string? version, string architecture, string destination, CancellationToken cancellationToken = default)
    {
        var entry = await GetEntryAsync(id, version, cancellationToken).ConfigureAwait(false);
        if (!Uri.TryCreate(entry.DownloadUrl, UriKind.Absolute, out var packageUri) || packageUri.Scheme != Uri.UriSchemeHttps)
            throw new PackagerException($"The Chocolatey feed gave no HTTPS download for {id}.");

        using var work = new TempDirectory();
        var nupkg = work.Combine($"{Text.SafeName(entry.Id)}.{entry.Version}.nupkg");
        _log.Info($"Downloading Chocolatey package {entry.Id} {entry.Version}");
        await Http.DownloadAsync(entry.DownloadUrl, nupkg, _log, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (InstallerFile.Detect(nupkg) != FileKind.Zip) throw new PackagerException($"The Chocolatey download for {entry.Id} is not a package (the feed returned something else).");
        if (!entry.HashAlgorithm.Equals("SHA512", StringComparison.OrdinalIgnoreCase) || entry.PackageHash.Length == 0)
            throw new PackagerException($"The feed gave no SHA-512 for {entry.Id} {entry.Version}.");
        string actualPackageHash;
        await using (var stream = Files.OpenReadShared(nupkg))
            actualPackageHash = Convert.ToBase64String(await SHA512.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (actualPackageHash != entry.PackageHash)
            throw new PackagerException($"The downloaded package does not match the SHA-512 published by the feed. Expected {entry.PackageHash}, got {actualPackageHash}.");
        _log.Info("Chocolatey package SHA-512 matches the feed");

        var expanded = work.Combine("pkg");
        ExpandPackage(nupkg, expanded);
        var nuspecFile = Directory.EnumerateFiles(expanded, "*.nuspec").FirstOrDefault() ?? throw new PackagerException("The package has no .nuspec.");
        var nuspec = ParseNuspec(await File.ReadAllTextAsync(nuspecFile, cancellationToken).ConfigureAwait(false));
        var tools = Path.Combine(expanded, "tools");
        var scriptFile = Path.Combine(tools, "chocolateyInstall.ps1");
        if (!File.Exists(scriptFile))
            throw new PackagerException($"{entry.Id} has no install script; it is a metapackage or depends on other packages. Search for the app's own package.");
        var info = ChocolateyScript.Read(await File.ReadAllTextAsync(scriptFile, cancellationToken).ConfigureAwait(false), tools, entry.Version, entry.Id);
        string[] portable = ["Install-ChocolateyZipPackage", "Install-ChocolateyPortable", "Get-ChocolateyUnzip"];
        string[] installing = ["Install-ChocolateyPackage", "Install-ChocolateyInstallPackage"];
        if (info.Commands.Any(c => Array.IndexOf(portable, c) >= 0) && !info.Commands.Any(c => Array.IndexOf(installing, c) >= 0))
            throw new PackagerException($"{entry.Id} is a portable (zip) package, not an installer. Look for another package of the app.");

        var want64 = architecture != "x86";
        string? installer = null;
        string? chosenArch = null;
        string origin, checksumNote;

        // 1. Installer inside the package.
        foreach (var candidate in want64 ? new[] { info.File64, info.File } : new[] { info.File, info.File64 })
        {
            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
            {
                installer = candidate;
                chosenArch = candidate == info.File64 ? "x64" : null;
                break;
            }
        }
        if (installer is null && info.Url is null && info.Url64 is null && Directory.Exists(tools))
        {
            var files = Directory.EnumerateFiles(tools, "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                .Where(f => !ShimOr7z().IsMatch(Path.GetFileName(f)))
                .ToList();
            var pick = files.FirstOrDefault(f => Is64BitName(Path.GetFileName(f)) == want64) ?? files.FirstOrDefault();
            if (pick is not null)
            {
                installer = pick;
                chosenArch = Is64BitName(Path.GetFileName(pick)) ? "x64" : null;
            }
        }

        if (installer is not null)
        {
            origin = "embedded in the Chocolatey package";
            checksumNote = "covered by the package SHA-512";
        }
        else
        {
            // 2. Installer downloaded from the vendor address in the script.
            var url = want64 && info.Url64 is not null ? info.Url64 : info.Url;
            var isUrl64 = url is not null && url == info.Url64;
            var checksum = isUrl64 ? info.Checksum64 : info.Checksum;
            var checksumType = isUrl64 ? info.ChecksumType64 ?? info.ChecksumType : info.ChecksumType;
            if (url is null && info.Url64 is not null) { url = info.Url64; isUrl64 = true; checksum = info.Checksum64; checksumType = info.ChecksumType64; }
            if (url is null) throw new PackagerException($"Could not read an installer location from the {entry.Id} package script; it builds it at run time. Use the vendor's installer file.");
            if (string.IsNullOrEmpty(checksum)) throw new PackagerException($"The {entry.Id} package gives no checksum for {url}, so the download cannot be verified.");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new PackagerException($"Refusing installer URL {url}.");
            var type = (info.FileType ?? string.Empty).ToLowerInvariant();
            var extension = type switch { "msi" => ".msi", "exe" => ".exe", _ => Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() };
            if (extension is not ".msi" and not ".exe") throw new PackagerException($"{entry.Id} installs a '{type}' file, which is not an MSI or EXE installer.");
            var name = SafeFileChars().Replace(Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(uri.AbsolutePath)), "_");
            if (string.IsNullOrWhiteSpace(name)) name = "setup";
            installer = work.Combine(name + extension);
            _log.Info($"Downloading {url}");
            await Http.DownloadAsync(url, installer, _log, cancellationToken: cancellationToken).ConfigureAwait(false);
            InstallerFile.Assert(installer, url, extension == ".msi" ? FileKind.Msi : FileKind.Exe);
            var check = VerifyChecksum(installer, checksum, checksumType);
            if (!check.Passed) throw new PackagerException($"Checksum mismatch for {url}. Package: {check.Expected} ({check.Algorithm}), downloaded: {check.Actual}.");
            if (check.Algorithm is "md5" or "sha1") _log.Warn($"The package only gives a {check.Algorithm} checksum; the Authenticode signature check is the main control for this installer.");
            if (uri.Scheme == Uri.UriSchemeHttp) _log.Warn($"The vendor address is HTTP; integrity rests on the {check.Algorithm} checksum and the signature check.");
            origin = url;
            checksumNote = $"{check.Algorithm} verified against the package script";
            chosenArch = isUrl64 ? "x64" : null;
        }

        var target = Path.Combine(destination, Path.GetFileName(installer));
        Files.WithRetry(() => File.Copy(installer, target, overwrite: true));
        _log.Info($"Installer {Path.GetFileName(target)} ({origin}; {checksumNote})");
        chosenArch ??= info.Url64 is not null || info.File64 is not null ? "x86" : null;
        return new ChocolateyInstaller
        {
            InstallerFile = target,
            Id = entry.Id,
            Version = entry.Version,
            Title = Text.FirstValue(nuspec["title"], entry.Title),
            Publisher = nuspec["authors"].Split(',')[0].Trim(),
            Summary = Text.FirstValue(nuspec["summary"], entry.Summary),
            ProjectUrl = Text.FirstValue(nuspec["projectUrl"], entry.ProjectUrl),
            FileType = (info.FileType ?? string.Empty).ToLowerInvariant(),
            SilentArgs = ChocolateyScript.RemoveLogArguments(info.SilentArgs),
            SoftwareName = info.SoftwareName,
            Architecture = chosenArch,
            Origin = origin,
            Checksum = checksumNote,
            PackageUrl = entry.DownloadUrl,
        };
    }

    private static bool Is64BitName(string name) => Bit64Name().IsMatch(name);

    [GeneratedRegex(@"(x64|win64|amd64|64[-_ ]?bit|_64\b|-64\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Bit64Name();

    [GeneratedRegex(@"^(shim|7z)", RegexOptions.IgnoreCase)]
    private static partial Regex ShimOr7z();

    [GeneratedRegex(@"^[^\\]+\.nuspec$", RegexOptions.IgnoreCase)]
    private static partial Regex NuspecAtRoot();

    [GeneratedRegex(@"[^A-Za-z0-9._()+ -]")]
    private static partial Regex SafeFileChars();
}
