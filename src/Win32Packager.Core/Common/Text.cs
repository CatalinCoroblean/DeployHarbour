using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Win32Packager.Core.Common;

/// <summary>String helpers shared by the build, the generated device scripts and the UI.</summary>
public static partial class Text
{
    /// <summary>First value that is not null or white space, or null.</summary>
    public static string? FirstValue(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    /// <summary>A PowerShell single-quoted literal. Typographic quotes are doubled too, because PowerShell treats them as quotes.</summary>
    public static string ToPsLiteral(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        foreach (var c in value)
        {
            if (c < 0x20 && c != '\t' && c != '\r' && c != '\n')
                throw new ArgumentException($"Value contains control characters and cannot be written into a script: {value}", nameof(value));
        }
        var sb = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var c in value)
        {
            sb.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    /// <summary>A folder or file name part: letters, digits, dot, dash and underscore; at most 60 characters.</summary>
    public static string SafeName(string? value)
    {
        var safe = UnsafeChars().Replace(value ?? string.Empty, "_").Trim('_', '.');
        if (safe.Length == 0) safe = "App";
        if (safe.Length > 60) safe = safe[..60].TrimEnd('_', '.');
        return safe;
    }

    /// <summary>Escapes a value for a PowerShell -like pattern (same as WildcardPattern.Escape).</summary>
    public static string EscapeWildcard(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '*' or '?' or '[' or ']' or '`') sb.Append('`');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Turns an observed DisplayName into a -like pattern that survives version bumps,
    /// for example '7-Zip 23.01 (x64)' with version '23.01' becomes '7-Zip * (x64)'.
    /// </summary>
    public static string DisplayNamePattern(string displayName, string? version)
    {
        var pattern = EscapeWildcard(displayName.Trim());
        if (!string.IsNullOrEmpty(version) && version.Length >= 3 && pattern.Contains(version, StringComparison.Ordinal))
            pattern = pattern.Replace(version, "*", StringComparison.Ordinal);
        return pattern;
    }

    /// <summary>PowerShell -like semantics: case-insensitive, * ? [set], backtick escapes.</summary>
    public static bool WildcardMatch(string pattern, string? text)
    {
        if (text is null) return false;
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '`' && i + 1 < pattern.Length) { regex.Append(Regex.Escape(pattern[++i].ToString())); continue; }
            switch (c)
            {
                case '*': regex.Append(".*"); break;
                case '?': regex.Append('.'); break;
                case '[':
                    var end = pattern.IndexOf(']', i + 1);
                    if (end < 0) { regex.Append(@"\["); break; }
                    var set = pattern.Substring(i + 1, end - i - 1);
                    regex.Append('[').Append(set.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("^", @"\^", StringComparison.Ordinal)).Append(']');
                    i = end;
                    break;
                default: regex.Append(Regex.Escape(c.ToString())); break;
            }
        }
        regex.Append('$');
        return Regex.IsMatch(text, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>Same rule as the device-side ConvertTo-NormalizedVersion: leading digits, up to 4 parts, single part gets '.0'.</summary>
    public static Version? NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var match = VersionDigits().Match(version.Trim());
        if (!match.Success) return null;
        var parts = match.Groups[1].Value.Split('.');
        var joined = parts.Length == 1 ? parts[0] + ".0" : string.Join('.', parts);
        return Version.TryParse(joined, out var parsed) ? parsed : null;
    }

    /// <summary>Compares two version strings; numeric when both parse, ordinal otherwise.</summary>
    public static int CompareVersions(string? left, string? right)
    {
        var l = NormalizeVersion(left);
        var r = NormalizeVersion(right);
        if (l is not null && r is not null) return l.CompareTo(r);
        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"1 app", "3 apps": no "(s)".</summary>
    public static string Count(int count, string singular, string? plural = null)
        => string.Create(CultureInfo.InvariantCulture, $"{count:N0} {(count == 1 ? singular : plural ?? singular + "s")}");

    /// <summary>"just now", "5 minutes ago", "yesterday", "3 days ago", or a date.</summary>
    public static string RelativeTime(DateTimeOffset when, DateTimeOffset? now = null)
    {
        var span = (now ?? DateTimeOffset.UtcNow) - when;
        if (span.TotalSeconds < 0) return "just now";
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalHours < 1) return Count((int)span.TotalMinutes, "minute") + " ago";
        if (span.TotalDays < 1) return Count((int)span.TotalHours, "hour") + " ago";
        if (span.TotalDays < 2) return "yesterday";
        if (span.TotalDays < 30) return Count((int)span.TotalDays, "day") + " ago";
        return when.ToLocalTime().ToString("d MMM yyyy", CultureInfo.GetCultureInfo("en-GB"));
    }

    /// <summary>Greeting by time of day only; the app never guesses a first name.</summary>
    public static string Greeting(DateTime local) => local.Hour switch
    {
        < 12 => "Good morning",
        < 18 => "Good afternoon",
        _ => "Good evening",
    };

    public static string Bytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? string.Create(CultureInfo.InvariantCulture, $"{bytes:N0} bytes") : string.Create(CultureInfo.InvariantCulture, $"{value:N1} {units[unit]}");
    }

    [GeneratedRegex(@"[^A-Za-z0-9._-]+")]
    private static partial Regex UnsafeChars();

    [GeneratedRegex(@"^\D*?(\d+(?:\.\d+){0,3})")]
    private static partial Regex VersionDigits();
}
