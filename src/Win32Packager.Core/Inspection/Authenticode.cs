using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;

namespace Win32Packager.Core.Inspection;

/// <summary>The Authenticode state of a file, in the same terms Get-AuthenticodeSignature uses.</summary>
public sealed class SignatureInfo
{
    public string Status { get; set; } = "UnknownError";
    public string StatusMessage { get; set; } = string.Empty;
    public string? CommonName { get; set; }
    public string? Subject { get; set; }
    public string? Thumbprint { get; set; }
    public string? Issuer { get; set; }
    public string? NotAfter { get; set; }
    public bool Timestamped { get; set; }

    [JsonIgnore]
    public bool IsValid => Status == "Valid";
}

/// <summary>Authenticode verification through WinVerifyTrust, the API Windows itself uses.</summary>
public static class Authenticode
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public static SignatureInfo Verify(string path)
    {
        var info = new SignatureInfo();
        var full = Path.GetFullPath(path);

        // Revocation is checked; when the revocation servers are unreachable (offline, proxy), the check is
        // repeated without it, as Windows does for a cached chain, and the message says so.
        var result = WinVerify(full, revocation: true);
        var revocationNote = string.Empty;
        if (result is CryptERevocationOffline or CryptENoRevocationCheck)
        {
            result = WinVerify(full, revocation: false);
            revocationNote = " Revocation could not be checked (revocation servers unreachable).";
        }

        (info.Status, info.StatusMessage) = result switch
        {
            0 => ("Valid", "Signature verified." + revocationNote),
            TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown => ("NotSigned", "The file is not digitally signed."),
            TrustEBadDigest => ("HashMismatch", "The file was changed after it was signed."),
            CertEExpired => ("Expired", "The signing certificate has expired and the signature has no valid timestamp."),
            CertERevoked => ("Revoked", "The signing certificate has been revoked."),
            TrustEExplicitDistrust => ("NotTrusted", "The signing certificate is explicitly distrusted on this machine."),
            CertEUntrustedRoot or CertEChaining or TrustESubjectNotTrusted => ("NotTrusted", "The certificate chain does not end in a trusted root."),
            _ => ("UnknownError", $"WinVerifyTrust returned 0x{result:X8}."),
        };

        try
        {
#pragma warning disable SYSLIB0057 // CreateFromSignedFile reads the Authenticode signer; there is no replacement API for that.
            using var signer = X509Certificate.CreateFromSignedFile(full);
            using var certificate = new X509Certificate2(signer);
#pragma warning restore SYSLIB0057
            info.Subject = certificate.Subject;
            info.Thumbprint = certificate.Thumbprint;
            info.Issuer = certificate.Issuer;
            info.NotAfter = certificate.NotAfter.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            info.CommonName = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            info.Timestamped = info.IsValid && certificate.NotAfter < DateTime.Now;
        }
        catch (CryptographicException)
        {
            // No signer certificate: unsigned, or a catalog-signed file.
        }
        return info;
    }

    /// <summary>Exact match on signer common name or thumbprint. A substring match would let 'Mozilla' accept 'Not Mozilla Ltd'.</summary>
    public static bool MatchesPin(SignatureInfo signature, IEnumerable<string> expected)
    {
        foreach (var raw in expected)
        {
            var value = raw.Trim();
            if (signature.CommonName is { Length: > 0 } cn && value.Equals(cn, StringComparison.OrdinalIgnoreCase)) return true;
            if (signature.Thumbprint is { Length: > 0 } tp && value.Replace(" ", string.Empty, StringComparison.Ordinal).Equals(tp, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static uint WinVerify(string path, bool revocation)
    {
        var fileInfo = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = path };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        var dataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,                              // WTD_UI_NONE
                fdwRevocationChecks = revocation ? 1u : 0u,  // WTD_REVOKE_WHOLECHAIN / NONE
                dwUnionChoice = 1,                           // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,                           // WTD_STATEACTION_VERIFY
                dwProvFlags = revocation ? 0u : 0x00000010u, // WTD_REVOCATION_CHECK_NONE when revocation is off
            };
            Marshal.StructureToPtr(data, dataPtr, false);
            var action = GenericVerifyV2;
            var result = (uint)WinVerifyTrust(IntPtr.Zero, ref action, dataPtr);

            data = Marshal.PtrToStructure<WinTrustData>(dataPtr);
            data.dwStateAction = 2;                          // WTD_STATEACTION_CLOSE
            Marshal.StructureToPtr(data, dataPtr, true);
            WinVerifyTrust(IntPtr.Zero, ref action, dataPtr);
            return result;
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(filePtr);
            Marshal.FreeHGlobal(filePtr);
            Marshal.FreeHGlobal(dataPtr);
        }
    }

    private const uint TrustENoSignature = 0x800B0100;
    private const uint TrustESubjectFormUnknown = 0x800B0003;
    private const uint TrustEProviderUnknown = 0x800B0001;
    private const uint TrustEBadDigest = 0x80096010;
    private const uint TrustESubjectNotTrusted = 0x800B0004;
    private const uint TrustEExplicitDistrust = 0x800B0111;
    private const uint CertEExpired = 0x800B0101;
    private const uint CertERevoked = 0x800B010C;
    private const uint CertEUntrustedRoot = 0x800B0109;
    private const uint CertEChaining = 0x800B010A;
    private const uint CryptERevocationOffline = 0x80092013;
    private const uint CryptENoRevocationCheck = 0x80092012;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, IntPtr pWVTData);
}
