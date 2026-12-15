using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using Win32Packager.Core.Common;
using Win32Packager.Core.Inspection;
using Win32Packager.Core.Packaging;

namespace Win32Packager.Core.Testing;

public sealed class TestOptions
{
    /// <summary>Replace a guessed detection rule with what the installer actually registered.</summary>
    public bool LearnDetection { get; set; } = true;
    public bool SkipUninstall { get; set; }
    /// <summary>Look for .NET runtimes the installed app needs (its *.runtimeconfig.json files) and record them as dependencies.</summary>
    public bool CheckRuntimes { get; set; } = true;
}

/// <summary>
/// Installs, detects, uninstalls and re-detects a package, exactly as Intune would. RUN ONLY ON A DISPOSABLE VM.
/// Takes an uninstall-registry snapshot before and after, so it reports exactly what the installer registered.
/// Runs as the current user, not SYSTEM: for an exact match with Intune, start the app as SYSTEM (psexec -s -i).
/// </summary>
public sealed class PackageTester(IProgressLog? log = null)
{
    private readonly IProgressLog _log = log ?? NullLog.Instance;

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public async Task<ValidationInfo> TestAsync(PackageRecord app, TestOptions options, CancellationToken cancellationToken = default)
    {
        if (app.InstallContext != "user" && !IsAdministrator())
            throw new PackagerException("The VM test of a system-context app must run as administrator. Restart Win32Packager with Run as administrator.");
        if (app.InstallContext == "user" && IsAdministrator())
            _log.Warn("This is a user-context app. Intune installs it as the signed-in user without elevation; testing elevated is close but not identical.");

        var sourceDir = Path.Combine(app.Folder, "Source");
        var steps = new List<TestStep>();
        var installedDependencies = new List<PackageRecord>();
        var passed = false;
        using var work = new TempDirectory();
        try
        {
            var already = await DetectAsync(app, cancellationToken).ConfigureAwait(false);
            if (already.Detected) throw new PackagerException($"The application is already detected on this machine ({already.Output}). Use a clean VM.");

            // Intune installs an app's dependencies first, each only when its own detection does not find it.
            await InstallDependenciesAsync(app, steps, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { app.Folder }, installedDependencies, cancellationToken).ConfigureAwait(false);

            var before = InstalledApps.Find().Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Files.CopyDirectory(sourceDir, work.Path);

            _log.Progress("Installing");
            // Folder times have a coarse resolution on some file systems; a small margin keeps the installer's own folders in.
            var installStartedUtc = DateTime.UtcNow.AddSeconds(-5);
            var started = Stopwatch.StartNew();
            var installCode = await RunCommandAsync(app.InstallCommandLine, work.Path, cancellationToken).ConfigureAwait(false);
            for (var retry = 1; installCode == 1618 && retry <= 4; retry++)
            {
                _log.Warn($"Another installation is in progress (1618); retrying in 30 s ({retry} of 4).");
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                installCode = await RunCommandAsync(app.InstallCommandLine, work.Path, cancellationToken).ConfigureAwait(false);
            }
            var installType = app.ReturnCodeType(installCode);
            steps.Add(new TestStep { Step = "Install", ExitCode = installCode, Result = installType, Seconds = (int)started.Elapsed.TotalSeconds });
            _log.Info($"Install exit code {installCode} ({installType})");
            if (installType is "failed" or "retry") throw new PackagerException($"The install failed with exit code {installCode}{ExitCodeMeaning(installCode)}.");

            // Wait for a visible new uninstall entry (some installers register after they exit).
            var deadline = DateTime.UtcNow.AddSeconds(120);
            List<InstalledApp> newEntries;
            do
            {
                newEntries = InstalledApps.Find().Where(e => !before.Contains(e.Key)).ToList();
                if (newEntries.Any(e => !e.SystemComponent) || app.Detection.Type != "script") break;
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            while (DateTime.UtcNow < deadline);
            foreach (var entry in newEntries) _log.Info($"Registered: '{entry.DisplayName}' {entry.DisplayVersion} ({entry.Hive})");

            var changed = false;
            if (options.LearnDetection && app.Detection.Type == "script" && app.Detection.Status != "Confirmed")
            {
                var candidates = newEntries.Where(e => !e.SystemComponent).ToList();
                if (candidates.Count != 1 && app.Detection.Status == "Manifest")
                {
                    _log.Warn($"The rule from the manifest is kept: {Text.Count(candidates.Count, "new Apps and Features entry", "new Apps and Features entries")} appeared, so there is nothing single to learn from.");
                    candidates.Clear();
                }
                else if (candidates.Count != 1)
                    throw new PackagerException($"Learning the detection rule needs exactly one new visible Apps and Features entry; found {candidates.Count}: {string.Join("; ", candidates.Select(c => c.DisplayName))}. Enter the detection display name and test again.");
                if (candidates.Count == 1)
                {
                    var observed = candidates[0];
                    app.Detection.DisplayNamePattern = Text.DisplayNamePattern(observed.DisplayName, observed.DisplayVersion);
                    app.Detection.MinimumVersion = observed.DisplayVersion;
                    app.Detection.Status = "Confirmed";
                    app.Detection.Source = $"Observed on {Environment.MachineName}";
                    RegenerateScripts(app, sourceDir);
                    File.Copy(Path.Combine(sourceDir, "uninstall.ps1"), Path.Combine(work.Path, "uninstall.ps1"), overwrite: true);
                    changed = true;
                    _log.Info($"Detection rule learned: '{app.Detection.DisplayNamePattern}' >= {app.Detection.MinimumVersion}");
                }
            }

            _log.Progress("Checking detection");
            var detected = await WaitForStateAsync(app, present: true, cancellationToken).ConfigureAwait(false);
            steps.Add(new TestStep { Step = "Detect after install", Result = detected.Detected ? "detected" : "NOT DETECTED" });
            if (!detected.Detected)
                throw new PackagerException("Detection failed after install. New uninstall entries: " +
                    string.Join("; ", newEntries.Select(e => $"'{e.DisplayName}' {e.DisplayVersion}")) + ". Test again with Learn detection, or enter the detection display name.");

            if (options.CheckRuntimes) CheckRuntimes(app, steps, installStartedUtc, newEntries);

            if (!options.SkipUninstall)
            {
                _log.Progress("Uninstalling");
                started.Restart();
                var uninstallCode = await RunCommandAsync(app.UninstallCommandLine, work.Path, cancellationToken).ConfigureAwait(false);
                var uninstallType = app.ReturnCodeType(uninstallCode);
                steps.Add(new TestStep { Step = "Uninstall", ExitCode = uninstallCode, Result = uninstallType, Seconds = (int)started.Elapsed.TotalSeconds });
                _log.Info($"Uninstall exit code {uninstallCode} ({uninstallType})");
                if (uninstallType is "failed" or "retry") throw new PackagerException($"The uninstall failed with exit code {uninstallCode}{ExitCodeMeaning(uninstallCode)}.");
                var gone = await WaitForStateAsync(app, present: false, cancellationToken).ConfigureAwait(false);
                steps.Add(new TestStep { Step = "Detect after uninstall", Result = gone.Detected ? "STILL DETECTED" : "not detected" });
                if (gone.Detected) throw new PackagerException($"The application is still detected after uninstall ({gone.Output}).");
                app.UninstallVerified = true;
            }

            if (changed)
            {
                if (app.ScriptsSigned)
                {
                    _log.Warn("The scripts were regenerated and are no longer signed. Rebuild with a signing certificate before publishing to devices that enforce AllSigned.");
                    app.ScriptsSigned = false;
                }
                var package = IntuneWin.Create(sourceDir, app.SetupFile, app.IntuneWinPath, app.DisplayName, app.Source.Msi, force: true, cancellationToken: cancellationToken);
                app.Build.IntuneWinSha256 = package.Sha256;
            }
            passed = true;
            RecordDependencyValidation(app, installedDependencies);
        }
        catch (OperationCanceledException)
        {
            steps.Add(new TestStep { Step = "Error", Result = "Stopped by the user. The machine may have the app half installed; revert the VM." });
            throw;
        }
        catch (Exception ex) when (ex is PackagerException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            steps.Add(new TestStep { Step = "Error", Result = FriendlyError.Explain(ex) });
        }
        finally
        {
            app.Validation = new ValidationInfo
            {
                Passed = passed,
                Machine = Environment.MachineName,
                Os = Environment.OSVersion.VersionString,
                Account = $"{Environment.UserDomainName}\\{Environment.UserName}",
                TestedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Steps = steps,
            };
            app.Save();
        }
        return app.Validation!;
    }

    /// <summary>
    /// Installs each dependency that is not already detected, from its own built package, the way Intune does before
    /// the app itself. Dependencies of dependencies come first. A dependency with no built package stops the test.
    /// </summary>
    private async Task InstallDependenciesAsync(PackageRecord app, List<TestStep> steps, HashSet<string> chain, List<PackageRecord> installed, CancellationToken cancellationToken)
    {
        foreach (var dependency in app.DependsOn)
        {
            var package = Dependencies.Resolve(app, dependency)
                ?? throw new PackagerException($"{app.DisplayName} needs {dependency.Label}, which has no built package yet. Build dependencies from the Library, then test again.");
            if (!chain.Add(package.Folder)) throw new PackagerException($"The dependencies of {app.DisplayName} form a loop through {package.DisplayName}.");
            try
            {
                if ((await DetectAsync(package, cancellationToken).ConfigureAwait(false)).Detected)
                {
                    steps.Add(new TestStep { Step = $"Dependency {package.DisplayName} {package.DisplayVersion}", Result = "already installed" });
                    _log.Info($"Dependency {package.DisplayName} {package.DisplayVersion} is already installed");
                    continue;
                }
                await InstallDependenciesAsync(package, steps, chain, installed, cancellationToken).ConfigureAwait(false);
                _log.Progress($"Installing dependency {package.DisplayName} {package.DisplayVersion}");
                using var work = new TempDirectory();
                Files.CopyDirectory(Path.Combine(package.Folder, "Source"), work.Path);
                var started = Stopwatch.StartNew();
                var code = await RunCommandAsync(package.InstallCommandLine, work.Path, cancellationToken).ConfigureAwait(false);
                var type = package.ReturnCodeType(code);
                steps.Add(new TestStep { Step = $"Install dependency {package.DisplayName} {package.DisplayVersion}", ExitCode = code, Result = type, Seconds = (int)started.Elapsed.TotalSeconds });
                if (type is "failed" or "retry") throw new PackagerException($"The dependency {package.DisplayName} {package.DisplayVersion} failed to install with exit code {code}{ExitCodeMeaning(code)}.");
                var present = await WaitForStateAsync(package, present: true, cancellationToken).ConfigureAwait(false);
                if (!present.Detected) throw new PackagerException($"The dependency {package.DisplayName} {package.DisplayVersion} installed but its detection rule does not find it. Test that package on its own.");
                _log.Info($"Installed dependency {package.DisplayName} {package.DisplayVersion}");
                installed.Add(package);
            }
            finally
            {
                chain.Remove(package.Folder);
            }
        }
    }

    /// <summary>
    /// A dependency this test installed and detected is validated for what Intune does with it: install it before the
    /// app. Intune never uninstalls a dependency on its own, so its uninstall is not tested here.
    /// </summary>
    private void RecordDependencyValidation(PackageRecord app, IEnumerable<PackageRecord> installed)
    {
        foreach (var package in installed.Where(p => !p.IsValidated))
        {
            package.Validation = new ValidationInfo
            {
                Passed = true,
                Machine = Environment.MachineName,
                Os = Environment.OSVersion.VersionString,
                Account = $"{Environment.UserDomainName}\\{Environment.UserName}",
                TestedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Steps =
                [
                    new TestStep { Step = $"Installed as a dependency of {app.DisplayName} {app.DisplayVersion}", Result = "success" },
                    new TestStep { Step = "Detect after install", Result = "detected" },
                ],
            };
            package.Save();
            _log.Info($"{package.DisplayName} {package.DisplayVersion} is marked as tested: it installed and was detected as a dependency.");
        }
    }

    /// <summary>
    /// Reads the *.runtimeconfig.json files the installer put down. Each shared .NET runtime they name becomes a
    /// dependency of the package. A runtime this machine does not have fails the test: on a device without it, the app
    /// does not start ("You must install or update .NET to run this application").
    /// </summary>
    private void CheckRuntimes(PackageRecord app, List<TestStep> steps, DateTime installStartedUtc, IReadOnlyList<InstalledApp> newEntries)
    {
        _log.Progress("Checking the .NET runtimes the app needs");
        var folders = DotNetRuntimes.ChangedFolders(installStartedUtc, newEntries.Select(e => e.InstallLocation));
        var requirements = DotNetRuntimes.Scan(folders);
        if (requirements.Count == 0)
        {
            steps.Add(new TestStep { Step = ".NET runtimes", Result = "none needed" });
            return;
        }
        var missing = new List<DotNetRequirement>();
        foreach (var requirement in requirements)
        {
            var installed = DotNetRuntimes.IsInstalled(requirement);
            Dependencies.Merge(app.DependsOn, requirement.ToDependency());
            steps.Add(new TestStep { Step = $"Needs {requirement.DisplayName} ({requirement.Architecture})", Result = installed ? "present" : "MISSING" });
            _log.Info($"{Path.GetFileName(requirement.File)} needs {requirement.Framework} {requirement.Version} ({requirement.Architecture}): {(installed ? "present on this machine" : "not installed")}");
            if (!installed) missing.Add(requirement);
        }
        if (missing.Count > 0)
        {
            var names = string.Join(" and ", missing.Select(m => $"{m.DisplayName} ({m.Architecture})"));
            throw new PackagerException($"{app.DisplayName} needs {names}, which this machine does not have, so the app cannot start. " +
                "It is now listed as a dependency: build dependencies from the Library, revert the VM and test again. The VM test then installs it first, as Intune does.");
        }
        _log.Info("Every .NET runtime the app needs is listed as a dependency, so Intune installs it on devices that do not have it.");
    }

    /// <summary>Rewrites Detection.ps1, uninstall.ps1 and install.ps1 from the record's current detection rule.</summary>
    public static void RegenerateScripts(PackageRecord app, string sourceDir)
    {
        var pattern = app.Detection.DisplayNamePattern ?? throw new PackagerException("The package has no detection pattern.");
        Files.WriteUtf8Bom(Path.Combine(app.Folder, app.Detection.ScriptFile ?? "Detection.ps1"),
            ScriptTemplates.Detection(app.DisplayName, pattern, app.Detection.MinimumVersion ?? string.Empty));
        Files.WriteUtf8Bom(Path.Combine(sourceDir, "uninstall.ps1"),
            ScriptTemplates.Uninstall(app.DisplayName, pattern, app.Source.Technology ?? "exe", app.UninstallArguments ?? string.Empty));
        if (app.Source.FileName is { Length: > 0 } setup && File.Exists(Path.Combine(sourceDir, "install.ps1")))
            Files.WriteUtf8Bom(Path.Combine(sourceDir, "install.ps1"), ScriptTemplates.Install(app.DisplayName, setup, app.InstallArguments ?? string.Empty, pattern));
    }

    public static async Task<(bool Detected, string Output)> DetectAsync(PackageRecord app, CancellationToken cancellationToken)
    {
        if (app.Detection.Type == "msiProductCode")
        {
            var found = InstalledApps.Find(productCode: app.Detection.ProductCode);
            return (found.Count > 0, string.Join("; ", found.Select(f => $"{f.DisplayName} {f.DisplayVersion}")));
        }
        var script = Path.Combine(app.Folder, app.Detection.ScriptFile ?? "Detection.ps1");
        var (code, output, _) = await WindowsPowerShell.RunAsync($"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"", timeout: TimeSpan.FromMinutes(2), cancellationToken: cancellationToken).ConfigureAwait(false);
        var text = output.Trim();
        return (code == 0 && text.Length > 0, text);
    }

    private static async Task<(bool Detected, string Output)> WaitForStateAsync(PackageRecord app, bool present, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (true)
        {
            var state = await DetectAsync(app, cancellationToken).ConfigureAwait(false);
            if (state.Detected == present || DateTime.UtcNow > deadline) return state;
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs an Intune command line the way the Intune Management Extension does: through cmd.exe in the content folder.</summary>
    private static async Task<int> RunCommandAsync(string commandLine, string workingDirectory, CancellationToken cancellationToken)
    {
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var info = new ProcessStartInfo(cmd, "/c \"" + commandLine + "\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        var result = await ProcessRunner.RunAsync(info, TimeSpan.FromMinutes(60), cancellationToken).ConfigureAwait(false);
        return result.ExitCode;
    }

    private static string ExitCodeMeaning(int code) => code switch
    {
        1603 => " (fatal error during installation; the install log in the Intune logs folder has the cause)",
        1618 => " (another installation is in progress)",
        1619 => " (the installation package could not be opened)",
        1620 => " (the installation package is invalid)",
        1625 => " (blocked by system policy)",
        1633 => " (this installer does not support this platform)",
        1638 => " (another version of this product is already installed)",
        5 => " (access denied)",
        _ => string.Empty,
    };
}
