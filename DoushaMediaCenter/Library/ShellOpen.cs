using System.ComponentModel;
using System.Diagnostics;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Library;

/// <summary>Hands a file to Windows: shown in Explorer, or opened with its default program.</summary>
public static class ShellOpen
{
    /// <summary>Explorer with the file selected; the nearest folder that exists when the file is gone.</summary>
    public static Task RevealAsync(string path) => StartAsync(path, () => new ProcessStartInfo("explorer.exe", RevealArguments(path)));

    public static Task OpenAsync(string path) => StartAsync(path, () => new ProcessStartInfo(path) { UseShellExecute = true });

    public static string RevealArguments(string path)
    {
        path = Path.GetFullPath(path);
        if (File.Exists(path))
            return $"/select,\"{path}\"";
        var folder = Path.GetDirectoryName(path);
        while (folder != null && !Directory.Exists(folder))
            folder = Path.GetDirectoryName(folder);
        return folder == null ? "" : $"\"{folder}\"";
    }

    // Off the UI thread: the path may be on a NAS that does not answer.
    private static Task StartAsync(string path, Func<ProcessStartInfo> start) => Task.Run(() =>
    {
        try
        {
            Process.Start(start())?.Dispose();
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            Log.Warning("Files", $"Could not open {path}: {e.Message}");
        }
    });
}
