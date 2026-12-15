using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Inspection;

public sealed record ExeVersionInfo(string? ProductName, string? CompanyName, string? ProductVersion, string? FileVersion)
{
    public static ExeVersionInfo Read(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return new ExeVersionInfo(Clean(info.ProductName), Clean(info.CompanyName), Clean(info.ProductVersion), Clean(info.FileVersion));
    }
}

/// <summary>
/// App icon extraction. EXE: the icon embedded in the file. MSI: the ARPPRODUCTICON entry of the Icon table
/// (what Apps and Features shows). SHDefExtractIcon returns S_FALSE for files without an icon, so a generic
/// placeholder is never used by mistake. Never throws: an icon is a nice-to-have, not a reason to fail a build.
/// </summary>
public static class InstallerIcon
{
    public static bool TrySavePng(string installerPath, string destination, IProgressLog? log = null, int size = 256)
    {
        TempDirectory? work = null;
        try
        {
            var source = installerPath;
            if (Path.GetExtension(installerPath).Equals(".msi", StringComparison.OrdinalIgnoreCase))
            {
                work = new TempDirectory();
                using var db = new MsiDatabase(installerPath);
                var preferred = db.Property("ARPPRODUCTICON");
                var icons = db.ExportIcons(work.Path);
                if (icons.Count == 0) return false;
                source = icons.FirstOrDefault(i => preferred is not null && Path.GetFileName(i).Equals(Text.SafeName(preferred), StringComparison.OrdinalIgnoreCase))
                    ?? icons.OrderByDescending(i => new FileInfo(i).Length).First();
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
            return SaveIconAsPng(source, destination, size);
        }
        catch (Exception ex)
        {
            log?.Info($"No icon taken from the installer: {ex.Message}");
            return false;
        }
        finally
        {
            work?.Dispose();
        }
    }

    private static bool SaveIconAsPng(string file, string output, int size)
    {
        var hr = SHDefExtractIcon(file, 0, 0, out var large, out var small, (uint)((16 << 16) | size));
        try
        {
            if (hr != 0 || large == IntPtr.Zero) return false;
            var source = Imaging.CreateBitmapSourceFromHIcon(large, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = File.Create(output);
            encoder.Save(stream);
            return true;
        }
        finally
        {
            if (large != IntPtr.Zero) DestroyIcon(large);
            if (small != IntPtr.Zero) DestroyIcon(small);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIcon(string pszIconFile, int iIndex, uint uFlags, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIconSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
