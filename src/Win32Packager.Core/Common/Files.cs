using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Win32Packager.Core.Common;

/// <summary>File-system work that real machines make awkward: locks from antivirus and OneDrive, full disks, half-written files.</summary>
public static partial class Files
{
    public static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Upper-case hex SHA-256, the form App.json and WinGet manifests use.</summary>
    public static string Sha256(string path)
    {
        using var stream = OpenReadShared(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static async Task<string> Sha256Async(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = OpenReadShared(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    public static FileStream OpenReadShared(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    /// <summary>Windows PowerShell 5.1 reads BOM-less files as ANSI, which corrupts non-ASCII names, so scripts get a BOM.</summary>
    public static void WriteUtf8Bom(string path, string content) => WithRetry(() => File.WriteAllText(path, content, Utf8Bom));

    /// <summary>Writes JSON to a temporary file, then swaps it in, so a crash never leaves half a settings file.</summary>
    public static void SaveJsonAtomic<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json), Utf8NoBom);
        WithRetry(() =>
        {
            if (!File.Exists(path)) { File.Move(temp, path); return; }
            try { File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true); }
            catch (PlatformNotSupportedException) { File.Copy(temp, path, overwrite: true); File.Delete(temp); }
        });
    }

    public static T? LoadJson<T>(string path)
    {
        if (!File.Exists(path)) return default;
        using var stream = OpenReadShared(path);
        return JsonSerializer.Deserialize<T>(stream, Json);
    }

    /// <summary>Antivirus, indexing and OneDrive briefly lock files that were just written; retry such operations.</summary>
    public static void WithRetry(Action action, int attempts = 5)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
            {
                Thread.Sleep(400 * attempt);
            }
        }
    }

    public static T WithRetry<T>(Func<T> action, int attempts = 5)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
            {
                Thread.Sleep(400 * attempt);
            }
        }
    }

    /// <summary>Throws when a drive has less free space than the step needs. UNC shares are skipped: they do not report free space reliably.</summary>
    public static void EnsureFreeSpace(string path, long requiredBytes, string purpose)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (ArgumentException) { return; }
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
        {
            throw new PackagerException(
                $"{root} has {Text.Bytes(drive.AvailableFreeSpace)} free; {purpose} needs {Text.Bytes(requiredBytes)}. Free up space or choose another folder.");
        }
    }

    /// <summary>OneDrive and similar clients upload and lock files while a package is built.</summary>
    public static bool IsSyncedFolder(string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var variable in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
        {
            var root = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrEmpty(root) && full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return SyncedFolderName().IsMatch(full);
    }

    /// <summary>Total size of every file under a folder.</summary>
    public static long FolderSize(string path)
        => new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    public static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            WithRetry(() => File.Copy(file, target, overwrite: true));
        }
    }

    public static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            WithRetry(() => Directory.Delete(path, recursive: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* temp folders are best effort */ }
    }

    /// <summary>Removes the internet zone mark (Zone.Identifier stream) from files downloaded by a browser or email client.</summary>
    public static void Unblock(string path)
    {
        try { File.Delete(path + ":Zone.Identifier"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
    }

    [GeneratedRegex(@"\\(OneDrive|Dropbox|Google Drive|iCloudDrive)( - [^\\]+)?\\", RegexOptions.IgnoreCase)]
    private static partial Regex SyncedFolderName();
}

/// <summary>A temporary folder that is deleted on dispose.</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Win32Packager", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose() => Files.DeleteDirectory(Path);
}

/// <summary>An error whose message is written for the person using the tool, not for a developer.</summary>
public class PackagerException : Exception
{
    public PackagerException() { }
    public PackagerException(string message) : base(message) { }
    public PackagerException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>An installer is not validly signed. The UI offers "Build without signature" when the hash was verified.</summary>
public sealed class UnsignedInstallerException(string message, bool hashVerified) : PackagerException(message)
{
    public bool HashVerified { get; } = hashVerified;
}
