using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Views;

/// <summary>Small preview bitmaps of remote posters and cached images, decoded at display width and kept in memory.</summary>
public static class Thumbnails
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new();

    // Previews are small; dropping all of them now and then keeps memory bounded (bitmaps in use stay alive).
    private const int MaxEntries = 400;

    public static Task<Bitmap?> FromUrlAsync(string? url, int width) =>
        string.IsNullOrEmpty(url) ? Task.FromResult<Bitmap?>(null) : Get($"{width}|{url}", () => LoadUrlAsync(url, width));

    public static Task<Bitmap?> FromFileAsync(string? path, int width) =>
        string.IsNullOrEmpty(path) ? Task.FromResult<Bitmap?>(null) : Get($"{width}|file:{path}", () => Task.Run(() => LoadFile(path, width)));

    private static Task<Bitmap?> Get(string key, Func<Task<Bitmap?>> load)
    {
        if (Cache.Count > MaxEntries)
            Cache.Clear();
        return Cache.GetOrAdd(key, _ => load());
    }

    private static async Task<Bitmap?> LoadUrlAsync(string url, int width)
    {
        try
        {
            var bytes = await Http.GetByteArrayAsync(url);
            using var stream = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(stream, width);
        }
        catch (Exception e)
        {
            Log.Debug("Scrape", $"Preview of {url} failed: {e.Message}");
            Cache.TryRemove($"{width}|{url}", out _);
            return null;
        }
    }

    private static Bitmap? LoadFile(string path, int width)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, width);
        }
        catch (Exception e)
        {
            Log.Debug("Library", $"Preview of {path} failed: {e.Message}");
            return null;
        }
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DoushaMediaCenter/1.0");
        return http;
    }
}
