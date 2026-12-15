using System.Text.RegularExpressions;

namespace Win32Packager.Core.Common;

/// <summary>
/// Turns raw errors from Entra ID, Graph, GitHub, the network and the file system into what to do next.
/// The original text is kept after the explanation, so nothing is lost for a support ticket.
/// </summary>
public static class FriendlyError
{
    private static readonly (Regex Pattern, string Text)[] Rules =
    [
        (R("AADSTS65001|consent_required|has not consented"), "The tenant has not consented to the app registration Win32Packager signs in with. A Global Administrator signs in once and grants consent for the organisation."),
        (R("AADSTS50020|AADSTS50034|does not exist in tenant|is not present in the tenant"), "This account is not in that tenant. Sign in with an account from the tenant, or a partner (GDAP) account with an Intune role there."),
        (R("AADSTS90002|AADSTS900023|Tenant .* not found|tenant identifier"), "The tenant was not found. Check the domain or tenant ID, for example contoso.onmicrosoft.com."),
        (R("AADSTS53003|AADSTS530033|AADSTS53000|Conditional Access|blocked by"), "Conditional Access blocked the sign-in. Use browser sign-in rather than device code (device code flow is often blocked), sign in from a compliant device, or ask the tenant administrator for an exclusion."),
        (R("AADSTS50076|AADSTS50079|AADSTS50074|multi-factor"), "The tenant requires multi-factor authentication. Use browser sign-in and complete MFA."),
        (R("AADSTS50126|invalid username or password"), "The user name or password is wrong."),
        (R("AADSTS50053|AADSTS50057"), "The account is locked or disabled."),
        (R("AADSTS70043|AADSTS700082|token .*expired"), "The sign-in has expired. Connect again."),
        (R("AADSTS50011|redirect URI"), "The app registration does not allow this sign-in. Add http://localhost as a mobile and desktop redirect URI, or use the default client ID in Settings."),
        (R("rate limit"), "GitHub rate-limited the look-up. Wait an hour or add a GitHub token in Settings (a fine-grained token with no permissions is enough)."),
        (R("not licensed for Intune|tenant is not licensed|IntuneLicense|NoIntuneLicense"), "The tenant has no active Intune licence, so apps cannot be created there."),
        (R(@"\b403\b|Forbidden|Authorization_RequestDenied|insufficient privileges"), "Access denied. The account needs the Intune Administrator role (or an Intune role with app permissions) in this tenant, and the sign-in needs DeviceManagementApps.ReadWrite.All."),
        (R(@"\b401\b|Unauthorized|InvalidAuthenticationToken"), "The sign-in is no longer valid. Disconnect and connect again."),
        (R(@"\b429\b|TooManyRequests|throttl"), "The service is throttling requests. Wait a few minutes, then try again."),
        (R("remote name could not be resolved|no such host|name or service not known|No such host is known"), "DNS could not resolve the address. Check the network connection and DNS."),
        (R(@"\b407\b|proxy authentication"), "The proxy requires authentication. Run Win32Packager as a user the proxy accepts, or ask for an exception for github.com, githubusercontent.com, community.chocolatey.org, login.microsoftonline.com and graph.microsoft.com."),
        (R("could not establish trust relationship|SSL/TLS|The SSL connection could not be established|certificate.*(invalid|untrusted|revocation)|RemoteCertificate"), "The secure connection failed. A proxy that inspects HTTPS may be replacing certificates; its root certificate must be trusted on this machine, or the sites excluded from inspection."),
        (R("unable to connect|timed? ?out|connection (was )?(closed|reset)|actively refused|HttpRequestException"), "The connection failed after several attempts. Check the network, VPN and proxy."),
        (R("not enough space|disk is full|0x80070070"), "The disk is full. Free up space or choose another output folder."),
        (R("being used by another process|is locked"), "A file is in use, usually by antivirus scanning, OneDrive syncing or Explorer preview. Close what holds it and try again; avoid OneDrive-synced output folders."),
        (R("access to the path .* is denied|UnauthorizedAccess"), "Windows denied access to a file or folder. Choose an output folder you can write to, or run as administrator."),
        (R("path .* too long|PathTooLong"), "A path is too long for Windows. Choose a shorter output folder, for example C:\\Packages."),
    ];

    public static string Explain(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return message ?? string.Empty;
        foreach (var (pattern, text) in Rules)
        {
            if (pattern.IsMatch(message)) return $"{text} ({message.Trim()})";
        }
        return message;
    }

    /// <summary>The message chain of an exception, then explained. PackagerException messages are already written for people.</summary>
    public static string Explain(Exception exception)
    {
        if (exception is AggregateException { InnerExceptions.Count: 1 } aggregate) exception = aggregate.InnerExceptions[0];
        if (exception is PackagerException) return exception.Message;
        var message = exception.Message;
        if (exception.InnerException is { } inner && !message.Contains(inner.Message, StringComparison.Ordinal))
            message = $"{message} {inner.Message}";
        return Explain(message);
    }

    private static Regex R(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
}
