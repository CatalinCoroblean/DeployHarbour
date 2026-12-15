using System.Text;
using Win32Packager.Core.Common;
using Win32Packager.Core.Inspection;
using Win32Packager.Core.Net;

namespace Win32Packager.Tests;

public class TextTests
{
    [Theory]
    [InlineData("Mozilla Firefox", "Mozilla_Firefox")]
    [InlineData("  ..Odd//Name..  ", "Odd_Name")]
    [InlineData("", "App")]
    [InlineData("7-Zip 24.08 (x64)", "7-Zip_24.08_x64")]
    public void SafeName_keeps_only_safe_characters(string input, string expected) => Assert.Equal(expected, Text.SafeName(input));

    [Fact]
    public void SafeName_is_at_most_60_characters() => Assert.True(Text.SafeName(new string('a', 200)).Length <= 60);

    [Theory]
    [InlineData("O'Brien", "'O''Brien'")]
    [InlineData("Café ’quoted’", "'Café ’’quoted’’'")]
    [InlineData("", "''")]
    public void PsLiteral_doubles_every_kind_of_single_quote(string input, string expected) => Assert.Equal(expected, Text.ToPsLiteral(input));

    [Fact]
    public void PsLiteral_refuses_control_characters() => Assert.Throws<ArgumentException>(() => Text.ToPsLiteral("bad\u0001value"));

    [Theory]
    [InlineData("7-Zip * (x64)", "7-Zip 24.08 (x64)", true)]
    [InlineData("7-Zip * (x64)", "7-Zip 24.08 (x86)", false)]
    [InlineData("Mozilla Firefox*", "mozilla firefox (x64 en-GB)", true)]
    [InlineData("Notepad`+`+*", "Notepad++ (64-bit x64)", true)]
    [InlineData("App `[beta`]", "App [beta]", true)]
    [InlineData("App?", "Apps", true)]
    [InlineData("[AB]pp", "Bpp", true)]
    public void WildcardMatch_follows_PowerShell_like(string pattern, string text, bool expected) => Assert.Equal(expected, Text.WildcardMatch(pattern, text));

    [Fact]
    public void DisplayNamePattern_replaces_the_version_so_updates_still_match()
    {
        Assert.Equal("7-Zip * (x64)", Text.DisplayNamePattern("7-Zip 24.08 (x64)", "24.08"));
        Assert.Equal("Tool 1", Text.DisplayNamePattern("Tool 1", "1"));       // versions under 3 characters are left alone
        Assert.Equal("Setup `[x64`] *", Text.DisplayNamePattern("Setup [x64] 2.10", "2.10")); // wildcard characters are escaped
    }

    [Theory]
    [InlineData("24.08", "24.8")]
    [InlineData("v1.2.3.4.5", "1.2.3.4")]
    [InlineData("3", "3.0")]
    [InlineData("133.0b1", "133.0")]
    public void NormalizeVersion_reads_leading_numbers(string input, string expected) => Assert.Equal(Version.Parse(expected), Text.NormalizeVersion(input));

    [Fact]
    public void NormalizeVersion_returns_null_without_digits() => Assert.Null(Text.NormalizeVersion("latest"));

    [Fact]
    public void Count_never_writes_brackets()
    {
        Assert.Equal("1 app", Text.Count(1, "app"));
        Assert.Equal("3 apps", Text.Count(3, "app"));
        Assert.Equal("2 entries", Text.Count(2, "entry", "entries"));
    }

    [Fact]
    public void Greeting_uses_the_time_of_day_only()
    {
        Assert.Equal("Good morning", Text.Greeting(new DateTime(2026, 1, 1, 8, 0, 0)));
        Assert.Equal("Good afternoon", Text.Greeting(new DateTime(2026, 1, 1, 13, 0, 0)));
        Assert.Equal("Good evening", Text.Greeting(new DateTime(2026, 1, 1, 20, 0, 0)));
    }
}

public class FriendlyErrorTests
{
    [Theory]
    [InlineData("AADSTS65001: The user or administrator has not consented", "consent")]
    [InlineData("Response status code does not indicate success: 403 (Forbidden).", "Intune Administrator")]
    [InlineData("API rate limit exceeded for 1.2.3.4 (403)", "GitHub rate-limited")]
    [InlineData("No such host is known. (api.github.com:443)", "DNS")]
    [InlineData("AADSTS53003: Access has been blocked by Conditional Access policies", "Conditional Access")]
    public void Explains_common_failures_and_keeps_the_original(string raw, string expected)
    {
        var text = FriendlyError.Explain(raw);
        Assert.Contains(expected, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(raw.Trim(), text, StringComparison.Ordinal);
    }

    [Fact]
    public void Rate_limit_wins_over_the_generic_403_rule()
        => Assert.StartsWith("GitHub", FriendlyError.Explain("API rate limit exceeded (HTTP 403 Forbidden)"), StringComparison.Ordinal);

    [Fact]
    public void Messages_written_for_people_are_left_alone()
        => Assert.Equal("Plain message.", FriendlyError.Explain(new PackagerException("Plain message.")));
}

public class FileKindTests
{
    [Fact]
    public void Detects_installers_by_content_not_name()
    {
        Assert.Equal(FileKind.Msi, InstallerFile.Detect([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]));
        Assert.Equal(FileKind.Exe, InstallerFile.Detect("MZ\u0090\0"u8));
        Assert.Equal(FileKind.Zip, InstallerFile.Detect([0x50, 0x4B, 0x03, 0x04, 0, 0]));
        Assert.Equal(FileKind.Html, InstallerFile.Detect("\r\n  <!DOCTYPE html><html>"u8));
        Assert.Equal(FileKind.Unknown, InstallerFile.Detect("hello"u8));
    }

    [Fact]
    public void A_web_page_instead_of_an_installer_stops_with_a_clear_reason()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "<html><body>Please sign in</body></html>");
            var ex = Assert.Throws<PackagerException>(() => InstallerFile.Assert(path, "https://vendor.example/setup.exe"));
            Assert.Contains("web page", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class TechnologyTests
{
    [Theory]
    [InlineData("xx.wixburn yy", "burn")]
    [InlineData("Inno Setup Setup Data (6.2.0)", "inno")]
    [InlineData("Nullsoft.NSIS.exehead", "nullsoft")]
    [InlineData("nothing known here", "exe")]
    public void Recognises_setup_stubs_from_ascii_markers(string content, string expected)
        => Assert.Equal(expected, InstallerTechnology.DetectFromBytes(Encoding.Latin1.GetBytes(content)));

    [Fact]
    public void Recognises_utf16_markers_in_version_resources()
        => Assert.Equal("installshield", InstallerTechnology.DetectFromBytes(Encoding.Unicode.GetBytes("CompanyName InstallShield Software")));

    [Fact]
    public void Unknown_technologies_have_suggestions_but_are_not_marked_proven()
    {
        var defaults = InstallerTechnology.For("installshield");
        Assert.False(defaults.Supported);
        Assert.NotNull(defaults.SuggestInstall);
        Assert.True(InstallerTechnology.For("inno").Supported);
    }

    [Fact]
    public void Publisher_pin_is_an_exact_match_not_a_substring()
    {
        var signature = new SignatureInfo { Status = "Valid", CommonName = "Mozilla Corporation", Thumbprint = "ABCDEF0123456789ABCDEF0123456789ABCDEF01" };
        Assert.True(Authenticode.MatchesPin(signature, ["mozilla corporation"]));
        Assert.True(Authenticode.MatchesPin(signature, ["ab cd ef 0123456789ABCDEF0123456789ABCDEF01"]));
        Assert.False(Authenticode.MatchesPin(signature, ["Mozilla"]));
        Assert.False(Authenticode.MatchesPin(new SignatureInfo { CommonName = "Not Mozilla Corporation" }, ["Mozilla Corporation"]));
    }
}
