using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Net;

/// <summary>
/// One shared HttpClient for the whole app, configured for corporate networks:
/// the system proxy with the signed-in user's credentials, TLS 1.2/1.3, automatic decompression,
/// and retries with back-off and Retry-After for transient failures.
/// </summary>
public static partial class Http
{
    private static readonly Lazy<HttpClient> SharedClient = new(Create);

    public static HttpClient Client => SharedClient.Value;

    public static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = WebRequest.DefaultWebProxy,
            DefaultProxyCredentials = CredentialCache.DefaultNetworkCredentials,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20,
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.UserAgent);
        return client;
    }

    public static bool IsTransient(HttpStatusCode status) => (int)status is 408 or 425 or 429 or 500 or 502 or 503 or 504;

    public static bool IsTransient(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } status } => IsTransient(status),
        HttpRequestException => true,
        TaskCanceledException { InnerException: TimeoutException } => true,
        IOException => true,
        _ => TransientMessage().IsMatch(exception.Message),
    };

    /// <summary>Retry-After when the server sends one (capped), otherwise exponential back-off: 2, 4, 8, 16 s.</summary>
    public static TimeSpan RetryDelay(int attempt, HttpResponseMessage? response, int capSeconds = 60)
    {
        var retryAfter = response?.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return TimeSpan.FromSeconds(Math.Min(delta.TotalSeconds, capSeconds));
        if (retryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) return TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, capSeconds));
        }
        return TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), capSeconds));
    }

    /// <summary>GET with retries. Returns null for 404 when <paramref name="allowNotFound"/> is set.</summary>
    public static async Task<string?> GetStringAsync(
        string uri,
        IProgressLog? log = null,
        IReadOnlyDictionary<string, string>? headers = null,
        bool allowNotFound = false,
        int attempts = 4,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout ?? TimeSpan.FromSeconds(100));
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                AddHeaders(request, headers);
                response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutSource.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
                if (!response.IsSuccessStatusCode)
                {
                    var body = await SafeReadAsync(response, timeoutSource.Token).ConfigureAwait(false);
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} from {uri}. {Trim(body)}", null, response.StatusCode);
                }
                return await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < attempts && !cancellationToken.IsCancellationRequested && (IsTransient(ex) || ex is OperationCanceledException))
            {
                var delay = RetryDelay(attempt, response);
                log?.Warn($"{uri} failed ({Describe(ex)}); retrying in {delay.TotalSeconds:N0} s (attempt {attempt + 1} of {attempts}).");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    /// <summary>
    /// Downloads to <paramref name="destination"/>.partial, then renames, so an interrupted download never
    /// leaves a file that looks complete. Reports progress, retries transient failures.
    /// </summary>
    public static async Task DownloadAsync(
        string uri,
        string destination,
        IProgressLog? log = null,
        IReadOnlyDictionary<string, string>? headers = null,
        int attempts = 4,
        CancellationToken cancellationToken = default)
    {
        var partial = destination + ".partial";
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                AddHeaders(request, headers);
                response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} from {uri}.", null, response.StatusCode);

                var total = response.Content.Headers.ContentLength;
                await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    var buffer = new byte[1 << 16];
                    long written = 0;
                    var lastReport = DateTime.UtcNow;
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    while (true)
                    {
                        // A stalled connection (no bytes for 2 minutes) is treated as a transient failure.
                        stall.CancelAfter(TimeSpan.FromMinutes(2));
                        int read;
                        try { read = await input.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            throw new IOException($"The download from {uri} stalled.");
                        }
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        written += read;
                        if (log is not null && DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(250))
                        {
                            lastReport = DateTime.UtcNow;
                            log.Progress(total is > 0 ? $"Downloading {Text.Bytes(written)} of {Text.Bytes(total.Value)}" : $"Downloading {Text.Bytes(written)}",
                                total is > 0 ? (double)written / total.Value : null);
                        }
                    }
                    if (total is > 0 && written != total.Value)
                        throw new IOException($"The download from {uri} ended early ({written:N0} of {total.Value:N0} bytes).");
                }
                Files.WithRetry(() => File.Move(partial, destination, overwrite: true));
                return;
            }
            catch (Exception ex) when (attempt < attempts && !cancellationToken.IsCancellationRequested && IsTransient(ex))
            {
                TryDelete(partial);
                var delay = RetryDelay(attempt, response);
                log?.Warn($"{uri} failed ({Describe(ex)}); retrying in {delay.TotalSeconds:N0} s (attempt {attempt + 1} of {attempts}).");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                TryDelete(partial);
                throw;
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    /// <summary>Quick reachability check for the environment report.</summary>
    public static async Task<(bool Ok, string Detail)> ProbeAsync(string uri, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var request = new HttpRequestMessage(HttpMethod.Head, uri);
            using var response = await Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            // Any HTTP answer proves the network path; 401/403/405 from an API root are normal.
            return (true, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, FriendlyError.Explain(ex));
        }
    }

    private static void AddHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null) return;
        foreach (var (key, value) in headers)
        {
            if (key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                var space = value.IndexOf(' ', StringComparison.Ordinal);
                request.Headers.Authorization = space > 0 ? new AuthenticationHeaderValue(value[..space], value[(space + 1)..]) : new AuthenticationHeaderValue(value);
            }
            else
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try { return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { return string.Empty; }
    }

    internal static string Trim(string? text, int max = 400)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        text = text.Trim();
        return text.Length <= max ? text : text[..max] + "...";
    }

    private static string Describe(Exception ex) => ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.Message;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"timed? ?out|connection (was )?(closed|reset|aborted)|remote name could not be resolved|temporar|unable to connect|an existing connection|ssl connection could not be established|no such host", RegexOptions.IgnoreCase)]
    private static partial Regex TransientMessage();
}
