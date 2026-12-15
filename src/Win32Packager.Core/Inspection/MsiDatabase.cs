using System.Runtime.InteropServices;
using System.Text;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Inspection;

public sealed class MsiInfo
{
    public string? ProductCode { get; set; }
    public string? ProductVersion { get; set; }
    public string? ProductName { get; set; }
    public string? Manufacturer { get; set; }
    public string? UpgradeCode { get; set; }
    public string? ALLUSERS { get; set; }
    public string? Template { get; set; }
    public string? PackageCode { get; set; }
    public string Architecture { get; set; } = "x64";
}

/// <summary>
/// Read-only access to an MSI through msi.dll. Handles are closed deterministically, so the file is never
/// left locked (the COM object the PowerShell version used kept it locked until garbage collection).
/// </summary>
public sealed class MsiDatabase : IDisposable
{
    private const int ErrorSuccess = 0;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorMoreData = 234;
    private static readonly IntPtr ReadOnly = IntPtr.Zero; // MSIDBOPEN_READONLY

    private IntPtr _handle;

    public MsiDatabase(string path)
    {
        var result = MsiOpenDatabaseW(Path.GetFullPath(path), ReadOnly, out _handle);
        if (result != ErrorSuccess) throw new PackagerException($"Windows Installer could not open {Path.GetFileName(path)} (error {result}). The file is damaged or not an MSI.");
    }

    public static MsiInfo ReadInfo(string path)
    {
        using var db = new MsiDatabase(path);
        var info = new MsiInfo
        {
            ProductCode = db.Property("ProductCode"),
            ProductVersion = db.Property("ProductVersion"),
            ProductName = db.Property("ProductName"),
            Manufacturer = db.Property("Manufacturer"),
            UpgradeCode = db.Property("UpgradeCode"),
            ALLUSERS = db.Property("ALLUSERS"),
            Template = db.SummaryString(7),   // e.g. 'x64;1033' or 'Intel;1033'
            PackageCode = db.SummaryString(9),
        };
        var platform = (info.Template ?? string.Empty).Split(';')[0];
        info.Architecture = platform.ToUpperInvariant() switch
        {
            "X64" or "AMD64" => "x64",
            "INTEL" => "x86",
            "ARM64" => "arm64",
            _ => "x64",
        };
        return info;
    }

    public string? Property(string name)
    {
        if (name.Contains('\'', StringComparison.Ordinal)) throw new ArgumentException("Invalid property name.", nameof(name));
        return QuerySingle($"SELECT `Value` FROM `Property` WHERE `Property` = '{name}'");
    }

    public string? QuerySingle(string sql)
    {
        if (MsiDatabaseOpenViewW(_handle, sql, out var view) != ErrorSuccess) return null;
        try
        {
            if (MsiViewExecute(view, IntPtr.Zero) != ErrorSuccess) return null;
            var fetch = MsiViewFetch(view, out var record);
            if (fetch == ErrorNoMoreItems || fetch != ErrorSuccess) return null;
            try { return RecordString(record, 1); }
            finally { MsiCloseHandle(record); }
        }
        finally
        {
            MsiViewClose(view);
            MsiCloseHandle(view);
        }
    }

    /// <summary>Writes every row of the Icon table to <paramref name="folder"/>; returns the file names.</summary>
    public IReadOnlyList<string> ExportIcons(string folder)
    {
        var written = new List<string>();
        if (MsiDatabaseOpenViewW(_handle, "SELECT `Name`, `Data` FROM `Icon`", out var view) != ErrorSuccess) return written;
        try
        {
            if (MsiViewExecute(view, IntPtr.Zero) != ErrorSuccess) return written;
            while (MsiViewFetch(view, out var record) == ErrorSuccess)
            {
                try
                {
                    var name = Text.SafeName(RecordString(record, 1));
                    var path = Path.Combine(folder, name);
                    using var output = File.Create(path);
                    var buffer = new byte[1 << 16];
                    while (true)
                    {
                        var size = buffer.Length;
                        if (MsiRecordReadStream(record, 2, buffer, ref size) != ErrorSuccess || size == 0) break;
                        output.Write(buffer, 0, size);
                    }
                    written.Add(path);
                }
                finally
                {
                    MsiCloseHandle(record);
                }
            }
        }
        finally
        {
            MsiViewClose(view);
            MsiCloseHandle(view);
        }
        return written;
    }

    private string? SummaryString(uint propertyId)
    {
        if (MsiGetSummaryInformationW(_handle, null, 0, out var summary) != ErrorSuccess) return null;
        try
        {
            var capacity = 256u;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var buffer = new StringBuilder((int)capacity);
                var size = capacity;
                var result = MsiSummaryInfoGetPropertyW(summary, propertyId, out _, out _, IntPtr.Zero, buffer, ref size);
                if (result == ErrorSuccess) return buffer.ToString();
                if (result != ErrorMoreData) return null;
                capacity = size + 1;
            }
            return null;
        }
        finally
        {
            MsiCloseHandle(summary);
        }
    }

    private static string? RecordString(IntPtr record, uint field)
    {
        var size = 0u;
        var probe = new StringBuilder(1);
        var result = MsiRecordGetStringW(record, field, probe, ref size);
        if (result != ErrorSuccess && result != ErrorMoreData) return null;
        size++;
        var buffer = new StringBuilder((int)size);
        return MsiRecordGetStringW(record, field, buffer, ref size) == ErrorSuccess ? buffer.ToString() : null;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            MsiCloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiOpenDatabaseW(string szDatabasePath, IntPtr szPersist, out IntPtr phDatabase);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiDatabaseOpenViewW(IntPtr hDatabase, string szQuery, out IntPtr phView);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern int MsiViewExecute(IntPtr hView, IntPtr hRecord);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern int MsiViewFetch(IntPtr hView, out IntPtr phRecord);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern int MsiViewClose(IntPtr hView);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiRecordGetStringW(IntPtr hRecord, uint iField, StringBuilder szValueBuf, ref uint pcchValueBuf);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern int MsiRecordReadStream(IntPtr hRecord, uint iField, byte[] szDataBuf, ref int pcbDataBuf);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiGetSummaryInformationW(IntPtr hDatabase, string? szDatabasePath, uint uiUpdateCount, out IntPtr phSummaryInfo);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiSummaryInfoGetPropertyW(IntPtr hSummaryInfo, uint uiProperty, out uint puiDataType, out int piValue, IntPtr pftValue, StringBuilder szValueBuf, ref uint pcchValueBuf);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern int MsiCloseHandle(IntPtr hAny);
}
