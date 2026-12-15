using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using Win32Packager.Core.Common;
using Win32Packager.Core.Net;

namespace Win32Packager.Core.Publishing;

/// <summary>
/// Microsoft Graph sign-in with MSAL. The default client is "Microsoft Graph Command Line Tools", the public client
/// Connect-MgGraph uses, so tenants that already consented for Microsoft Graph PowerShell need no new consent.
/// Organisations with their own app registration enter its client ID in Settings. Tokens are cached per user,
/// encrypted with DPAPI, so a tenant stays signed in between runs.
/// </summary>
public sealed class GraphAuth
{
    public const string DefaultClientId = "14d82eec-204b-4c2f-b7e8-296a70dab67e";
    public static readonly string[] Scopes = ["DeviceManagementApps.ReadWrite.All", "Group.ReadBasic.All", "User.Read"];

    private static readonly SemaphoreSlim CacheGate = new(1, 1);
    private static MsalCacheHelper? _cacheHelper;
    private readonly string _clientId;

    public GraphAuth(string? clientId = null) => _clientId = string.IsNullOrWhiteSpace(clientId) ? DefaultClientId : clientId.Trim();

    private async Task<IPublicClientApplication> CreateAsync(string tenant)
    {
        var app = PublicClientApplicationBuilder.Create(_clientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, string.IsNullOrWhiteSpace(tenant) ? "organizations" : tenant.Trim())
            .WithRedirectUri("http://localhost")
            .WithClientName(AppInfo.Name)
            .WithClientVersion(AppInfo.Version)
            .Build();
        await CacheGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cacheHelper is null)
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                var properties = new StorageCreationPropertiesBuilder(Path.GetFileName(AppPaths.TokenCache), AppPaths.DataRoot).Build();
                _cacheHelper = await MsalCacheHelper.CreateAsync(properties).ConfigureAwait(false);
            }
            _cacheHelper.RegisterCache(app.UserTokenCache);
        }
        finally
        {
            CacheGate.Release();
        }
        return app;
    }

    /// <summary>Silent first (cached account for that tenant), then browser or device code.</summary>
    public async Task<GraphSession> SignInAsync(string tenant, bool deviceCode, Func<string, Task>? showDeviceCode = null, CancellationToken cancellationToken = default)
    {
        var app = await CreateAsync(tenant).ConfigureAwait(false);
        AuthenticationResult result;
        var account = (await app.GetAccountsAsync().ConfigureAwait(false)).FirstOrDefault();
        try
        {
            if (account is null) throw new MsalUiRequiredException("no_account", "No cached account.");
            result = await app.AcquireTokenSilent(Scopes, account).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MsalUiRequiredException)
        {
            if (deviceCode)
            {
                result = await app.AcquireTokenWithDeviceCode(Scopes, async code =>
                {
                    if (showDeviceCode is not null) await showDeviceCode(code.Message).ConfigureAwait(false);
                }).ExecuteAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = await app.AcquireTokenInteractive(Scopes)
                    .WithPrompt(Prompt.SelectAccount)
                    .WithUseEmbeddedWebView(false)
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        var session = new GraphSession(app, result.Account, result.TenantId, result.Account.Username);
        await session.LoadTenantNameAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    /// <summary>Forgets the cached sign-in for a tenant.</summary>
    public async Task SignOutAsync(string tenant)
    {
        var app = await CreateAsync(tenant).ConfigureAwait(false);
        foreach (var account in await app.GetAccountsAsync().ConfigureAwait(false))
            await app.RemoveAsync(account).ConfigureAwait(false);
    }
}

/// <summary>A signed-in tenant. Requests renew the token silently.</summary>
public sealed class GraphSession
{
    private const string Root = "https://graph.microsoft.com/";
    private readonly IPublicClientApplication _app;
    private readonly IAccount _account;

    internal GraphSession(IPublicClientApplication app, IAccount account, string tenantId, string username)
    {
        _app = app;
        _account = account;
        TenantId = tenantId;
        Account = username;
        TenantName = tenantId;
    }

    public string TenantId { get; }
    public string TenantName { get; private set; }
    public string Account { get; }

    public event Action<string>? Warning;

    internal async Task LoadTenantNameAsync(CancellationToken cancellationToken)
    {
        try
        {
            var org = await SendAsync(HttpMethod.Get, "v1.0/organization?$select=displayName,verifiedDomains", cancellationToken: cancellationToken).ConfigureAwait(false);
            var first = org?["value"]?.AsArray().FirstOrDefault();
            var name = first?["displayName"]?.GetValue<string>();
            var domain = first?["verifiedDomains"]?.AsArray().FirstOrDefault(d => d?["isDefault"]?.GetValue<bool>() == true)?["name"]?.GetValue<string>();
            TenantName = name is null ? domain ?? TenantId : domain is null ? name : $"{name} ({domain})";
        }
        catch (Exception ex) when (ex is GraphException or HttpRequestException)
        {
            // The tenant name is a convenience; the ID is enough to work.
        }
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        var result = await _app.AcquireTokenSilent(GraphAuth.Scopes, _account).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return result.AccessToken;
    }

    /// <summary>
    /// One Graph request. Intune throttles (429) and has brief outages (5xx): those are retried, nothing else, so a real
    /// error surfaces at once. POST is retried only for 429, which means the request was not processed.
    /// </summary>
    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
    {
        var uri = path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? path : Root + path.TrimStart('/');
        var payload = body?.ToJsonString();
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(cancellationToken).ConfigureAwait(false));
            if (headers is not null) foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
            if (payload is not null) request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await Http.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);

            var status = (int)response.StatusCode;
            var retryable = status == 429 || ((method == HttpMethod.Get || method == HttpMethod.Delete) && status is 500 or 502 or 503 or 504);
            if (!retryable || attempt >= 5) throw GraphException.From(response.StatusCode, method, uri, text);
            var delay = Http.RetryDelay(attempt, response, capSeconds: 120);
            Warning?.Invoke($"Graph returned {status} for {method} {path}; retrying in {delay.TotalSeconds:N0} s.");
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Follows @odata.nextLink so callers see every item, not only the first page.</summary>
    public async Task<List<JsonNode?>> GetCollectionAsync(string path, IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
    {
        var items = new List<JsonNode?>();
        string? next = path;
        while (next is not null)
        {
            var page = await SendAsync(HttpMethod.Get, next, headers: headers, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (page?["value"] is JsonArray values) items.AddRange(values.Select(v => v?.DeepClone()));
            next = page?["@odata.nextLink"]?.GetValue<string>();
        }
        return items;
    }
}

/// <summary>A Graph error with the service's own code and message.</summary>
public sealed class GraphException(HttpStatusCode status, string message, string? code) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;

    internal static GraphException From(HttpStatusCode status, HttpMethod method, string uri, string body)
    {
        string? code = null, detail = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                code = error.TryGetProperty("code", out var c) ? c.GetString() : null;
                detail = error.TryGetProperty("message", out var m) ? m.GetString() : null;
            }
        }
        catch (JsonException) { detail = Http.Trim(body); }
        return new GraphException(status, $"HTTP {(int)status} {code} for {method} {new Uri(uri).AbsolutePath}: {detail}".Replace("  ", " ", StringComparison.Ordinal), code);
    }
}
