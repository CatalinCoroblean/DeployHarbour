using Win32Packager.Core.Common;
using Win32Packager.Core.Sources;

namespace Win32Packager.Tests;

public class WinGetSelectionTests
{
    private static YamlMap Manifest(string installers, string root = "") => YamlMap.Parse($"""
        PackageIdentifier: Test.App
        PackageVersion: 1.0.0
        {root}
        Installers:
        {installers}
        ManifestType: installer
        """);

    [Fact]
    public void Prefers_the_requested_architecture_and_msi()
    {
        var manifest = Manifest("""
            - Architecture: x86
              InstallerType: msi
              InstallerUrl: https://example.com/x86.msi
            - Architecture: x64
              InstallerType: exe
              InstallerUrl: https://example.com/x64.exe
            - Architecture: x64
              InstallerType: wix
              InstallerUrl: https://example.com/x64.msi
            """);
        var (installer, note) = WinGetRepository.SelectInstaller(manifest);
        Assert.Equal("https://example.com/x64.msi", installer.Str("InstallerUrl"));
        Assert.Null(note);
    }

    [Fact]
    public void Falls_back_to_x86_on_x64_Windows()
    {
        var manifest = Manifest("""
            - Architecture: x86
              InstallerType: nullsoft
              InstallerUrl: https://example.com/setup.exe
            """);
        Assert.Equal("x86", WinGetRepository.SelectInstaller(manifest).Installer.Str("Architecture"));
    }

    [Fact]
    public void Uses_the_user_installer_when_the_vendor_publishes_no_machine_installer()
    {
        // The Claude desktop case: only a per-user installer exists.
        var manifest = Manifest("""
            - Architecture: x64
              InstallerType: exe
              Scope: user
              InstallerUrl: https://example.com/setup.exe
              InstallerSwitches:
                Silent: --silent
            """);
        var (installer, note) = WinGetRepository.SelectInstaller(manifest, "x64", "machine");
        Assert.Equal("user", installer.Str("Scope"));
        Assert.Contains("per-user", note, StringComparison.Ordinal);
    }

    [Fact]
    public void Root_values_are_inherited_and_switches_merged()
    {
        var manifest = Manifest("""
            - Architecture: x64
              InstallerUrl: https://example.com/setup.exe
              InstallerSwitches:
                Custom: /ALLUSERS
            """, """
            InstallerType: inno
            Scope: machine
            InstallerSwitches:
              Silent: /VERYSILENT
            """);
        var (installer, _) = WinGetRepository.SelectInstaller(manifest);
        Assert.Equal("inno", installer.Str("InstallerType"));
        Assert.Equal("/VERYSILENT", installer.Map("InstallerSwitches")!.Str("Silent"));
        Assert.Equal("/ALLUSERS", installer.Map("InstallerSwitches")!.Str("Custom"));
    }

    [Fact]
    public void A_zip_with_one_nested_installer_is_supported_but_ranks_below_a_plain_installer()
    {
        var manifest = Manifest("""
            - Architecture: x64
              InstallerType: zip
              NestedInstallerType: msi
              NestedInstallerFiles:
                - RelativeFilePath: app/setup.msi
              InstallerUrl: https://example.com/app.zip
            - Architecture: x64
              InstallerType: msi
              InstallerUrl: https://example.com/app.msi
            """);
        Assert.Equal("https://example.com/app.msi", WinGetRepository.SelectInstaller(manifest).Installer.Str("InstallerUrl"));
        var zipOnly = Manifest("""
            - Architecture: x64
              InstallerType: zip
              NestedInstallerType: msi
              NestedInstallerFiles:
                - RelativeFilePath: app/setup.msi
              InstallerUrl: https://example.com/app.zip
            """);
        Assert.Equal("msi", WinGetRepository.EffectiveType(WinGetRepository.SelectInstaller(zipOnly).Installer));
    }

    [Fact]
    public void Installers_without_a_silent_mode_are_skipped_and_explained()
    {
        var manifest = Manifest("""
            - Architecture: x64
              InstallerType: exe
              InstallModes: [interactive]
              InstallerUrl: https://example.com/setup.exe
            """);
        var ex = Assert.Throws<PackagerException>(() => WinGetRepository.SelectInstaller(manifest));
        Assert.Contains("no silent install mode", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Msix_only_apps_get_the_store_hint()
    {
        var manifest = Manifest("""
            - Architecture: x64
              InstallerType: msix
              InstallerUrl: https://example.com/app.msix
            """);
        Assert.Contains("MSIX", Assert.Throws<PackagerException>(() => WinGetRepository.SelectInstaller(manifest)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Expected_return_codes_map_to_Intune_types_without_overriding_the_standard_ones()
    {
        var manifest = YamlMap.Parse("""
            ExpectedReturnCodes:
              - InstallerReturnCode: 1
                ReturnResponse: packageInUse
              - InstallerReturnCode: 3010
                ReturnResponse: rebootRequiredToFinish
              - InstallerReturnCode: 1641
                ReturnResponse: cancelledByUser
              - InstallerReturnCode: 2
                ReturnResponse: rebootRequiredForInstall
            """);
        var codes = WinGetRepository.ConvertReturnCodes(manifest.Maps("ExpectedReturnCodes"));
        Assert.Equal(new[] { (1, "retry"), (2, "softReboot") }, codes.Select(c => (c.ReturnCode, c.Type)).ToArray());
    }

    [Theory]
    [InlineData("Mozilla.Firefox", "manifests/m/Mozilla/Firefox")]
    [InlineData("Microsoft.VisualStudioCode.Insiders", "manifests/m/Microsoft/VisualStudioCode/Insiders")]
    public void Manifest_path_follows_the_repository_layout(string id, string expected) => Assert.Equal(expected, WinGetRepository.ManifestPath(id));

    [Fact]
    public void Ids_with_path_characters_are_refused() => Assert.Throws<PackagerException>(() => WinGetRepository.ManifestPath("../etc"));
}

public class AppSearchTests
{
    private const string Table = """
        Name                          Id                        Version   Match         Source
        ----------------------------------------------------------------------------------------
        7-Zip                         7zip.7zip                 24.08     Moniker: 7zip winget
        7-Zip ZS                      mcmilk.7zip-zstd          24.08.0   Tag: 7zip     winget
        NanaZip                       M2Team.NanaZip            3.1.1080  Tag: 7-zip    winget
        Very long application name…   Some.Truncated.Packag…    1.0                     winget
        """;

    [Fact]
    public void Parses_the_winget_table_by_header_positions()
    {
        var rows = AppSearch.ParseWinGetTable(Table);
        Assert.Equal(4, rows.Count);
        Assert.Equal("7zip.7zip", rows[0].Id);
        Assert.Equal("24.08", rows[0].Version);
        Assert.Equal("Moniker: 7zip", rows[0].Match);
        Assert.True(rows[3].Truncated);
    }

    [Fact]
    public void Progress_lines_written_with_carriage_returns_are_ignored()
    {
        var rows = AppSearch.ParseWinGetTable("\r   -\r   \\\r" + Table.Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.Equal(4, rows.Count);
    }

    [Fact]
    public void Exact_name_beats_partial_matches()
    {
        var rows = AppSearch.ParseWinGetTable(Table);
        Assert.Equal("7zip.7zip", AppSearch.SelectMatch("7-zip", rows)!.Id);
        Assert.Equal("M2Team.NanaZip", AppSearch.SelectMatch("nanazip", rows)!.Id);
        Assert.Null(AppSearch.SelectMatch("zip", rows, strict: true));
        Assert.Throws<PackagerException>(() => AppSearch.SelectMatch("zip", rows));
    }

    [Fact]
    public void WinGet_wins_over_Chocolatey_when_both_have_an_exact_match()
    {
        AppMatch[] results =
        [
            new("FileZilla", "filezilla", "3.68.1", AppSource.Chocolatey),
            new("FileZilla", "TimKosse.FileZilla.Client", "3.68.1", AppSource.WinGet),
        ];
        Assert.Equal(AppSource.WinGet, AppSearch.SelectBest("FileZilla", results).Source);
        Assert.Equal(AppSource.Chocolatey, AppSearch.SelectBest("filezilla", results.Take(1)).Source);
    }

    [Theory]
    [InlineData("manifests/m/Mozilla/Firefox/133.0/Mozilla.Firefox.locale.en-US.yaml", "Mozilla.Firefox")]
    [InlineData("manifests/p/PuTTY/PuTTY/0.83.0.0/PuTTY.PuTTY.locale.en-US.yaml", "PuTTY.PuTTY")]
    [InlineData("README.md", null)]
    public void Ids_are_read_from_manifest_paths(string path, string? expected) => Assert.Equal(expected, AppSearch.IdFromManifestPath(path));
}

public class ChocolateyScriptTests
{
    [Fact]
    public void Reads_a_splatted_hashtable()
    {
        var info = ChocolateyScript.Read("""
            $ErrorActionPreference = 'Stop'
            $packageArgs = @{
              packageName    = $env:ChocolateyPackageName
              fileType       = 'exe'
              url64bit       = "https://download.example.com/app_$($env:ChocolateyPackageVersion)_x64.exe"
              checksum64     = 'ABCDEF'
              checksumType64 = 'sha256'
              silentArgs     = '/S'   # NSIS
              softwareName   = 'Example App*'
            }
            Install-ChocolateyPackage @packageArgs
            """, @"C:\pkg\tools", "1.2.3", "example");
        Assert.Contains("Install-ChocolateyPackage", info.Commands);
        Assert.Equal("https://download.example.com/app_1.2.3_x64.exe", info.Url64);
        Assert.Equal("ABCDEF", info.Checksum64);
        Assert.Equal("sha256", info.ChecksumType64);
        Assert.Equal("/S", info.SilentArgs);
        Assert.Equal("exe", info.FileType);
        Assert.Equal("Example App*", info.SoftwareName);
    }

    [Fact]
    public void Reads_named_and_positional_parameters_and_variables()
    {
        var info = ChocolateyScript.Read("""
            $url = 'https://example.com/setup-' + $env:ChocolateyPackageVersion + '.msi'
            $silent = "/qn /norestart"
            Install-ChocolateyPackage 'example' 'msi' $silent $url `
              -Checksum '1234' -ChecksumType 'sha256'
            """, null, "4.5", "example");
        Assert.Equal("https://example.com/setup-4.5.msi", info.Url);
        Assert.Equal("/qn /norestart", info.SilentArgs);
        Assert.Equal("msi", info.FileType);
        Assert.Equal("1234", info.Checksum);
    }

    [Fact]
    public void Finds_an_installer_embedded_in_the_package()
    {
        using var temp = new TempDirectory();
        var tools = Directory.CreateDirectory(temp.Combine("tools")).FullName;
        File.WriteAllText(Path.Combine(tools, "app_9.1_win64-setup.exe"), "MZ");
        var info = ChocolateyScript.Read("""
            $toolsDir = "$(Split-Path -parent $MyInvocation.MyCommand.Definition)"
            $packageArgs = @{
              packageName = 'app'
              fileType    = 'exe'
              file64      = Get-Item $toolsDir\*_win64-setup.exe
              silentArgs  = '/S'
            }
            Install-ChocolateyInstallPackage @packageArgs
            """, tools, "9.1", "app");
        Assert.Equal(Path.Combine(tools, "app_9.1_win64-setup.exe"), info.File64);
    }

    [Fact]
    public void Paths_outside_the_package_are_never_resolved()
    {
        using var temp = new TempDirectory();
        var tools = Directory.CreateDirectory(temp.Combine("tools")).FullName;
        var info = ChocolateyScript.Read("$file = Get-Item 'C:\\Windows\\*.exe'\nInstall-ChocolateyInstallPackage -PackageName x -FileType exe -File $file", tools, "1", "x");
        Assert.Null(info.File);
    }

    [Fact]
    public void Values_built_at_run_time_are_unknown_not_guessed()
    {
        var info = ChocolateyScript.Read("""
            $url = (Invoke-WebRequest https://example.com/latest).Links[0].href
            Install-ChocolateyPackage -PackageName x -Url $url -Checksum 'AA'
            """, null, "1", "x");
        Assert.Null(info.Url);
    }

    [Fact]
    public void Zip_packages_are_recognised_as_portable()
    {
        var info = ChocolateyScript.Read("Install-ChocolateyZipPackage -PackageName x -Url 'https://example.com/x.zip' -UnzipLocation $toolsDir", null, "1", "x");
        Assert.Equal(new[] { "Install-ChocolateyZipPackage" }, info.Commands);
    }

    [Theory]
    [InlineData("/qn /norestart /l*v \"C:\\temp\\x.log\"", "/qn /norestart")]
    [InlineData("/S /LOG=\"C:\\temp\\setup.log\"", "/S")]
    [InlineData("/VERYSILENT /log:C:\\x.log /NORESTART", "/VERYSILENT /NORESTART")]
    public void Log_switches_are_removed(string input, string expected) => Assert.Equal(expected, ChocolateyScript.RemoveLogArguments(input));

    [Fact]
    public void Feed_entries_that_are_not_approved_are_dropped()
    {
        var xml = """
            <feed xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">
              <entry><title>good</title><content src="https://community.chocolatey.org/api/v2/package/good/1.0" />
                <m:properties><d:Version>1.0</d:Version><d:IsApproved>true</d:IsApproved><d:PackageStatus>Approved</d:PackageStatus><d:DownloadCount>10</d:DownloadCount></m:properties></entry>
              <entry><title>bad</title><m:properties><d:Version>1.0</d:Version><d:IsApproved>false</d:IsApproved></m:properties></entry>
            </feed>
            """;
        var entries = ChocolateyRepository.ParseFeed(xml);
        var only = Assert.Single(entries);
        Assert.Equal("good", only.Id);
        Assert.Equal(10, only.DownloadCount);
    }
}
