using System.Globalization;

namespace Win32Packager.Core.Common;

public enum LogLevel { Info, Warn, Error }

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Message)
{
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Time.LocalDateTime:yyyy-MM-dd HH:mm:ss} {Level.ToString().ToUpperInvariant(),-5} {Message}");
}

/// <summary>Progress reporting for long operations. Implementations must be thread-safe.</summary>
public interface IProgressLog
{
    void Write(LogLevel level, string message);
    void Progress(string status, double? fraction = null) { }
}

public static class ProgressLogExtensions
{
    public static void Info(this IProgressLog log, string message) => log.Write(LogLevel.Info, message);
    public static void Warn(this IProgressLog log, string message) => log.Write(LogLevel.Warn, message);
    public static void Error(this IProgressLog log, string message) => log.Write(LogLevel.Error, message);
}

public sealed class NullLog : IProgressLog
{
    public static readonly NullLog Instance = new();
    public void Write(LogLevel level, string message) { }
}

/// <summary>Writes every entry to a file and forwards it to another log (usually the UI).</summary>
public sealed class FileLog : IProgressLog
{
    private readonly object _gate = new();
    private readonly IProgressLog _forward;

    public FileLog(string path, IProgressLog? forward = null)
    {
        Path = path;
        _forward = forward ?? NullLog.Instance;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
    }

    public string Path { get; }

    public List<LogEntry> Entries { get; } = [];

    public void Write(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, message);
        lock (_gate)
        {
            Entries.Add(entry);
            try { File.AppendAllText(Path, entry + Environment.NewLine, Files.Utf8NoBom); }
            catch (IOException) { /* a locked log must not fail the build */ }
        }
        _forward.Write(level, message);
    }

    public void Progress(string status, double? fraction = null) => _forward.Progress(status, fraction);
}
