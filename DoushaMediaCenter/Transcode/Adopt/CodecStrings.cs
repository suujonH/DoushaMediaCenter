using System.Globalization;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <summary>RFC 6381 codec strings read from init segments.</summary>
internal static class CodecStrings
{
    /// <summary>hvc1.2.4.L120.90 style, from the hvcC box.</summary>
    public static string? Hevc(ReadOnlySpan<byte> init)
    {
        var box = init.IndexOf("hvcC"u8);
        var p = box + 4;
        if (box < 0 || p + 13 > init.Length) return null;

        var b = init[p + 1];
        var space = b >> 6;
        var tier = (b >> 5) & 1;
        var profile = b & 31;
        var compat = ((uint)init[p + 2] << 24) | ((uint)init[p + 3] << 16) | ((uint)init[p + 4] << 8) | init[p + 5];
        uint reversed = 0;
        for (var i = 0; i < 32; i++)
        {
            reversed = (reversed << 1) | (compat & 1);
            compat >>= 1;
        }

        var constraints = init.Slice(p + 6, 6).ToArray().ToList();
        while (constraints.Count > 0 && constraints[^1] == 0) constraints.RemoveAt(constraints.Count - 1);
        var level = init[p + 12];

        var text = new System.Text.StringBuilder("hvc1.");
        if (space > 0) text.Append("ABC"[space - 1]);
        text.Append(profile.ToString(CultureInfo.InvariantCulture)).Append('.');
        text.Append(reversed.ToString("X", CultureInfo.InvariantCulture)).Append('.');
        text.Append(tier == 1 ? 'H' : 'L').Append(level.ToString(CultureInfo.InvariantCulture));
        foreach (var c in constraints) text.Append('.').Append(c.ToString("X2", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    /// <summary>avc1.640029 style, from the avcC box.</summary>
    public static string? Avc(ReadOnlySpan<byte> init)
    {
        var box = init.IndexOf("avcC"u8);
        var p = box + 4;
        if (box < 0 || p + 4 > init.Length || init[p] != 1) return null;
        return "avc1." + init[p + 1].ToString("X2", CultureInfo.InvariantCulture)
                       + init[p + 2].ToString("X2", CultureInfo.InvariantCulture)
                       + init[p + 3].ToString("X2", CultureInfo.InvariantCulture);
    }

    public static string Video(string codec, ReadOnlySpan<byte> init, int height) => codec == "h264"
        ? Avc(init) ?? "avc1.640028"
        : Hevc(init) ?? height switch
        {
            <= 720 => "hvc1.2.4.L93.90",
            <= 1080 => "hvc1.2.4.L120.90",
            <= 2160 => "hvc1.2.4.L150.90",
            _ => "hvc1.2.4.L153.90",
        };

    public static string Audio(string codec) => codec switch
    {
        "opus" => "Opus",
        "flac" => "fLaC",
        _ => "mp4a.40.2",
    };
}
