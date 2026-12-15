using System.Text.Json;
using Win32Packager.Core.Common;
using Win32Packager.Core.Updating;

namespace Win32Packager.Tests;

public class AppUpdateTests
{
    private static object Release(string tag, bool preview = false, bool draft = false, bool complete = true) => new
    {
        tag_name = tag, draft, prerelease = preview,
        assets = new[] {
            new { name = ReleaseManifest.Executable, size = 100000, state = "uploaded" },
            new { name = ReleaseManifest.Checksum, size = 100, state = complete ? "uploaded" : "new" },
        },
    };

    [Fact]
    public void Chooses_only_newer_complete_releases_and_never_drafts()
    {
        var data = JsonSerializer.Serialize(new[] { Release("v3.1.0"), Release("v3.12.0", draft: true), Release("v3.11.0", complete: false),
            Release("v3.10.0", preview: true), Release("v3.2.0"), Release("v3.9.0-rc1"), Release("v3.1.0/other") });
        var current = new Version(3, 1, 0);
        Assert.Equal("v3.2.0", ReleaseManifest.Choose(data, current, false)?.Tag);
        Assert.Equal("v3.10.0", ReleaseManifest.Choose(data, current, true)?.Tag);
        Assert.Null(ReleaseManifest.Choose(data, new Version(3, 10, 0), true));
    }

    [Fact]
    public void Checksum_must_name_the_exact_executable()
    {
        var hash = new string('A', 64);
        Assert.Equal(hash, ReleaseManifest.ParseChecksum(hash.ToLowerInvariant() + "  DeployHarbour.exe\r\n"));
        Assert.Throws<PackagerException>(() => ReleaseManifest.ParseChecksum(hash + "  Other.exe"));
        Assert.Throws<PackagerException>(() => ReleaseManifest.ParseChecksum(hash + "  DeployHarbour.exe\n" + hash));
    }

    [Fact]
    public async Task Rejects_executable_bytes_that_do_not_match_the_verified_hash()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine(ReleaseManifest.Executable);
        await File.WriteAllTextAsync(path, "trusted fixture");
        var hash = Files.Sha256(path);
        await ReleaseManifest.VerifyAsync(path, hash);
        await File.WriteAllTextAsync(path, "changed after download");
        await Assert.ThrowsAsync<PackagerException>(() => ReleaseManifest.VerifyAsync(path, hash));
    }
}
