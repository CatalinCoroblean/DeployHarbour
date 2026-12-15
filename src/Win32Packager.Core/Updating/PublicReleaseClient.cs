using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Updating;

/// <summary>Anonymous read-only access to the official public DeployHarbour release feed.</summary>
public sealed class PublicReleaseClient
{
    public const string Repository = "https://github.com/CatalinCoroblean/DeployHarbour";
    private const string ApiRoot = "https://api.github.com/repos/CatalinCoroblean/DeployHarbour/releases";
    private const int ManifestLimit = 4 * 1024 * 1024;
    private static readonly HttpClient AnonymousHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly HttpClient _http;

    public PublicReleaseClient() : this(AnonymousHttp) { }
    internal PublicReleaseClient(HttpClient http) => _http = http;

    public async Task<AppRelease?> CheckAsync(Version current, bool includePreviews, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var json = await ReadJsonAsync(new Uri(ApiRoot + "?per_page=50"), deadline.Token).ConfigureAwait(false);
        return ReleaseManifest.Choose(json, current, includePreviews);
    }

    public async Task DownloadAsync(AppRelease release, string folder, CancellationToken cancellationToken = default)
    {
        if (release.Version.Build < 0 || release.Version.Revision >= 0 || release.Tag != $"v{release.Version}")
            throw new PackagerException("The public release tag does not match its version.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var json = await ReadJsonAsync(new Uri(ApiRoot + "/tags/" + release.Tag), token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var entry = doc.RootElement;
        if (entry.GetProperty("tag_name").GetString() != release.Tag || entry.GetProperty("draft").GetBoolean() ||
            entry.GetProperty("prerelease").GetBoolean() != release.IsPreview)
            throw new PackagerException("The release changed after the update check. Check for updates again.");

        var exe = FindAsset(entry, ReleaseManifest.Executable, ReleaseManifest.MaxExecutableBytes);
        var checksum = FindAsset(entry, ReleaseManifest.Checksum, 1024);
        if (exe.Id == checksum.Id) throw new PackagerException("GitHub returned conflicting public release assets.");
        await DownloadAssetAsync(checksum, Path.Combine(folder, ReleaseManifest.Checksum), token).ConfigureAwait(false);
        await DownloadAssetAsync(exe, Path.Combine(folder, ReleaseManifest.Executable), token).ConfigureAwait(false);
    }

    private async Task<string> ReadJsonAsync(Uri uri, CancellationToken token)
    {
        using var response = await SendAsync(uri, "application/vnd.github+json", token).ConfigureAwait(false);
        RequireOk(response, releaseMetadata: true);
        using var body = new MemoryStream();
        await CopyBoundedAsync(response, body, ManifestLimit, token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(body.GetBuffer(), 0, checked((int)body.Length));
    }

    private static (long Id, long Size) FindAsset(JsonElement release, string expectedName, long limit)
    {
        var matches = release.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("name").GetString() == expectedName).ToList();
        if (matches.Count != 1 || matches[0].GetProperty("state").GetString() != "uploaded" ||
            !matches[0].GetProperty("size").TryGetInt64(out var size) || size < 1 || size > limit ||
            !matches[0].GetProperty("id").TryGetInt64(out var id) || id < 1)
            throw new PackagerException($"The public release is missing a usable {expectedName} asset.");
        return (id, size);
    }

    private async Task DownloadAssetAsync((long Id, long Size) asset, string output, CancellationToken token)
    {
        var apiUri = new Uri(ApiRoot + "/assets/" + asset.Id.ToString(CultureInfo.InvariantCulture));
        using var response = await SendAsync(apiUri, "application/octet-stream", token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            var cdn = response.Headers.Location;
            if (!IsTrustedAssetLocation(cdn))
                throw new PackagerException("GitHub redirected the update outside its approved HTTPS asset hosts.");
            using var download = await SendAsync(cdn!, "application/octet-stream", token, gitHubApi: false).ConfigureAwait(false);
            RequireOk(download, releaseMetadata: false);
            await WriteAssetAsync(download, output, asset.Size, token).ConfigureAwait(false);
            return;
        }
        RequireOk(response, releaseMetadata: false);
        await WriteAssetAsync(response, output, asset.Size, token).ConfigureAwait(false);
    }

    internal static bool IsTrustedAssetLocation(Uri? uri)
        => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 } &&
           uri.Scheme == Uri.UriSchemeHttps &&
           uri.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    private static async Task WriteAssetAsync(HttpResponseMessage response, string output, long size, CancellationToken token)
    {
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        if (await CopyBoundedAsync(response, file, size, token).ConfigureAwait(false) != size)
            throw new PackagerException("The size of the public release asset did not match GitHub’s manifest.");
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, string accept, CancellationToken token, bool gitHubApi = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd(AppInfo.UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        if (gitHubApi) request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private static void RequireOk(HttpResponseMessage response, bool releaseMetadata)
    {
        if (response.StatusCode == HttpStatusCode.OK) return;
        if ((int)response.StatusCode is 403 or 429 && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
            remaining.Contains("0", StringComparer.Ordinal))
            throw new PackagerException("GitHub’s anonymous update check is rate-limited. Try again in a little while.");
        if (response.StatusCode == HttpStatusCode.NotFound && releaseMetadata)
            throw new PackagerException("The public release feed or selected release is not available yet.");
        throw new PackagerException($"GitHub could not provide the public update (HTTP {(int)response.StatusCode}). Try again later.");
    }

    private static async Task<long> CopyBoundedAsync(HttpResponseMessage response, Stream target, long limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit) throw new PackagerException("The GitHub response exceeded the update size limit.");
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > limit) throw new PackagerException("The GitHub response exceeded the update size limit.");
            await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
        return total;
    }
}
