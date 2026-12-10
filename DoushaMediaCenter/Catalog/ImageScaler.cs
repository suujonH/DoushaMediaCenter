using SkiaSharp;

namespace DoushaMediaCenter.Catalog;

/// <summary>A picture as stored in catalog.db.</summary>
public sealed record ScaledImage(byte[] Data, string Mime, int Width, int Height);

/// <summary>Shrinks pictures for catalog.db: longest side at most a limit, JPEG (WebP when transparent).</summary>
public static class ImageScaler
{
    /// <summary>Longest side of posters, backdrops and other item images.</summary>
    public const int ItemImageSide = 1280;

    /// <summary>Longest side of the picture of an Image item (a photo is the content itself).</summary>
    public const int PhotoSide = 2560;

    private const int Quality = 85;

    /// <summary>
    /// The original bytes if they are JPEG/PNG/WebP and already small enough, else a re-encoded smaller copy.
    /// Null if the data cannot be decoded.
    /// </summary>
    public static ScaledImage? Scale(byte[] bytes, int maxSide)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null)
            return null;
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        var keep = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Webp => "image/webp",
            _ => null,
        };
        // Rotated JPEGs are re-encoded so clients need not honour EXIF orientation.
        if (keep != null && Math.Max(width, height) <= maxSide && codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
            return new ScaledImage(bytes, keep, width, height);

        using var decoded = SKBitmap.Decode(codec);
        if (decoded == null)
            return null;
        using var oriented = Orient(decoded, codec.EncodedOrigin);
        var source = oriented ?? decoded;
        var scale = Math.Min(1.0, (double)maxSide / Math.Max(source.Width, source.Height));
        var target = new SKImageInfo(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
        using var resized = scale < 1 ? source.Resize(target, new SKSamplingOptions(SKCubicResampler.Mitchell)) : null;
        var output = resized ?? source;
        var alpha = codec.Info.AlphaType != SKAlphaType.Opaque;
        using var image = SKImage.FromBitmap(output);
        using var encoded = image.Encode(alpha ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Jpeg, Quality);
        if (encoded == null)
            return null;
        return new ScaledImage(encoded.ToArray(), alpha ? "image/webp" : "image/jpeg", output.Width, output.Height);
    }

    /// <summary>A copy turned upright per the EXIF origin; null when it is already upright.</summary>
    private static SKBitmap? Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft)
            return null;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var result = new SKBitmap(swap ? bitmap.Height : bitmap.Width, swap ? bitmap.Width : bitmap.Height);
        using var canvas = new SKCanvas(result);
        var (w, h) = (result.Width, result.Height);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: canvas.Scale(-1, 1, w / 2f, 0); break;
            case SKEncodedOrigin.BottomRight: canvas.RotateDegrees(180, w / 2f, h / 2f); break;
            case SKEncodedOrigin.BottomLeft: canvas.Scale(1, -1, 0, h / 2f); break;
            case SKEncodedOrigin.LeftTop: canvas.Scale(-1, 1, w / 2f, 0); canvas.Translate(w, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightTop: canvas.Translate(w, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.Scale(-1, 1, w / 2f, 0); canvas.Translate(0, h); canvas.RotateDegrees(-90); break;
            case SKEncodedOrigin.LeftBottom: canvas.Translate(0, h); canvas.RotateDegrees(-90); break;
        }
        canvas.DrawBitmap(bitmap, 0, 0);
        return result;
    }
}
