#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
# The PowerShell that ships to devices (Resources\DeviceRuntime.ps1), tested in Windows PowerShell 5.1,
# the host the Intune Management Extension runs scripts in. The C# build embeds the same file verbatim.

BeforeAll {
    . (Join-Path $PSScriptRoot '..\src\Win32Packager.Core\Resources\DeviceRuntime.ps1')
}

Describe 'ConvertTo-NormalizedVersion' {
    It 'normalises <In> to <Out>' -ForEach @(
        @{ In = '23.01'; Out = '23.1' }
        @{ In = 'v1.2.3'; Out = '1.2.3' }
        @{ In = '120'; Out = '120.0' }
        @{ In = '1.2.3.4.5'; Out = '1.2.3.4' }
        @{ In = '2.0-beta1'; Out = '2.0' }
    ) {
        (ConvertTo-NormalizedVersion $In) | Should -Be ([version]$Out)
    }
    It 'returns null for non-versions' {
        ConvertTo-NormalizedVersion 'latest' | Should -BeNullOrEmpty
    }
}

Describe 'Split-UninstallString' {
    It 'splits a quoted path' {
        $r = Split-UninstallString '"C:\Program Files\App\unins000.exe" /SILENT'
        $r.Kind | Should -Be 'exe'
        $r.FilePath | Should -Be 'C:\Program Files\App\unins000.exe'
        $r.Arguments | Should -Be '/SILENT'
    }
    It 'splits an unquoted path containing spaces' {
        $r = Split-UninstallString 'C:\Program Files (x86)\App\uninstall.exe /S'
        $r.FilePath | Should -Be 'C:\Program Files (x86)\App\uninstall.exe'
        $r.Arguments | Should -Be '/S'
    }
    It 'turns an msiexec string into a product code' {
        $r = Split-UninstallString 'MsiExec.exe /I{23170f69-40c1-2702-2301-000001000000}'
        $r.Kind | Should -Be 'msi'
        $r.ProductCode | Should -Be '{23170F69-40C1-2702-2301-000001000000}'
    }
    It 'throws on unbalanced quotes' {
        { Split-UninstallString '"C:\App\un.exe /S' } | Should -Throw
    }
}

Describe 'Join-CommandArguments' {
    It 'does not duplicate switches already present' {
        Join-CommandArguments -Existing '/uninstall' -Additional '/uninstall /quiet /norestart' | Should -Be '/uninstall /quiet /norestart'
    }
}

Describe 'Find-InstalledApplication' {
    It 'reads both registry views and the current user without errors' {
        { Find-InstalledApplication -DisplayNamePattern 'Win32Packager test that matches nothing *' } | Should -Not -Throw
        @(Find-InstalledApplication -DisplayNamePattern 'Win32Packager test that matches nothing *').Count | Should -Be 0
    }
    It 'finds a per-user entry' {
        $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Win32PackagerPesterTest'
        New-Item -Path $key -Force | Out-Null
        try {
            Set-ItemProperty -Path $key -Name DisplayName -Value 'Win32Packager Pester Test 1.2.3'
            Set-ItemProperty -Path $key -Name DisplayVersion -Value '1.2.3'
            $found = @(Find-InstalledApplication -DisplayNamePattern 'Win32Packager Pester Test *')
            $found.Count | Should -Be 1
            $found[0].Hive | Should -Be 'HKCU'
            $found[0].DisplayVersion | Should -Be '1.2.3'
        } finally {
            Remove-Item -Path $key -Recurse -Force
        }
    }
}

Describe 'Invoke-ProcessAndWait' {
    It 'returns the exit code' {
        Invoke-ProcessAndWait -FilePath (Join-Path $env:SystemRoot 'System32\cmd.exe') -Arguments '/c exit 3010' | Should -Be 3010
    }
}
