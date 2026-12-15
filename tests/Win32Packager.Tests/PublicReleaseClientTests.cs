using System.Net;
using System.Text;
using System.Text.Json;
using Win32Packager.Core.Common;
using Win32Packager.Core.Updating;

namespace Win32Packager.Tests;

public class PublicReleaseClientTests
{
    private const string ApiRoot = "https://api.github.com/repos/CatalinCoroblean/DeployHarbour/releases";

    private static object Release(bool preview = false, string tag = "v3.2.0") => new
    {
        tag_name = tag, draft = false, prerelease = preview,
        assets = new[]
        {
            new { id = 101, name = ReleaseManifest.Executable, size = 3, state = "uploaded", browser_download_url = "https://not-github.invalid/payload" },
            new { id = 202, name = ReleaseManifest.Checksum, size = 3, state = "uploaded", browser_download_url = "https://not-github.invalid/checksum" },
        },
    };

    [Fact]
    public async Task Public_feed_uses_anonymous_get_on_the_exact_repo_and_respects_preview_opt_in()
    {
        var h = new FakeHandler(req =>
        {
            Assert.Equal(ApiRoot + "?per_page=50", req.RequestUri!.AbsoluteUri);
            Assert.Equal("application/vnd.github+json", Assert.Single(req.Headers.Accept).MediaType);
            return Json(new[] { Release(preview: true) });
        });
        using var http = new HttpClient(h);
        var client = new PublicReleaseClient(http);
        Assert.Null(await client.CheckAsync(new Version(3, 1, 0), false));
        Assert.Equal("v3.2.0", (await client.CheckAsync(new Version(3, 1, 0), true))?.Tag);
    }

    [Fact]
    public async Task Public_download_uses_exact_asset_ids_and_only_the_pinned_cdn()
    {
        var h = new FakeHandler(req => req.RequestUri!.AbsoluteUri switch
        {
            ApiRoot + "/tags/v3.2.0" => Json(Release()),
            ApiRoot + "/assets/202" => Bytes("sum"),
            ApiRoot + "/assets/101" => Redirect("https://release-assets.githubusercontent.com/fixture?key=xyz"),
            "https://release-assets.githubusercontent.com/fixture?key=xyz" => Bytes("exe"),
            _ => throw new InvalidOperationException("Unexpected request host or URL."),
        });
        using var http = new HttpClient(h);
        using var temp = new TempDirectory();
        var target = Directory.CreateDirectory(temp.Combine("update")).FullName;
        await new PublicReleaseClient(http).DownloadAsync(new("v3.2.0", new Version(3, 2, 0), false), target);
        Assert.Equal("sum", await File.ReadAllTextAsync(Path.Combine(target, ReleaseManifest.Checksum)));
        Assert.Equal("exe", await File.ReadAllTextAsync(Path.Combine(target, ReleaseManifest.Executable)));
        Assert.Equal(4, h.RequestCount);
    }

    [Fact]
    public async Task Refuses_changed_release_classification_before_any_asset_download()
    {
        var h = new FakeHandler(req =>
        {
            Assert.Equal(ApiRoot + "/tags/v3.2.0", req.RequestUri!.AbsoluteUri);
            return Json(Release(preview: true));
        });
        using var http = new HttpClient(h);
        using var temp = new TempDirectory();
        await Assert.ThrowsAsync<PackagerException>(() => new PublicReleaseClient(http)
            .DownloadAsync(new("v3.2.0", new Version(3, 2, 0), false), temp.Combine("unused")));
        Assert.Equal(1, h.RequestCount);
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com.evil.test/file")]
    [InlineData("http://release-assets.githubusercontent.com/file")]
    [InlineData("https://release-assets.githubusercontent.com:9443/file")]
    [InlineData("https://user@release-assets.githubusercontent.com/file")]
    [InlineData("https://github.com/CatalinCoroblean/Win32Packager/releases")]
    public void Blocks_lookalike_or_unpinned_download_locations(string location)
        => Assert.False(PublicReleaseClient.IsTrustedAssetLocation(new Uri(location)));

    [Fact]
    public async Task Stops_a_public_response_exceeding_manifest_size()
    {
        var h = new FakeHandler(req => req.RequestUri!.AbsoluteUri switch
        {
            ApiRoot + "/tags/v3.2.0" => Json(Release()),
            ApiRoot + "/assets/202" => Bytes("too long"),
            _ => throw new InvalidOperationException("Unexpected request URL."),
        });
        using var http = new HttpClient(h);
        using var temp = new TempDirectory();
        var target = Directory.CreateDirectory(temp.Combine("update")).FullName;
        await Assert.ThrowsAsync<PackagerException>(() => new PublicReleaseClient(http)
            .DownloadAsync(new("v3.2.0", new Version(3, 2, 0), false), target));
        Assert.Equal(2, h.RequestCount);
    }

    private static HttpResponseMessage Json(object value)
        => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Bytes(string value)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes(value)) };
    private static HttpResponseMessage Redirect(string value)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(value);
        return response;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(send(request));
        }
    }
}
