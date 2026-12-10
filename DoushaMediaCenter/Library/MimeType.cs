using System.Text;

namespace DoushaMediaCenter.Library;

/// <summary>Detects a file's MIME type from its leading bytes, falling back to the extension.</summary>
public static class MimeType
{
    public const string Unknown = "application/octet-stream";

    /// <summary>How many leading bytes <see cref="Detect"/> looks at.</summary>
    public const int HeadLength = 64;

    public static string Detect(ReadOnlySpan<byte> head, string path) => Sniff(head) ?? FromExtension(path) ?? Unknown;

    private static string? Sniff(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (At(b, 0, "GIF8")) return "image/gif";
        if (At(b, 0, "BM")) return "image/bmp";
        if (At(b, 0, "II*\0") || At(b, 0, "MM\0*")) return "image/tiff";
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0x0A || At(b, 4, "JXL ")) return "image/jxl";
        if (At(b, 0, "RIFF"))
        {
            if (At(b, 8, "WEBP")) return "image/webp";
            if (At(b, 8, "WAVE")) return "audio/wav";
            if (At(b, 8, "AVI ")) return "video/x-msvideo";
        }
        if (At(b, 4, "ftyp"))
        {
            // ISO base media: the major brand tells the family apart.
            var brand = b.Length >= 12 ? Encoding.ASCII.GetString(b.Slice(8, 4)) : "";
            return brand switch
            {
                "avif" or "avis" => "image/avif",
                "heic" or "heix" or "mif1" or "msf1" => "image/heic",
                "M4A " or "M4B " => "audio/mp4",
                "qt  " => "video/quicktime",
                _ when brand.StartsWith("3g", StringComparison.Ordinal) => "video/3gpp",
                _ => "video/mp4",
            };
        }
        if (b.Length >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3)
            return b.IndexOf("webm"u8) >= 0 ? "video/webm" : "video/x-matroska";
        if (At(b, 0, "fLaC")) return "audio/flac";
        if (At(b, 0, "OggS")) return "audio/ogg";
        if (At(b, 0, "ID3") || b.Length >= 2 && b[0] == 0xFF && (b[1] & 0xE6) == 0xE2) return "audio/mpeg";
        if (b.Length >= 2 && b[0] == 0xFF && (b[1] & 0xF6) == 0xF0) return "audio/aac";
        if (At(b, 0, "%PDF")) return "application/pdf";
        if (At(b, 0, "PK\x03\x04")) return "application/zip";
        return null;
    }

    private static bool At(ReadOnlySpan<byte> b, int offset, string ascii) =>
        b.Length >= offset + ascii.Length && b.Slice(offset, ascii.Length).SequenceEqual(Encoding.ASCII.GetBytes(ascii));

    private static string? FromExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".ts" or ".m2ts" or ".mts" => "video/mp2t",
        ".mpg" or ".mpeg" => "video/mpeg",
        ".flv" => "video/x-flv",
        ".wmv" => "video/x-ms-wmv",
        ".wma" => "audio/x-ms-wma",
        ".ac3" => "audio/ac3",
        ".dts" => "audio/vnd.dts",
        ".srt" => "application/x-subrip",
        ".ass" or ".ssa" => "text/x-ssa",
        ".vtt" => "text/vtt",
        ".txt" or ".log" => "text/plain",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".ps1" => "text/plain",
        _ => null,
    };
}
