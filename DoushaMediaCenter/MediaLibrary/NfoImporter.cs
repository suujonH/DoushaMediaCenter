using System.Text;
using System.Text.RegularExpressions;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.MediaLibrary;

/// <summary>Keeps the NFO files found beside a dropped file in FileNfo. They are only read.</summary>
public sealed partial class NfoImporter(ScrapeStore store)
{
    public const int MaxSize = 2 * 1024 * 1024;

    [GeneratedRegex(@"^\s*<\?xml[^>]*\bencoding\s*=\s*[""']([A-Za-z0-9._\-]+)[""']")]
    private static partial Regex Declaration();

    /// <summary>Records the NFO files of a recorded file. Never throws: a file without its NFO is still a file.</summary>
    public void Import(string sha256, string mediaPath)
    {
        try
        {
            foreach (var path in Find(mediaPath))
                ImportOne(sha256, path);
        }
        catch (Exception e)
        {
            Log.Warning("Files", $"NFO of {mediaPath} not read: {e.Message}");
        }
    }

    private void ImportOne(string sha256, string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxSize)
            {
                Log.Warning("Files", $"NFO too large, skipped: {path}");
                return;
            }
            var bytes = new byte[stream.Length];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length > 0)
                store.PutNfo(sha256, new NfoRecord(path, Decode(bytes.AsSpan(0, length)), new DateTimeOffset(File.GetLastWriteTimeUtc(path))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning("Files", $"NFO not read: {path}: {e.Message}");
        }
    }

    /// <summary>Beside the file: its own name, movie, tvshow and season; one folder up: tvshow.</summary>
    internal static IReadOnlyList<string> Find(string mediaPath)
    {
        mediaPath = Path.GetFullPath(mediaPath);
        if (Path.GetDirectoryName(mediaPath) is not { } folder)
            return [];
        var paths = new List<string>
        {
            Path.Combine(folder, Path.GetFileNameWithoutExtension(mediaPath) + ".nfo"),
            Path.Combine(folder, "movie.nfo"), Path.Combine(folder, "tvshow.nfo"), Path.Combine(folder, "season.nfo"),
        };
        if (Path.GetDirectoryName(folder) is { } parent)
            paths.Add(Path.Combine(parent, "tvshow.nfo"));
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToList();
    }

    /// <summary>By byte order mark, else UTF-8 if it is valid, else as the XML declares, else GB 18030, else Latin-1.</summary>
    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            return Encoding.UTF8.GetString(bytes[3..]);
        if (bytes.StartsWith(Encoding.Unicode.Preamble))
            return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble))
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        // UTF-16 without a mark: every other byte of markup is zero.
        if (bytes.Length >= 4 && bytes[0] != 0 && bytes[1] == 0 && bytes[3] == 0)
            return Encoding.Unicode.GetString(bytes);
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] != 0 && bytes[2] == 0)
            return Encoding.BigEndianUnicode.GetString(bytes);

        var declared = Declaration().Match(Encoding.Latin1.GetString(bytes[..Math.Min(bytes.Length, 200)])).Groups[1].Value;
        foreach (var name in new[] { "utf-8", declared, "gb18030" })
        {
            if (name.Length == 0 || name.StartsWith("utf-16", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var encoding = CodePagesEncodingProvider.Instance.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                               ?? Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                return encoding.GetString(bytes);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                // Unknown name, or not written in it (DecoderFallbackException).
            }
        }
        return Encoding.Latin1.GetString(bytes);
    }
}
