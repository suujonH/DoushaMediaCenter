using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;

namespace DoushaMediaCenter.Logging;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Source, string Message);

/// <summary>
/// Application log kept in memory for the Log panel. Callable from any thread. Entries below
/// <see cref="MinimumLevel"/> are dropped; the oldest entries go once <see cref="MaxEntries"/> is exceeded.
/// </summary>
public static class Log
{
    private static int _maxEntries = 1000;

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    public static int MaxEntries
    {
        get => _maxEntries;
        set
        {
            _maxEntries = Math.Max(1, value);
            Dispatcher.UIThread.Post(Trim);
        }
    }

    /// <summary>Oldest first. UI thread only.</summary>
    public static ObservableCollection<LogEntry> Entries { get; } = [];

    public static void Debug(string source, string message) => Write(LogLevel.Debug, source, message);
    public static void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public static void Warning(string source, string message) => Write(LogLevel.Warning, source, message);
    public static void Error(string source, string message) => Write(LogLevel.Error, source, message);

    public static void Write(LogLevel level, string source, string message)
    {
        if (level < MinimumLevel)
            return;
        var entry = new LogEntry(DateTimeOffset.Now, level, source, message);
        System.Diagnostics.Debug.WriteLine($"[{level}] {source}: {message}");
        Dispatcher.UIThread.Post(() =>
        {
            Entries.Add(entry);
            Trim();
        });
    }

    public static void Clear() => Dispatcher.UIThread.Post(Entries.Clear);

    /// <summary>Forwards Trace.TraceWarning/TraceError/... from libraries into this log.</summary>
    public static void CaptureTrace() => Trace.Listeners.Add(new Listener());

    private static void Trim()
    {
        while (Entries.Count > _maxEntries)
            Entries.RemoveAt(0);
    }

    private sealed class Listener : TraceListener
    {
        public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? message) =>
            Log.Write(type switch
            {
                TraceEventType.Critical or TraceEventType.Error => LogLevel.Error,
                TraceEventType.Warning => LogLevel.Warning,
                TraceEventType.Information => LogLevel.Info,
                _ => LogLevel.Debug,
            }, "Trace", message ?? "");

        public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? format, params object?[]? args) =>
            TraceEvent(cache, source, type, id, args is { Length: > 0 } ? string.Format(format ?? "", args) : format);

        // Plain Trace.Write/WriteLine; Debug.WriteLine above is not routed here (it only reaches Trace listeners in Debug builds).
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { }
    }
}
