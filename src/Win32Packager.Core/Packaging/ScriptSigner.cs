using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Packaging;

/// <summary>Runs Windows PowerShell 5.1, the host Intune uses on devices.</summary>
public static class WindowsPowerShell
{
    public static string Path => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\WindowsPowerShell\v1.0\powershell.exe");

    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(string arguments, string? workingDirectory = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(Path, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        return await ProcessRunner.RunAsync(info, timeout ?? TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs a script block given as text. The text is passed Base64-encoded, so no quoting can break it.</summary>
    public static Task<(int ExitCode, string Output, string Error)> RunScriptAsync(string script, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding = [Text.Encoding]::UTF8\r\n" + script));
        return RunAsync($"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", timeout: timeout, cancellationToken: cancellationToken);
    }
}

public static class ProcessRunner
{
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(ProcessStartInfo info, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var process = Process.Start(info) ?? throw new PackagerException($"{info.FileName} could not be started.");
        var stdout = info.RedirectStandardOutput ? process.StandardOutput.ReadToEndAsync(cancellationToken) : Task.FromResult(string.Empty);
        var stderr = info.RedirectStandardError ? process.StandardError.ReadToEndAsync(cancellationToken) : Task.FromResult(string.Empty);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new PackagerException($"{System.IO.Path.GetFileName(info.FileName)} did not finish within {timeout.TotalMinutes:N0} minutes.");
        }
        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }
}

/// <summary>Authenticode-signs the generated scripts with a code-signing certificate from the user's or machine's store.</summary>
public static partial class ScriptSigner
{
    public static async Task SignAsync(IEnumerable<string> paths, string thumbprint, string? timestampServer, IProgressLog log, CancellationToken cancellationToken)
    {
        var clean = thumbprint.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (!Thumbprint().IsMatch(clean)) throw new PackagerException("The signing certificate thumbprint must be 40 hexadecimal characters.");
        if (!string.IsNullOrWhiteSpace(timestampServer) && !Uri.TryCreate(timestampServer, UriKind.Absolute, out _))
            throw new PackagerException($"The timestamp server is not a valid address: {timestampServer}");
        foreach (var path in paths)
        {
            var script = $$"""
                $cert = @(Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert -ErrorAction SilentlyContinue | Where-Object Thumbprint -eq '{{clean}}')[0]
                if (-not $cert) { Write-Error 'The code-signing certificate {{clean}} is not in the CurrentUser or LocalMachine personal store, or has no private key.'; exit 2 }
                $p = @{ FilePath = {{Text.ToPsLiteral(path)}}; Certificate = $cert; HashAlgorithm = 'SHA256' }
                {{(string.IsNullOrWhiteSpace(timestampServer) ? string.Empty : "$p.TimestampServer = " + Text.ToPsLiteral(timestampServer))}}
                $r = Set-AuthenticodeSignature @p
                if ($r.Status -ne 'Valid') { Write-Error ("Signing failed: {0} {1}" -f $r.Status, $r.StatusMessage); exit 3 }
                """;
            var (code, _, error) = await WindowsPowerShell.RunScriptAsync(script, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
            if (code != 0) throw new PackagerException($"Signing {System.IO.Path.GetFileName(path)} failed: {error.Trim()}");
            log.Info($"Signed {System.IO.Path.GetFileName(path)}");
        }
    }

    [GeneratedRegex("^[0-9A-F]{40}$")]
    private static partial Regex Thumbprint();
}
