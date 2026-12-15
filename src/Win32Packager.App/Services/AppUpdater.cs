using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Win32Packager.Core.Common;
using Win32Packager.Core.Inspection;
using Win32Packager.Core.Updating;

namespace Win32Packager.App.Services;

internal sealed record PreparedAppUpdate(string Folder, string Hash, bool IsSigned) : IDisposable
{
    public string FilePath => Path.Combine(Folder, ReleaseManifest.Executable);

    public void Dispose()
    {
        try { Directory.Delete(Folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>One compiled update channel; network transport never chooses which edition to install.</summary>
internal static class AppUpdater
{
    internal const string ApplyFlag = "--apply-deployharbour-update";
    private const string HelperFile = "apply-update.exe";
#if DEPLOYHARBOUR_PUBLIC_UPDATE
    public static bool IsPublicEdition => true;
    public static string ChannelLabel => "PUBLIC CHANNEL · GitHub account not required";
    public static string ChannelHint => "Checks the public DeployHarbour release feed without signing in.";
    private static string ProductIdentity => "DeployHarbour Public";
#else
    public static bool IsPublicEdition => false;
    public static string ChannelLabel => "PRIVATE CHANNEL · GitHub CLI sign-in";
    public static string ChannelHint => "Checks the private release feed using your existing GitHub CLI sign-in.";
    private static string ProductIdentity => AppInfo.Name;
#endif
    private static string StageRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppInfo.Name,
        IsPublicEdition ? "Updates-public" : "Updates");

    internal static void VerifyCurrentIdentityForSelfTest()
    {
        if (!Version.TryParse(AppInfo.Version, out var version)) throw new InvalidOperationException("The app version could not be read.");
        VerifyIdentity(CurrentExecutable(), version);
    }

    public static async Task<AppRelease?> CheckAsync(bool includePreviews, CancellationToken token)
    {
        if (!Version.TryParse(AppInfo.Version, out var current)) throw new PackagerException("The installed app version could not be read.");
#if DEPLOYHARBOUR_PUBLIC_UPDATE
        try { return await new PublicReleaseClient().CheckAsync(current, includePreviews, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new PackagerException("GitHub did not finish the public update check in time."); }
#else
        var json = await RunGhAsync(["api", "--hostname", "github.com", "repos/CatalinCoroblean/Win32Packager/releases?per_page=50"], token).ConfigureAwait(false);
        return ReleaseManifest.Choose(json, current, includePreviews);
#endif
    }

    public static async Task<PreparedAppUpdate> DownloadAsync(AppRelease release, CancellationToken token)
    {
        var current = CurrentExecutable();
        CleanupOldStages();
        var folder = Directory.CreateDirectory(Path.Combine(StageRoot, Guid.NewGuid().ToString("N"))).FullName;
        var staged = new PreparedAppUpdate(folder, string.Empty, false);
        try
        {
#if DEPLOYHARBOUR_PUBLIC_UPDATE
            try { await new PublicReleaseClient().DownloadAsync(release, folder, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new PackagerException("GitHub did not finish the public update download in time."); }
#else
            await RunGhAsync(["release", "download", release.Tag, "--repo", ReleaseManifest.Repository, "--pattern", ReleaseManifest.Executable,
                "--pattern", ReleaseManifest.Checksum, "--dir", folder], token).ConfigureAwait(false);
#endif
            var checksumFile = Path.Combine(folder, ReleaseManifest.Checksum);
            if (!File.Exists(checksumFile) || new FileInfo(checksumFile).Length > 1024) throw new PackagerException("No valid release checksum was downloaded.");
            var hash = ReleaseManifest.ParseChecksum(await File.ReadAllTextAsync(checksumFile, token).ConfigureAwait(false));
            await ReleaseManifest.VerifyAsync(staged.FilePath, hash, token).ConfigureAwait(false);
            var signed = await Task.Run(() =>
            {
                VerifyIdentity(staged.FilePath, release.Version);
                return VerifySigner(current, staged.FilePath, release.IsPreview);
            }, token).ConfigureAwait(false);
            return staged with { Hash = hash, IsSigned = signed };
        }
        catch { staged.Dispose(); throw; }
    }

    public static void BeginApply(PreparedAppUpdate update, AppRelease release)
    {
        RequireStandardWindowsUser();
        var installed = CurrentExecutable();
        var helper = Path.Combine(update.Folder, HelperFile);
        File.Copy(installed, helper);
        using var parent = Process.GetCurrentProcess();
        using var process = Process.Start(StartInfo(helper, [ApplyFlag, parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), installed,
            update.Hash, release.IsPreview ? "preview" : "stable", release.Version.ToString()])) ?? throw new PackagerException("The update installer could not start.");
    }

    /// <summary>Runs from a private copy of the old executable while Windows unlocks the original.</summary>
    public static async Task ApplyAsync(string[] args)
    {
        try
        {
            RequireStandardWindowsUser();
            if (args.Length != 7 || !int.TryParse(args[1], out var parentId) || !long.TryParse(args[2], out var parentStarted) ||
                args[5] is not ("preview" or "stable") || !Version.TryParse(args[6], out var expectedVersion) || expectedVersion.Build < 0 || expectedVersion.Revision >= 0)
                throw new PackagerException("Invalid update request.");
            var helper = Environment.ProcessPath ?? throw new PackagerException("Could not identify the update installer.");
            var folder = Path.GetDirectoryName(helper)!;
            if (!string.Equals(Path.GetDirectoryName(folder), StageRoot, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(helper), HelperFile, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(folder), "N", out _))
                throw new PackagerException("The update installer is not in its expected staging folder.");
            var installed = Path.GetFullPath(args[3]);
            if (!string.Equals(Path.GetFileName(installed), ReleaseManifest.Executable, StringComparison.OrdinalIgnoreCase))
                throw new PackagerException("The installed executable name does not match DeployHarbour.exe.");
            await WaitForParentAsync(parentId, parentStarted, installed).ConfigureAwait(false);
            await Task.Run(() => SwapAndRestart(installed, helper, folder, args[4], args[5] == "preview", expectedVersion)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The app may have exited, so report from the helper rather than disappearing silently.
            await Application.Current.Dispatcher.InvokeAsync(() => MessageBox.Show("DeployHarbour could not complete the update.\n\n" + FriendlyError.Explain(ex),
                "DeployHarbour update", MessageBoxButton.OK, MessageBoxImage.Error));
        }
    }

    private static void SwapAndRestart(string installed, string helper, string folder, string hash, bool preview, Version expectedVersion)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(installed.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\DeployHarbour.Update." + key);
        var locked = false;
        string? replacement = null;
        try
        {
            try { locked = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { locked = true; }
            if (!locked) throw new PackagerException("A DeployHarbour update is already running.");

            // Refuse another binary, including an update installed while the helper was waiting.
            if (!string.Equals(Files.Sha256(installed), Files.Sha256(helper), StringComparison.OrdinalIgnoreCase))
                throw new PackagerException("The installed app changed after this update was prepared. Check again from the installed version.");
            var originalVersion = FileVersionInfo.GetVersionInfo(installed);
            if (expectedVersion <= new Version(originalVersion.FileMajorPart, originalVersion.FileMinorPart, originalVersion.FileBuildPart))
                throw new PackagerException("The update must be newer than the installed version.");

            var downloaded = Path.Combine(folder, ReleaseManifest.Executable);
            replacement = installed + "." + Guid.NewGuid().ToString("N") + ".update.exe";
            File.Copy(downloaded, replacement);
            ReleaseManifest.VerifyAsync(replacement, hash).GetAwaiter().GetResult();
            VerifyIdentity(replacement, expectedVersion);
            VerifySigner(installed, replacement, preview);
            var backup = installed + ".previous";
            File.Replace(replacement, installed, backup, ignoreMetadataErrors: false);
            replacement = null;
            try
            {
                using var restarted = Process.Start(StartInfo(installed, [])) ?? throw new PackagerException("DeployHarbour could not restart.");
                if (restarted.WaitForExit(3000)) throw new PackagerException("The updated app closed during startup.");
            }
            catch
            {
                File.Replace(backup, installed, null, ignoreMetadataErrors: false);
                using var previous = Process.Start(StartInfo(installed, []));
                throw new PackagerException("The update could not start, so the previous version was restored.");
            }
            TryDelete(downloaded);
            TryDelete(Path.Combine(folder, ReleaseManifest.Checksum));
        }
        finally
        {
            if (replacement is not null) TryDelete(replacement);
            if (locked) mutex.ReleaseMutex();
        }
    }

    private static void VerifyIdentity(string path, Version expected)
    {
        var version = FileVersionInfo.GetVersionInfo(path);
        if (!string.Equals(version.ProductName, ProductIdentity, StringComparison.Ordinal) ||
            version.FileMajorPart != expected.Major || version.FileMinorPart != expected.Minor ||
            version.FileBuildPart != expected.Build || version.FilePrivatePart != 0)
            throw new PackagerException($"The downloaded executable does not identify itself as {ProductIdentity} {expected}.");
    }

    private static bool VerifySigner(string current, string candidate, bool preview)
    {
        var old = Authenticode.Verify(current);
        var next = Authenticode.Verify(candidate);
        if (old.Status != "NotSigned")
        {
            if (!old.IsValid || !next.IsValid || string.IsNullOrEmpty(old.Thumbprint) ||
                !string.Equals(old.Thumbprint, next.Thumbprint, StringComparison.OrdinalIgnoreCase))
                throw new PackagerException("The update does not have the same trusted signing certificate as the installed app.");
            return true;
        }
        if (next.IsValid) return true;
        if (preview && next.Status == "NotSigned") return false;
        throw new PackagerException("The update does not have a trusted digital signature. Only opted-in, unsigned preview releases can be installed without one.");
    }

    private static async Task WaitForParentAsync(int id, long started, string expected)
    {
        Process parent;
        try { parent = Process.GetProcessById(id); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            try
            {
                if (parent.StartTime.ToUniversalTime().Ticks != started) return; // The original process already exited.
                if (!string.Equals(parent.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase))
                    throw new PackagerException("The running app does not match the file to be updated.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await parent.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (parent.HasExited) { }
        }
    }

    private static string CurrentExecutable()
    {
        var exe = Environment.ProcessPath ?? string.Empty;
        if (!string.Equals(Path.GetFileName(exe), ReleaseManifest.Executable, StringComparison.OrdinalIgnoreCase))
            throw new PackagerException("In-app updates require the portable DeployHarbour.exe from GitHub Releases, with its original filename.");
        return exe;
    }

    private static void RequireStandardWindowsUser()
    {
        using var user = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            throw new PackagerException("Open DeployHarbour without administrator rights to check for or install updates.");
    }

    private static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

#if !DEPLOYHARBOUR_PUBLIC_UPDATE
    private static async Task<string> RunGhAsync(string[] args, CancellationToken token)
    {
        RequireStandardWindowsUser();
        var supported = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI", "gh.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "gh.exe"),
        };
        var fromPath = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified)
            .Where(path => !string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar), AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.Combine(path, "gh.exe"));
        var gh = supported.Concat(fromPath).FirstOrDefault(File.Exists)
            ?? throw new PackagerException("Install GitHub CLI, then run gh auth login --hostname github.com one time with an account that can access the DeployHarbour repository.");
        var info = StartInfo(gh, args);
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        foreach (var key in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_HOST", "GH_DEBUG" })
            info.Environment.Remove(key);
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        info.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        info.Environment["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            using var proc = Process.Start(info) ?? throw new PackagerException("Could not start GitHub CLI.");
            var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
            try { await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                throw;
            }
            await stderr.ConfigureAwait(false); // Never display or log CLI diagnostics that may include account details.
            var output = await stdout.ConfigureAwait(false);
            if (proc.ExitCode != 0)
                throw new PackagerException("GitHub could not provide the release. Check your connection and run gh auth status --hostname github.com. Use an account with access to the private repository.");
            return output;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new PackagerException("GitHub did not finish the update check or download in time."); }
    }

#endif

    private static void CleanupOldStages()
    {
        if (!Directory.Exists(StageRoot)) return;
        try
        {
            foreach (var folder in new DirectoryInfo(StageRoot).EnumerateDirectories())
            {
                if (!Guid.TryParseExact(folder.Name, "N", out _) || folder.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    folder.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1)) continue;
                foreach (var name in new[] { HelperFile, ReleaseManifest.Executable, ReleaseManifest.Checksum }) TryDelete(Path.Combine(folder.FullName, name));
                try { folder.Delete(recursive: false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
