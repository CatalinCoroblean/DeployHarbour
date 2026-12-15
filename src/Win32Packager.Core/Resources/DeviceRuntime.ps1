# Functions in this file are used by the module AND embedded verbatim into the generated
# install/uninstall/detection scripts, so the code that is unit-tested is the code that ships.
# Keep them self-contained and compatible with Windows PowerShell 5.1.

function ConvertTo-NormalizedVersion {
    param([AllowNull()][AllowEmptyString()][string]$Version)
    if ([string]::IsNullOrWhiteSpace($Version)) { return $null }
    $match = [regex]::Match($Version.Trim(), '^\D*?(\d+(?:\.\d+){0,3})')
    if (-not $match.Success) { return $null }
    $parts = @($match.Groups[1].Value.Split('.'))
    if ($parts.Count -eq 1) { $parts = @($parts[0], '0') }
    try { return [version]($parts -join '.') } catch { return $null }
}

function Find-InstalledApplication {
    param(
        [string]$DisplayNamePattern = '*',
        [string]$ProductCode
    )
    $results = New-Object System.Collections.Generic.List[object]
    # Machine-wide installs (both registry views), then per-user installs of whoever runs this: the
    # signed-in user for user-context apps, SYSTEM's own hive for system-context apps.
    $locations = New-Object System.Collections.Generic.List[object]
    if ([Environment]::Is64BitOperatingSystem) {
        $locations.Add(@([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64))
        $locations.Add(@([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry32))
    } else {
        $locations.Add(@([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry32))
    }
    $locations.Add(@([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryView]::Default))
    foreach ($location in $locations) {
        $hive = $location[0]
        $view = $location[1]
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
        try {
            $uninstallKey = $base.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall')
            if ($null -eq $uninstallKey) { continue }
            try {
                foreach ($subName in $uninstallKey.GetSubKeyNames()) {
                    $sub = $uninstallKey.OpenSubKey($subName)
                    if ($null -eq $sub) { continue }
                    try {
                        $displayName = [string]$sub.GetValue('DisplayName')
                        if ([string]::IsNullOrWhiteSpace($displayName)) { continue }
                        if ($ProductCode) {
                            if ($subName -ne $ProductCode) { continue }
                        } elseif ($displayName -notlike $DisplayNamePattern) {
                            continue
                        }
                        $results.Add([pscustomobject]@{
                            KeyName              = $subName
                            RegistryView         = [string]$view
                            Hive                 = $(if ($hive -eq [Microsoft.Win32.RegistryHive]::CurrentUser) { 'HKCU' } else { 'HKLM' })
                            DisplayName          = $displayName
                            DisplayVersion       = [string]$sub.GetValue('DisplayVersion')
                            Publisher            = [string]$sub.GetValue('Publisher')
                            UninstallString      = [string]$sub.GetValue('UninstallString')
                            QuietUninstallString = [string]$sub.GetValue('QuietUninstallString')
                            InstallLocation      = [string]$sub.GetValue('InstallLocation')
                            SystemComponent      = ([string]$sub.GetValue('SystemComponent') -eq '1')
                            WindowsInstaller     = ([string]$sub.GetValue('WindowsInstaller') -eq '1')
                        })
                    } finally {
                        $sub.Dispose()
                    }
                }
            } finally {
                $uninstallKey.Dispose()
            }
        } finally {
            $base.Dispose()
        }
    }
    return $results.ToArray()
}

function Split-UninstallString {
    param([Parameter(Mandatory = $true)][string]$CommandLine)
    $line = [Environment]::ExpandEnvironmentVariables($CommandLine.Trim())
    if ($line.StartsWith('"')) {
        $end = $line.IndexOf('"', 1)
        if ($end -lt 0) { throw "Unbalanced quotes in uninstall string: $CommandLine" }
        $filePath = $line.Substring(1, $end - 1)
        $arguments = $line.Substring($end + 1).Trim()
    } else {
        $match = [regex]::Match($line, '^(?<exe>.+?\.exe)(?=\s|$)(?<rest>.*)$', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if (-not $match.Success) { throw "No executable found in uninstall string: $CommandLine" }
        $filePath = $match.Groups['exe'].Value
        $arguments = $match.Groups['rest'].Value.Trim()
    }
    $leaf = [IO.Path]::GetFileName($filePath)
    if ($leaf -ieq 'msiexec.exe' -or $leaf -ieq 'msiexec') {
        $guid = [regex]::Match($arguments, '\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}')
        if (-not $guid.Success) { throw "msiexec uninstall string has no product code: $CommandLine" }
        return [pscustomobject]@{ Kind = 'msi'; FilePath = $null; Arguments = $null; ProductCode = $guid.Value.ToUpperInvariant() }
    }
    return [pscustomobject]@{ Kind = 'exe'; FilePath = $filePath; Arguments = $arguments; ProductCode = $null }
}

function Join-CommandArguments {
    # Appends switches that are not already present (case-insensitive), so a registry
    # UninstallString that already contains '/uninstall' is not given it twice.
    param([AllowEmptyString()][string]$Existing, [AllowEmptyString()][string]$Additional)
    $result = if ($Existing) { $Existing.Trim() } else { '' }
    if ($Additional) {
        foreach ($token in ($Additional.Trim() -split '\s+')) {
            if ([string]::IsNullOrEmpty($token)) { continue }
            $pattern = '(^|\s)' + [regex]::Escape($token) + '(\s|$)'
            if ($result -notmatch $pattern) { $result = ($result + ' ' + $token).Trim() }
        }
    }
    return $result
}

function Invoke-ProcessAndWait {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [AllowEmptyString()][string]$Arguments = '',
        [string]$WorkingDirectory
    )
    # ProcessStartInfo rather than Start-Process -Wait: in Windows PowerShell 5.1 -Wait also waits
    # for every child process, which hangs when an installer launches the app on completion.
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    if ($WorkingDirectory) { $psi.WorkingDirectory = $WorkingDirectory }
    $process = [System.Diagnostics.Process]::Start($psi)
    try {
        $process.WaitForExit()
        return $process.ExitCode
    } finally {
        $process.Dispose()
    }
}
