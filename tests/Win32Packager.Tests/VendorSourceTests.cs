using System.Text.Json.Nodes;
using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Sources;

namespace Win32Packager.Tests;

public class EvergreenSelectionTests
{
    private static List<JsonObject> Rows(string json) => JsonNode.Parse(json)!.AsArray().OfType<JsonObject>().ToList();

    private const string Firefox = """
        [
          { "Version": "146.0", "Channel": "Current", "Language": "en-GB", "Architecture": "x64", "Type": "exe", "Sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "URI": "https://download-installer.cdn.mozilla.net/pub/firefox/releases/146.0/win64/en-GB/Firefox%20Setup%20146.0.exe" },
          { "Version": "146.0", "Channel": "Current", "Language": "en-GB", "Architecture": "x64", "Type": "msi", "Sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "URI": "https://download-installer.cdn.mozilla.net/pub/firefox/releases/146.0/win64/en-GB/Firefox%20Setup%20146.0.msi" },
          { "Version": "146.0", "Channel": "Current", "Language": "de", "Architecture": "x64", "Type": "msi", "URI": "https://download-installer.cdn.mozilla.net/pub/firefox/releases/146.0/win64/de/Firefox%20Setup%20146.0.msi" },
          { "Version": "146.0", "Channel": "Current", "Language": "en-GB", "Architecture": "x86", "Type": "msi", "URI": "https://download-installer.cdn.mozilla.net/pub/firefox/releases/146.0/win32/en-GB/Firefox%20Setup%20146.0.msi" },
          { "Version": "140.6.0esr", "Channel": "Extended Support", "Language": "en-GB", "Architecture": "x64", "Type": "msi", "URI": "https://download-installer.cdn.mozilla.net/pub/firefox/releases/140.6.0esr/win64/en-GB/Firefox%20Setup%20140.6.0esr.msi" },
          { "Version": "147.0b3", "Channel": "Beta", "Language": "en-GB", "Architecture": "x64", "Type": "msi", "URI": "https://download-installer.cdn.mozilla.net/pub/firefox/releases/147.0b3/win64/en-GB/Firefox%20Setup%20147.0b3.msi" },
          { "Version": "146.0", "Channel": "Current", "Language": "Multi", "Architecture": "x64", "Type": "msix", "URI": "https://download.mozilla.org/?product=firefox-msix-latest-ssl&os=win64" }
        ]
        """;

    [Fact]
    public void Picks_the_newest_stable_msi_for_the_architecture_and_locale()
    {
        var download = EvergreenSource.Select("MozillaFirefox", Rows(Firefox), "x64", "machine", "en-GB", out _)!;
        Assert.Equal("146.0", download.Version);
        Assert.EndsWith("win64/en-GB/Firefox%20Setup%20146.0.msi", download.Url, StringComparison.Ordinal);
        Assert.Equal(new string('B', 64), download.Sha256);
        Assert.Equal("evergreen", download.SourceType);
        Assert.Equal("MozillaFirefox", download.SourceId);
    }

    [Fact]
    public void Beta_and_other_pre_release_channels_are_never_chosen_even_when_newer()
    {
        var download = EvergreenSource.Select("MozillaFirefox", Rows(Firefox), "x64", "machine", null, out _)!;
        Assert.DoesNotContain("147.0b3", download.Url, StringComparison.Ordinal);
    }

    [Fact]
    public void Edge_stable_enterprise_beats_consumer_and_beta()
    {
        var rows = Rows("""
            [
              { "Version": "143.0.3650.75", "Channel": "Stable", "Release": "Consumer", "Architecture": "x64", "Type": "msi", "URI": "https://msedge.sf.dl.delivery.mp.microsoft.com/consumer.msi" },
              { "Version": "143.0.3650.75", "Channel": "Stable", "Release": "Enterprise", "Architecture": "x64", "Type": "msi", "URI": "https://msedge.sf.dl.delivery.mp.microsoft.com/enterprise.msi" },
              { "Version": "144.0.3719.11", "Channel": "Beta", "Release": "Enterprise", "Architecture": "x64", "Type": "msi", "URI": "https://msedge.sf.dl.delivery.mp.microsoft.com/beta.msi" },
              { "Version": "145.0.3740.1", "Channel": "Dev", "Release": "Enterprise", "Architecture": "x64", "Type": "msi", "URI": "https://msedge.sf.dl.delivery.mp.microsoft.com/dev.msi" }
            ]
            """);
        var download = EvergreenSource.Select("MicrosoftEdge", rows, "x64", "machine", null, out _)!;
        Assert.Equal("https://msedge.sf.dl.delivery.mp.microsoft.com/enterprise.msi", download.Url);
    }

    [Fact]
    public void A_machine_install_prefers_the_system_installer_over_the_user_one()
    {
        var rows = Rows("""
            [
              { "Version": "1.106.0", "Channel": "Stable", "Platform": "win32-x64-user", "Architecture": "x64", "Type": "exe", "URI": "https://update.code.visualstudio.com/user.exe" },
              { "Version": "1.106.0", "Channel": "Stable", "Platform": "win32-x64", "Architecture": "x64", "Type": "exe", "URI": "https://update.code.visualstudio.com/system.exe" }
            ]
            """);
        Assert.EndsWith("system.exe", EvergreenSource.Select("MicrosoftVisualStudioCode", rows, "x64", "machine", null, out _)!.Url, StringComparison.Ordinal);
        Assert.EndsWith("user.exe", EvergreenSource.Select("MicrosoftVisualStudioCode", rows, "x64", "user", null, out _)!.Url, StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_suitable_gives_a_reason_instead_of_a_guess()
    {
        var rows = Rows("""[ { "Version": "2.0", "Channel": "Insider", "Architecture": "x64", "Type": "msi", "URI": "https://example.com/a.msi" }, { "Version": "1.0", "Architecture": "arm64", "Type": "msi", "URI": "https://example.com/arm.msi" }, { "Version": "1.0", "Architecture": "x64", "Type": "msi", "URI": "http://example.com/insecure.msi" } ]""");
        Assert.Null(EvergreenSource.Select("App", rows, "x64", "machine", null, out var reason));
        Assert.Contains("no stable MSI or EXE", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Apps_are_matched_on_letters_and_digits()
    {
        EvergreenApp[] apps = [new("NotepadPlusPlus", "Notepad++", null), new("MozillaFirefox", "Mozilla Firefox", null), new("7zip", "7-Zip", null)];
        Assert.Equal("NotepadPlusPlus", EvergreenSource.Match(apps, [Names.Key("Notepad++")])!.Name);
        Assert.Equal("MozillaFirefox", EvergreenSource.Match(apps, [Names.Key("mozilla firefox")])!.Name);
        Assert.Equal("7zip", EvergreenSource.Match(apps, [Names.Key("7-Zip")])!.Name);
        Assert.Null(EvergreenSource.Match(apps, [Names.Key("Chrome")]));
    }

    [Fact]
    public void Msi_properties_are_taken_from_the_manifest_arguments()
    {
        var (silent, properties) = EvergreenSource.SplitArguments("/passive /norestart DONOTCREATEDESKTOPSHORTCUT=TRUE ALLUSERS=1");
        Assert.Equal("/passive /norestart DONOTCREATEDESKTOPSHORTCUT=TRUE ALLUSERS=1", silent);
        Assert.Equal("DONOTCREATEDESKTOPSHORTCUT=TRUE ALLUSERS=1", properties);
        var (noSilent, noProperties) = EvergreenSource.SplitArguments(null);
        Assert.Null(noSilent);
        Assert.Null(noProperties);
    }
}

public class GitHubReleaseTests
{
    private const string Release = """
        {
          "tag_name": "v8.8.7", "name": "Notepad++ 8.8.7 release", "draft": false, "prerelease": false,
          "html_url": "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/tag/v8.8.7",
          "assets": [
            { "name": "npp.8.8.7.Installer.x64.exe", "browser_download_url": "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.8.7/npp.8.8.7.Installer.x64.exe", "digest": "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc" },
            { "name": "npp.8.8.7.Installer.exe", "browser_download_url": "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.8.7/npp.8.8.7.Installer.exe" },
            { "name": "npp.8.8.7.Installer.arm64.exe", "browser_download_url": "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.8.7/npp.8.8.7.Installer.arm64.exe" },
            { "name": "npp.8.8.7.portable.x64.zip", "browser_download_url": "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.8.7/npp.8.8.7.portable.x64.zip" },
            { "name": "npp.8.8.7.portable.x64.exe", "browser_download_url": "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.8.7/npp.8.8.7.portable.x64.exe" }
          ]
        }
        """;

    private static JsonObject Parse(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void Picks_the_installer_for_the_architecture_with_its_GitHub_digest()
    {
        var download = GitHubReleases.Select("notepad-plus-plus/notepad-plus-plus", Parse(Release), "x64", null)!;
        Assert.Equal("8.8.7", download.Version);
        Assert.EndsWith("Installer.x64.exe", download.Url, StringComparison.Ordinal);
        Assert.Equal(new string('C', 64), download.Sha256);
        Assert.EndsWith("Installer.arm64.exe", GitHubReleases.Select("notepad-plus-plus/notepad-plus-plus", Parse(Release), "arm64", null)!.Url, StringComparison.Ordinal);
    }

    [Fact]
    public void Pre_releases_are_never_used()
        => Assert.Null(GitHubReleases.Select("a/b", Parse(Release.Replace("\"prerelease\": false", "\"prerelease\": true", StringComparison.Ordinal)), "x64", null));

    [Fact]
    public void A_file_pattern_overrides_the_automatic_choice()
        => Assert.EndsWith("npp.8.8.7.Installer.exe", GitHubReleases.Select("a/b", Parse(Release), "x64", @"Installer\.exe$")!.Url, StringComparison.Ordinal);

    [Theory]
    [InlineData("https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.8.7/npp.exe", "notepad-plus-plus/notepad-plus-plus")]
    [InlineData("https://www.7-zip.org/a/7z2501-x64.msi", null)]
    public void The_repository_is_read_from_a_release_download_link(string url, string? expected) => Assert.Equal(expected, GitHubReleases.RepoFromUrl(url));
}

public class ResolverOrderTests
{
    private static SourceCandidate C(string source, string? version, int priority)
        => new(source, version, new BuildRequest { OutputPath = "C:\\P" }, priority is 0 or 1 or 2 or 5, priority);

    [Fact]
    public void Newest_version_wins_and_ties_go_to_the_stronger_integrity_check()
    {
        var list = new List<SourceCandidate> { C("Chocolatey", "24.09", 5), C("WinGet", "24.08", 0), C("Vendor (Evergreen)", "24.09", 1), C("GitHub", "24.09", 4) };
        LatestResolver.Order(list);
        Assert.Equal(new[] { "Vendor (Evergreen)", "GitHub", "Chocolatey", "WinGet" }, list.Select(c => c.Source).ToArray());
    }

    [Fact]
    public void A_catalogue_link_comes_first()
    {
        var list = new List<SourceCandidate> { C("WinGet", "30.0", 0), C("Download link", null, -1) };
        LatestResolver.Order(list);
        Assert.Equal("Download link", list[0].Source);
    }
}

public class CatalogueTests
{
    [Fact]
    public void A_link_needs_https_and_a_signer()
    {
        Assert.Throws<PackagerException>(() => new CatalogueEntry { Name = "App", Url = "http://vendor.example/setup.msi", ExpectedPublisher = ["Vendor Ltd"] }.Validate());
        Assert.Throws<PackagerException>(() => new CatalogueEntry { Name = "App", Url = "https://vendor.example/setup.msi" }.Validate());
        new CatalogueEntry { Name = "App", Url = "https://vendor.example/setup.msi", ExpectedPublisher = ["Vendor Ltd"] }.Validate();
        new CatalogueEntry { Name = "App", GitHubRepo = "vendor/app" }.Validate();
        Assert.Throws<PackagerException>(() => new CatalogueEntry { Name = "App", GitHubRepo = "vendor/app", Url = "https://x.example/a.msi" }.Validate());
    }

    [Fact]
    public void Entries_are_found_by_name_ignoring_case_and_punctuation()
    {
        CatalogueEntry[] entries = [new() { Name = "Acme Client", GitHubRepo = "acme/client" }];
        Assert.NotNull(Catalogue.Find(entries, "acme-client"));
        Assert.Null(Catalogue.Find(entries, "acme"));
    }
}

public class EvergreenErrorTests
{
    [Fact]
    public void Clixml_error_from_Windows_PowerShell_is_reduced_to_its_message()
    {
        const string clixml = """#< CLIXML<Objs Version="1.1.0.1" xmlns="http://schemas.microsoft.com/powershell/2004/04"><S S="Error">Get-ChildItem : Cannot find path 'C:\Users\someone\OneDrive - Contoso\Documents\WindowsPowerShell\Modules\Evergreen\2611.2880.0\Private' because it does not exist._x000D__x000A_</S><S S="Error">At C:\Users\someone\Evergreen.psm1:37 char:15_x000D__x000A_</S></Objs>""";
        var message = EvergreenSource.ReadableError(clixml);
        Assert.StartsWith("Get-ChildItem : Cannot find path", message, StringComparison.Ordinal);
        Assert.EndsWith("because it does not exist.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("CLIXML", message, StringComparison.Ordinal);
        Assert.DoesNotContain("_x000D_", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_text_is_returned_unchanged()
    {
        Assert.Equal("Evergreen could not be loaded.", EvergreenSource.ReadableError("  Evergreen could not be loaded.  "));
    }

    [Fact]
    public void Own_module_copy_is_outside_Documents()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(documents)) Assert.False(EvergreenSource.ModulePath.StartsWith(documents, StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith(Path.Combine("Win32Packager", "Modules", "Evergreen"), EvergreenSource.ModulePath, StringComparison.Ordinal);
    }
}

public class EvergreenPreludeTests
{
    [Fact]
    public async Task Prelude_parses_in_Windows_PowerShell()
    {
        // Runs on the Windows CI runner; elsewhere there is no Windows PowerShell to ask.
        if (!File.Exists(WindowsPowerShell.Path)) return;
        var file = Path.Combine(Path.GetTempPath(), $"evergreen-prelude-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(file, EvergreenSource.Prelude, new System.Text.UTF8Encoding(true));
        try
        {
            var script = $"$e = $null; [void][System.Management.Automation.Language.Parser]::ParseFile('{file}', [ref]$null, [ref]$e); if ($e) {{ $e | ForEach-Object {{ Write-Output $_.Message }}; exit 1 }}";
            var (code, output, error) = await WindowsPowerShell.RunScriptAsync(script);
            Assert.True(code == 0, "Parse errors: " + output + error);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
