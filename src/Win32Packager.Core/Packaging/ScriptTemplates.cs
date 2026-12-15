using System.Globalization;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Packaging;

/// <summary>
/// The PowerShell that runs on devices: install.ps1, uninstall.ps1 and the Intune detection script.
/// The helper functions come verbatim from Resources\DeviceRuntime.ps1, which the CI also tests with Pester,
/// so the code that is tested is the code that ships. Everything stays compatible with Windows PowerShell 5.1.
/// </summary>
public static class ScriptTemplates
{
    private static readonly Lazy<string> Runtime = new(() =>
    {
        using var stream = typeof(ScriptTemplates).Assembly.GetManifestResourceStream("Win32Packager.Core.Resources.DeviceRuntime.ps1")
            ?? throw new InvalidOperationException("DeviceRuntime.ps1 is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    });

    /// <summary>The full text of one function from DeviceRuntime.ps1: from 'function Name {' to the closing brace in column 0.</summary>
    internal static string Function(string name)
    {
        var text = Runtime.Value;
        var start = text.IndexOf("function " + name + " {", StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException($"Function {name} is not in DeviceRuntime.ps1.");
        var end = text.IndexOf("\n}\n", start, StringComparison.Ordinal);
        if (end < 0) end = text.Length - 2;
        return text[start..(end + 2)].Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n";
    }

    private static string Header(string purpose, string appName) => string.Join("\r\n",
        "<#",
        $"    {purpose}",
        $"    Application : {appName.Replace("#>", "# >", StringComparison.Ordinal)}",
        $"    Generated   : {DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC by Win32Packager {AppInfo.Version}",
        "    Do not edit by hand; rebuild the package instead.",
        "#>") + "\r\n";

    // Relaunches the script in 64-bit PowerShell when the Intune Management Extension starts it from a
    // 32-bit host; otherwise HKLM\SOFTWARE and Program Files are silently redirected.
    private const string Relaunch64 = """
        if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
            $ps64 = Join-Path $env:SystemRoot 'Sysnative\WindowsPowerShell\v1.0\powershell.exe'
            & $ps64 -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $PSCommandPath
            exit $LASTEXITCODE
        }
        """;

    private const string LogBlock = """
        $LogDir = Join-Path $env:ProgramData 'Microsoft\IntuneManagementExtension\Logs'
        $LogFile = Join-Path $LogDir ('Win32Packager_' + ($AppName -replace '[^A-Za-z0-9._-]', '_') + '_' + $Action + '.log')
        function Write-Log {
            # The Intune log folder needs administrator rights; user-context installs log to the user's profile instead.
            param([string]$Message)
            $line = '{0} {1}' -f (Get-Date -Format 's'), $Message
            foreach ($dir in @($LogDir, (Join-Path $env:LOCALAPPDATA 'Win32Packager\Logs'), $env:TEMP)) {
                if (-not $dir) { continue }
                try {
                    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force -ErrorAction Stop | Out-Null }
                    Add-Content -LiteralPath (Join-Path $dir (Split-Path -Leaf $LogFile)) -Value $line -ErrorAction Stop
                    return
                } catch { }
            }
        }
        """;

    private const string InstallBody = """
        [CmdletBinding()]
        param()
        $ErrorActionPreference = 'Stop'
        $Action = 'install'

        __RELAUNCH__
        __LOG__
        __INVOKE__

        try {
            $setupPath = Join-Path $PSScriptRoot $SetupFile
            if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) { throw "Setup file not found: $setupPath" }
            Write-Log ('Installing {0}: "{1}" {2}' -f $AppName, $setupPath, $Arguments)
            $exitCode = Invoke-ProcessAndWait -FilePath $setupPath -Arguments $Arguments -WorkingDirectory $PSScriptRoot
            Write-Log ('Installer exit code {0}' -f $exitCode)
            if ($DisplayNamePattern -and $exitCode -in @(0, 3010, 1641)) {
                # Some installers (Electron/Squirrel, bootstrappers) hand over to a background process and exit before
                # the app is registered. Wait for the registration so Intune's detection does not run too early.
                $deadline = (Get-Date).AddSeconds($WaitSeconds)
                while (-not @(Find-InstalledApplication -DisplayNamePattern $DisplayNamePattern).Count -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 3 }
                if (@(Find-InstalledApplication -DisplayNamePattern $DisplayNamePattern).Count) { Write-Log 'The application is registered in Apps and Features.' }
                else { Write-Log ('Not registered as "{0}" after {1} s; Intune detection decides.' -f $DisplayNamePattern, $WaitSeconds) }
            }
            exit $exitCode
        } catch {
            Write-Log ('ERROR ' + $_.Exception.Message)
            exit 1603
        }
        """;

    private const string UninstallBody = """
        [CmdletBinding()]
        param()
        $ErrorActionPreference = 'Stop'
        $Action = 'uninstall'

        __RELAUNCH__
        __LOG__
        __FUNCTIONS__

        try {
            $apps = @(Find-InstalledApplication -DisplayNamePattern $DisplayNamePattern)
            if ($apps.Count -eq 0) {
                Write-Log ('No installed application matches "{0}"; nothing to uninstall.' -f $DisplayNamePattern)
                exit 0
            }
            $failure = $null
            $reboot = $false
            foreach ($app in $apps) {
                if ($app.QuietUninstallString) {
                    $command = Split-UninstallString -CommandLine $app.QuietUninstallString
                    $extra = ''
                } elseif ($app.UninstallString) {
                    $command = Split-UninstallString -CommandLine $app.UninstallString
                    $extra = $UninstallArguments
                } else {
                    Write-Log ('"{0}" has no uninstall string.' -f $app.DisplayName)
                    $failure = 1603
                    continue
                }
                if ($command.Kind -eq 'msi') {
                    $file = Join-Path $env:SystemRoot 'System32\msiexec.exe'
                    $arguments = '/x {0} /qn /norestart' -f $command.ProductCode
                } else {
                    $file = $command.FilePath
                    $arguments = Join-CommandArguments -Existing $command.Arguments -Additional $extra
                }
                Write-Log ('Uninstalling {0} {1}: "{2}" {3}' -f $app.DisplayName, $app.DisplayVersion, $file, $arguments)
                $code = Invoke-ProcessAndWait -FilePath $file -Arguments $arguments
                if ($Technology -eq 'nullsoft' -and $command.Kind -ne 'msi') {
                    # NSIS uninstallers copy themselves to %TEMP% and return immediately; wait for the copy.
                    $deadline = (Get-Date).AddMinutes(30)
                    Start-Sleep -Seconds 2
                    while ((Get-Process -Name 'Au_', 'Un_A' -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }
                }
                Write-Log ('Exit code {0}' -f $code)
                if ($code -eq 3010 -or $code -eq 1641) { $reboot = $true }
                elseif ($code -ne 0 -and $code -ne 1605) { $failure = $code }
            }
            if ($null -ne $failure) { exit $failure }
            if ($reboot) { exit 3010 }
            exit 0
        } catch {
            Write-Log ('ERROR ' + $_.Exception.Message)
            exit 1603
        }
        """;

    // Intune: detected = exit code 0 AND something written to STDOUT. Anything else = not detected.
    private const string DetectionBody = """
        $ErrorActionPreference = 'Stop'

        __VALUES__

        __FUNCTIONS__

        $wanted = ConvertTo-NormalizedVersion $MinimumVersion
        foreach ($app in @(Find-InstalledApplication -DisplayNamePattern $DisplayNamePattern)) {
            if ([string]::IsNullOrEmpty($MinimumVersion)) {
                Write-Output ('Detected {0} {1}' -f $app.DisplayName, $app.DisplayVersion)
                exit 0
            }
            $installed = ConvertTo-NormalizedVersion $app.DisplayVersion
            if ($null -ne $installed -and $null -ne $wanted -and $installed -ge $wanted) {
                Write-Output ('Detected {0} {1}' -f $app.DisplayName, $app.DisplayVersion)
                exit 0
            }
            if ($null -eq $wanted -and $app.DisplayVersion -eq $MinimumVersion) {
                Write-Output ('Detected {0} {1}' -f $app.DisplayName, $app.DisplayVersion)
                exit 0
            }
        }
        exit 1
        """;

    private static string Crlf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

    public static string Install(string appName, string setupFile, string arguments, string displayNamePattern, int waitSeconds = 180)
    {
        var values = string.Join("\r\n",
            "$AppName = " + Text.ToPsLiteral(appName),
            "$SetupFile = " + Text.ToPsLiteral(setupFile.Replace('/', '\\')),
            "$Arguments = " + Text.ToPsLiteral(arguments),
            "$DisplayNamePattern = " + Text.ToPsLiteral(displayNamePattern),
            "$WaitSeconds = " + waitSeconds.ToString(CultureInfo.InvariantCulture));
        var functions = Function("Invoke-ProcessAndWait") + Function("Find-InstalledApplication");
        // User-supplied values are substituted last so they can never be mistaken for a placeholder.
        var body = Crlf(InstallBody)
            .Replace("__RELAUNCH__", Crlf(Relaunch64), StringComparison.Ordinal)
            .Replace("__INVOKE__", functions, StringComparison.Ordinal)
            .Replace("__LOG__", values + "\r\n" + Crlf(LogBlock), StringComparison.Ordinal);
        return Header("Install wrapper", appName) + body + "\r\n";
    }

    public static string Uninstall(string appName, string displayNamePattern, string technology, string uninstallArguments)
    {
        var values = string.Join("\r\n",
            "$AppName = " + Text.ToPsLiteral(appName),
            "$DisplayNamePattern = " + Text.ToPsLiteral(displayNamePattern),
            "$Technology = " + Text.ToPsLiteral(technology),
            "$UninstallArguments = " + Text.ToPsLiteral(uninstallArguments));
        var functions = Function("Find-InstalledApplication") + Function("Split-UninstallString") + Function("Join-CommandArguments") + Function("Invoke-ProcessAndWait");
        var body = Crlf(UninstallBody)
            .Replace("__RELAUNCH__", Crlf(Relaunch64), StringComparison.Ordinal)
            .Replace("__FUNCTIONS__", functions, StringComparison.Ordinal)
            .Replace("__LOG__", values + "\r\n" + Crlf(LogBlock), StringComparison.Ordinal);
        return Header("Uninstall wrapper", appName) + body + "\r\n";
    }

    public static string Detection(string appName, string displayNamePattern, string minimumVersion)
    {
        var values = string.Join("\r\n",
            "$DisplayNamePattern = " + Text.ToPsLiteral(displayNamePattern),
            "$MinimumVersion = " + Text.ToPsLiteral(minimumVersion));
        var functions = Function("ConvertTo-NormalizedVersion") + Function("Find-InstalledApplication");
        var body = Crlf(DetectionBody)
            .Replace("__FUNCTIONS__", functions, StringComparison.Ordinal)
            .Replace("__VALUES__", values, StringComparison.Ordinal);
        return Header("Intune detection script", appName) + body + "\r\n";
    }
}
