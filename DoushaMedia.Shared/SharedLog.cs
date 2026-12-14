namespace DoushaMedia.Shared;

/// <summary>Same order as DoushaMediaCenter.Logging.LogLevel.</summary>
public enum SharedLogLevel { Debug, Info, Warning, Error }

/// <summary>Log of the shared code; each app points <see cref="Sink"/> at its own log. Unset = Debug output only.</summary>
public static class SharedLog
{
    public static Action<SharedLogLevel, string, string>? Sink { get; set; }

    public static void Write(SharedLogLevel level, string source, string message)
    {
        var sink = Sink;
        if (sink != null) sink(level, source, message);
        else System.Diagnostics.Debug.WriteLine($"[{level}] {source}: {message}");
    }

    public static void Debug(string source, string message) => Write(SharedLogLevel.Debug, source, message);
    public static void Info(string source, string message) => Write(SharedLogLevel.Info, source, message);
    public static void Warning(string source, string message) => Write(SharedLogLevel.Warning, source, message);
    public static void Error(string source, string message) => Write(SharedLogLevel.Error, source, message);
}
