using DoushaMedia.Shared;

namespace DoushaMediaEditor;

/// <summary>The editor's log: Debug output plus EditorPaths.LogFile. Callable from any thread.</summary>
public static class Log
{
    private static readonly object Gate = new();

    public static void Start()
    {
        try
        {
            Directory.CreateDirectory(EditorPaths.AppData);
            var f = new FileInfo(EditorPaths.LogFile);
            if (f.Exists && f.Length > 5 * 1024 * 1024)
                File.Move(f.FullName, Path.Combine(EditorPaths.AppData, "editor.old.log"), overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        SharedLog.Sink = Write;
    }

    public static void Write(SharedLogLevel level, string source, string message)
    {
        System.Diagnostics.Debug.WriteLine($"[{level}] {source}: {message}");
        try
        {
            lock (Gate)
                File.AppendAllText(EditorPaths.LogFile,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {source}: {message}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Debug(string source, string message) => Write(SharedLogLevel.Debug, source, message);

    public static void Info(string source, string message) => Write(SharedLogLevel.Info, source, message);

    public static void Warning(string source, string message) => Write(SharedLogLevel.Warning, source, message);

    public static void Error(string source, string message) => Write(SharedLogLevel.Error, source, message);
}
