using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using SkiaSharp;

namespace DoushaMediaCenter.MediaLibrary;

/// <summary>
/// Brings pictures for library items into resource.db: bytes go to the <see cref="ImageCache"/>, a File row
/// (Imported = 0 for downloads) and an ImageInfo row decoded with SkiaSharp. Returns the image's SHA-256.
/// </summary>
public sealed class ImageImporter(ResourceDatabase database, HttpClient http)
{
    private readonly FileStore _files = new(database);
    private readonly MediaInfoStore _media = new(database);

    internal async Task<byte[]> FetchAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"下载图片失败（HTTP {(int)response.StatusCode}）：{url}");
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>The size of the file behind an address without downloading it; null when the site does not say.</summary>
    internal async Task<long?> LengthAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
    }

    /// <summary>Records a picture file the user chose (counts as added by the user).</summary>
    public async Task<string> ImportFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        return Import(bytes, imported: true, path);
    }

    /// <summary>Stores <paramref name="bytes"/> if they decode as an image; throws <see cref="InvalidDataException"/> otherwise.</summary>
    public string Import(byte[] bytes, bool imported, string nameHint = "")
    {
        var (image, info) = Cache(bytes, nameHint);
        _files.Upsert(new FileRecord(image.Sha256, bytes.Length, DateTimeOffset.UtcNow, image.Mime), imported);
        _media.SaveImage(image.Sha256, info.Format, info.Width, info.Height, info.BitDepth, info.HasAlpha, info.FrameCount);
        return image.Sha256;
    }

    /// <summary>Puts the bytes into the <see cref="ImageCache"/> without recording a file; the address is left empty.</summary>
    internal (ScrapedImageRecord Image, ImageProbe Info) Cache(byte[] bytes, string nameHint)
    {
        var info = Probe(bytes) ?? throw new InvalidDataException("不是可识别的图片");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var mime = MimeType.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, MimeType.HeadLength)), nameHint);
        var target = ImageCache.PathFor(sha256, mime);
        if (!File.Exists(target))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temp, bytes);
            try
            {
                File.Move(temp, target, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(target))
            {
                // Stored by another download of the same picture, which is being read already.
                File.Delete(temp);
            }
        }
        return (new ScrapedImageRecord("", sha256, mime, bytes.Length, info.Width, info.Height), info);
    }

    /// <summary>Bytes of a recorded image from the cache; null if it is not there.</summary>
    public byte[]? Read(string sha256)
    {
        var path = PathOf(sha256);
        return path != null && File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public string? PathOf(string sha256) => _files.Get(sha256) is { } file ? ImageCache.PathFor(sha256, file.Mime) : null;

    public sealed record ImageProbe(string Format, int Width, int Height, int BitDepth, bool HasAlpha, int FrameCount);

    /// <summary>Decodes the header only; null if SkiaSharp cannot read the data.</summary>
    public static ImageProbe? Probe(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            return null;
        var info = codec.Info;
        var depth = info.ColorType is SKColorType.Rgba16161616 or SKColorType.RgbaF16 or SKColorType.RgbaF32 ? 16 : 8;
        return new ImageProbe(codec.EncodedFormat.ToString().ToLowerInvariant(), info.Width, info.Height, depth,
            info.AlphaType != SKAlphaType.Opaque, Math.Max(1, codec.FrameCount));
    }
}
