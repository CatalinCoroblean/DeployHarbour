using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Win32Packager.Core.Common;
using Win32Packager.Core.Inspection;

namespace Win32Packager.Core.Packaging;

/// <summary>The encryption values Graph's fileEncryptionInfo expects when committing Win32 app content.</summary>
public sealed record EncryptionInfo(string EncryptionKey, string MacKey, string InitializationVector, string Mac, string ProfileIdentifier, string FileDigest, string FileDigestAlgorithm);

public sealed record IntuneWinResult(string OutputFile, string SetupFile, long UnencryptedContentSize, long EncryptedSize, string Sha256);

public sealed record IntuneWinCheck(string Path, bool Passed, IReadOnlyList<string> Failures, IReadOnlyList<string> Entries);

/// <summary>The parts of a package needed to upload it: the encrypted file on disk and Detection.xml values.</summary>
public sealed class IntuneWinContent : IDisposable
{
    private readonly TempDirectory _temp;

    internal IntuneWinContent(TempDirectory temp, string encryptedFile, string fileName, string setupFile, long unencryptedSize, EncryptionInfo encryption)
    {
        _temp = temp;
        EncryptedFile = encryptedFile;
        FileName = fileName;
        SetupFile = setupFile;
        UnencryptedContentSize = unencryptedSize;
        Encryption = encryption;
    }

    public string EncryptedFile { get; }
    public string FileName { get; }
    public string SetupFile { get; }
    public long UnencryptedContentSize { get; }
    public EncryptionInfo Encryption { get; }
    public long EncryptedSize => new FileInfo(EncryptedFile).Length;

    public void Dispose() => _temp.Dispose();
}

/// <summary>
/// Native .intunewin (Intune Win32 content, encryption profile "ProfileVersion1"), no IntuneWinAppUtil.exe:
/// <code>
///   &lt;name&gt;.intunewin (zip)
///     IntuneWinPackage/Metadata/Detection.xml           app info + base64 key material and digests
///     IntuneWinPackage/Contents/IntunePackage.intunewin  HMAC-SHA256 (32) | IV (16) | AES-256-CBC/PKCS7(zip of source folder)
///   Mac        = HMAC-SHA256(MacKey, IV | ciphertext)
///   FileDigest = SHA-256 of the unencrypted inner zip
/// </code>
/// </summary>
public static class IntuneWin
{
    private const string ContentEntry = "IntuneWinPackage/Contents/IntunePackage.intunewin";
    private const string MetadataEntry = "IntuneWinPackage/Metadata/Detection.xml";

    public static IntuneWinResult Create(string sourceFolder, string setupFile, string outputFile, string? applicationName = null, MsiInfo? msi = null, bool force = false, CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(sourceFolder).TrimEnd('\\', '/');
        if (!Directory.Exists(source)) throw new PackagerException($"Source folder not found: {source}");
        if (Path.IsPathRooted(setupFile) || setupFile.Split('\\', '/').Contains(".."))
            throw new PackagerException($"The setup file must be a relative path inside the source folder: {setupFile}");
        if (!File.Exists(Path.Combine(source, setupFile))) throw new PackagerException($"Setup file '{setupFile}' was not found in {source}");
        applicationName ??= Path.GetFileName(setupFile);
        var output = Path.GetFullPath(outputFile);
        if (output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new PackagerException("The output file must not be inside the source folder.");
        if (File.Exists(output))
        {
            if (!force) throw new PackagerException($"Output file already exists: {output}");
            Files.WithRetry(() => File.Delete(output));
        }

        using var work = new TempDirectory();
        try
        {
            var contentZip = work.Combine("content.zip");
            ZipFolder(source, contentZip, cancellationToken);
            var unencryptedSize = new FileInfo(contentZip).Length;
            byte[] digest;
            using (var zipRead = File.OpenRead(contentZip)) digest = SHA256.HashData(zipRead);

            var key = RandomNumberGenerator.GetBytes(32);
            var macKey = RandomNumberGenerator.GetBytes(32);
            var iv = RandomNumberGenerator.GetBytes(16);
            var encrypted = work.Combine("IntunePackage.intunewin");
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = key;
                aes.IV = iv;
                using var outStream = new FileStream(encrypted, FileMode.CreateNew, FileAccess.ReadWrite);
                outStream.Write(new byte[32]);   // HMAC placeholder, filled in below
                outStream.Write(iv);
                using (var crypto = new CryptoStream(outStream, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true))
                using (var plain = File.OpenRead(contentZip))
                {
                    plain.CopyTo(crypto);
                    crypto.FlushFinalBlock();
                }
                outStream.Position = 32;
                using var hmac = new HMACSHA256(macKey);
                var mac = hmac.ComputeHash(outStream);
                outStream.Position = 0;
                outStream.Write(mac);

                var info = new EncryptionInfo(
                    Convert.ToBase64String(key), Convert.ToBase64String(macKey), Convert.ToBase64String(iv),
                    Convert.ToBase64String(mac), "ProfileVersion1", Convert.ToBase64String(digest), "SHA256");
                var xml = DetectionXml(applicationName, setupFile.Replace('/', '\\'), unencryptedSize, info, msi);
                outStream.Flush();
                outStream.Close();

                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                using var outer = new FileStream(output, FileMode.CreateNew, FileAccess.ReadWrite);
                using var archive = new ZipArchive(outer, ZipArchiveMode.Create);
                var contentEntry = archive.CreateEntry(ContentEntry, CompressionLevel.NoCompression);
                using (var entryStream = contentEntry.Open())
                using (var encryptedRead = File.OpenRead(encrypted))
                    encryptedRead.CopyTo(entryStream);
                var xmlEntry = archive.CreateEntry(MetadataEntry, CompressionLevel.Optimal);
                using (var xmlStream = xmlEntry.Open())
                    xmlStream.Write(Files.Utf8NoBom.GetBytes(xml));
            }

            var check = Verify(output);
            if (!check.Passed) throw new PackagerException("The new .intunewin failed its self-check: " + string.Join("; ", check.Failures));
            return new IntuneWinResult(output, setupFile, unencryptedSize, new FileInfo(encrypted).Length, Files.Sha256(output));
        }
        catch
        {
            try { if (File.Exists(output)) File.Delete(output); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Entry names are built by hand with forward slashes; some zip writers use backslashes, which other readers reject.</summary>
    private static void ZipFolder(string source, string zipPath, CancellationToken cancellationToken)
    {
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList();
        if (files.Count == 0) throw new PackagerException($"Source folder is empty: {source}");
        using var stream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            var entry = zip.CreateEntry(relative, CompressionLevel.Optimal);
            entry.LastWriteTime = File.GetLastWriteTime(file);
            using var entryStream = entry.Open();
            using var read = Files.OpenReadShared(file);
            read.CopyTo(entryStream);
        }
    }

    internal static string DetectionXml(string applicationName, string setupFile, long unencryptedSize, EncryptionInfo encryption, MsiInfo? msi)
    {
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var root = new XElement("ApplicationInfo",
            new XAttribute(XNamespace.Xmlns + "xsd", xsd),
            new XAttribute(XNamespace.Xmlns + "xsi", xsi),
            new XAttribute("ToolVersion", "1.8.6.0"), // the version the current Microsoft Content Prep Tool writes
            new XElement("Name", applicationName),
            new XElement("UnencryptedContentSize", unencryptedSize),
            new XElement("FileName", "IntunePackage.intunewin"),
            new XElement("SetupFile", setupFile),
            new XElement("EncryptionInfo",
                new XElement("EncryptionKey", encryption.EncryptionKey),
                new XElement("MacKey", encryption.MacKey),
                new XElement("InitializationVector", encryption.InitializationVector),
                new XElement("Mac", encryption.Mac),
                new XElement("ProfileIdentifier", encryption.ProfileIdentifier),
                new XElement("FileDigest", encryption.FileDigest),
                new XElement("FileDigestAlgorithm", encryption.FileDigestAlgorithm)));
        if (msi is not null)
        {
            var msiInfo = new XElement("MsiInfo");
            if (!string.IsNullOrEmpty(msi.ProductCode)) msiInfo.Add(new XElement("MsiProductCode", msi.ProductCode));
            if (!string.IsNullOrEmpty(msi.ProductVersion)) msiInfo.Add(new XElement("MsiProductVersion", msi.ProductVersion));
            if (!string.IsNullOrEmpty(msi.PackageCode)) msiInfo.Add(new XElement("MsiPackageCode", msi.PackageCode));
            if (!string.IsNullOrEmpty(msi.UpgradeCode)) msiInfo.Add(new XElement("MsiUpgradeCode", msi.UpgradeCode));
            root.Add(msiInfo);
        }
        var settings = new XmlWriterSettings { Indent = true, Encoding = Files.Utf8NoBom };
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, settings)) new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(writer);
        return Files.Utf8NoBom.GetString(buffer.ToArray());
    }

    /// <summary>Extracts the encrypted content and reads Detection.xml. Dispose the result to remove the temporary copy.</summary>
    public static IntuneWinContent Open(string path)
    {
        var temp = new TempDirectory();
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var xmlEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(MetadataEntry, StringComparison.OrdinalIgnoreCase))
                ?? throw new PackagerException("Detection.xml was not found in the package.");
            XDocument detection;
            using (var reader = xmlEntry.Open()) detection = XDocument.Load(reader);
            var info = detection.Root ?? throw new PackagerException("Detection.xml is empty.");
            string Value(XElement parent, string name) => parent.Element(name)?.Value ?? string.Empty;
            var fileName = Value(info, "FileName");
            if (fileName.Length == 0) fileName = "IntunePackage.intunewin";
            var contentEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("IntuneWinPackage/Contents/" + fileName, StringComparison.OrdinalIgnoreCase))
                ?? throw new PackagerException($"Encrypted content '{fileName}' was not found in the package.");
            var encryptedPath = temp.Combine(fileName);
            contentEntry.ExtractToFile(encryptedPath);
            var enc = info.Element("EncryptionInfo") ?? throw new PackagerException("Detection.xml has no EncryptionInfo.");
            _ = long.TryParse(Value(info, "UnencryptedContentSize"), out var size);
            return new IntuneWinContent(temp, encryptedPath, fileName, Value(info, "SetupFile"), size, new EncryptionInfo(
                Value(enc, "EncryptionKey"), Value(enc, "MacKey"), Value(enc, "InitializationVector"), Value(enc, "Mac"),
                Value(enc, "ProfileIdentifier"), Value(enc, "FileDigest"), Value(enc, "FileDigestAlgorithm")));
        }
        catch
        {
            temp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// End-to-end check: HMAC, IV, decryption, SHA-256 digest, size, and that the setup file is inside. Works on packages
    /// from Microsoft's IntuneWinAppUtil.exe too, which makes it an acceptance test for the format handling.
    /// </summary>
    public static IntuneWinCheck Verify(string path)
    {
        var failures = new List<string>();
        var entries = new List<string>();
        try
        {
            using var content = Open(path);
            var enc = content.Encryption;
            if (enc.ProfileIdentifier != "ProfileVersion1") failures.Add($"Unsupported ProfileIdentifier '{enc.ProfileIdentifier}'.");
            if (enc.FileDigestAlgorithm != "SHA256") failures.Add($"Unsupported FileDigestAlgorithm '{enc.FileDigestAlgorithm}'.");
            var key = Convert.FromBase64String(enc.EncryptionKey);
            var macKey = Convert.FromBase64String(enc.MacKey);
            var iv = Convert.FromBase64String(enc.InitializationVector);
            var expectedMac = Convert.FromBase64String(enc.Mac);
            var expectedDigest = Convert.FromBase64String(enc.FileDigest);

            byte[] storedMac = new byte[32], storedIv = new byte[16], computedMac;
            using (var fs = File.OpenRead(content.EncryptedFile))
            {
                if (fs.Length < 64) throw new PackagerException("The encrypted content is too small to be valid.");
                fs.ReadExactly(storedMac);
                fs.ReadExactly(storedIv);
                fs.Position = 32;
                using var hmac = new HMACSHA256(macKey);
                computedMac = hmac.ComputeHash(fs);
            }
            if (!CryptographicOperations.FixedTimeEquals(storedMac, computedMac)) failures.Add("The stored HMAC does not match the content.");
            if (!CryptographicOperations.FixedTimeEquals(expectedMac, computedMac)) failures.Add("The Detection.xml Mac does not match the content.");
            if (!storedIv.AsSpan().SequenceEqual(iv)) failures.Add("The IV in the content does not match Detection.xml.");

            if (failures.Count == 0)
            {
                var plainPath = content.EncryptedFile + ".zip";
                using (var aes = Aes.Create())
                {
                    aes.KeySize = 256;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = key;
                    aes.IV = iv;
                    using var input = File.OpenRead(content.EncryptedFile);
                    input.Position = 48;
                    using var crypto = new CryptoStream(input, aes.CreateDecryptor(), CryptoStreamMode.Read);
                    using var plain = File.Create(plainPath);
                    crypto.CopyTo(plain);
                }
                var plainSize = new FileInfo(plainPath).Length;
                if (plainSize != content.UnencryptedContentSize)
                    failures.Add($"UnencryptedContentSize is {content.UnencryptedContentSize} but the decrypted content is {plainSize} bytes.");
                byte[] digest;
                using (var read = File.OpenRead(plainPath)) digest = SHA256.HashData(read);
                if (!digest.AsSpan().SequenceEqual(expectedDigest)) failures.Add("FileDigest does not match the decrypted content.");
                using (var inner = ZipFile.OpenRead(plainPath)) entries.AddRange(inner.Entries.Select(e => e.FullName));
                var setup = content.SetupFile.Replace('\\', '/');
                if (!entries.Any(e => e.Equals(setup, StringComparison.OrdinalIgnoreCase))) failures.Add($"SetupFile '{content.SetupFile}' is not in the package content.");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or FormatException or XmlException or PackagerException or UnauthorizedAccessException)
        {
            failures.Add(ex.Message);
        }
        return new IntuneWinCheck(path, failures.Count == 0, failures, entries);
    }
}
