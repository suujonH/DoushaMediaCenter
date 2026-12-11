using System.Collections.Concurrent;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Library;

/// <summary>
/// The first frame of each video (cache/frames/&lt;sha256&gt;.0.jpg), grabbed once so selecting a video shows a
/// picture without opening the file again. Used when the video has no cover of its own.
/// </summary>
public sealed class FrameCache
{
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "cache", "frames");
    private readonly ConcurrentDictionary<string, Task<string?>> _running = new();

    public string PathFor(string sha256) => Path.Combine(_directory, sha256 + ".0.jpg");

    /// <summary>The cached frame, grabbing it from <paramref name="locate"/>'s file first if needed; null if that fails.</summary>
    public Task<string?> GetAsync(string sha256, Func<string?> locate)
    {
        var path = PathFor(sha256);
        if (File.Exists(path))
            return Task.FromResult<string?>(path);
        return _running.GetOrAdd(sha256, _ => Task.Run(async () =>
        {
            try
            {
                if (locate() is not { } source)
                    return null;
                Directory.CreateDirectory(_directory);
                var temp = path + ".tmp.jpg";
                await Ffmpeg.GrabFrameAsync(source, 0, temp, CancellationToken.None);
                File.Move(temp, path, overwrite: true);
                return path;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                Log.Warning("Frames", $"No preview frame for {sha256[..12]}…: {e.Message}");
                return null;
            }
            finally
            {
                _running.TryRemove(sha256, out Task<string?>? _);
            }
        }));
    }
}
