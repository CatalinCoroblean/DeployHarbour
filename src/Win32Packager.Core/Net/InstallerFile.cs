using System.Text;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Net;

public enum FileKind { Unknown, Msi, Exe, Zip, Html }

/// <summary>What a downloaded file really is, from its first bytes, not its name.</summary>
public static class InstallerFile
{
    public static FileKind Detect(string path)
    {
        var buffer = new byte[512];
        int read;
        using (var stream = Files.OpenReadShared(path)) read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Detect(buffer.AsSpan(0, read));
    }

    public static FileKind Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[0] == 0xD0 && head[1] == 0xCF && head[2] == 0x11 && head[3] == 0xE0) return FileKind.Msi;
        if (head.Length >= 2 && head[0] == 0x4D && head[1] == 0x5A) return FileKind.Exe;
        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04) return FileKind.Zip;
        var text = Encoding.ASCII.GetString(head).TrimStart('﻿', ' ', '\t', '\r', '\n', '\0').ToLowerInvariant();
        if (text.StartsWith("<!doctype", StringComparison.Ordinal) || text.StartsWith("<html", StringComparison.Ordinal)
            || text.StartsWith("<?xml", StringComparison.Ordinal) || text.StartsWith('{'))
            return FileKind.Html;
        return FileKind.Unknown;
    }

    /// <summary>Stops early, with a clear reason, when a download is a web page, empty, or not the expected kind.</summary>
    public static FileKind Assert(string path, string source, FileKind? expected = null)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0) throw new PackagerException($"The download from {source} is empty.");
        var kind = Detect(path);
        if (kind == FileKind.Html)
            throw new PackagerException($"The vendor returned a web page instead of the installer ({source}). The download link has moved or needs a sign-in; the package source is normally corrected upstream within days.");
        if (expected is { } want && kind != want)
            throw new PackagerException($"The download from {source} is not a valid {want.ToString().ToUpperInvariant()} file (it looks like '{kind.ToString().ToLowerInvariant()}').");
        return kind;
    }
}
