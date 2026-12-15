using System.Diagnostics;
using DoushaMedia.Shared;

namespace DoushaMediaCenter.Library;

/// <summary>Runs ffmpeg (next to the executable, else on PATH).</summary>
public static class Ffmpeg
{
    /// <summary>Saves one video frame at <paramref name="seconds"/> as JPEG (deinterlaced if needed, square pixels).</summary>
    public static Task GrabFrameAsync(string path, double seconds, string output, CancellationToken cancellationToken) =>
        RunAsync(["-v", "error", "-y", "-ss", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", path,
            "-map", "0:v:0", "-frames:v", "1", "-vf", "bwdif=mode=send_frame:deint=interlaced,scale=iw*sar:ih,setsar=1", "-q:v", "2",
            "-f", "image2", "-update", "1", output], output, cancellationToken);

    /// <summary>
    /// Runs idet over up to <paramref name="frames"/> frames from <paramref name="seconds"/> and returns the share of
    /// frames detected as interlaced (multi-frame detection), or null if nothing was determined.
    /// </summary>
    public static async Task<double?> InterlacedShareAsync(string path, int streamIndex, double seconds, int frames, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe"))
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-nostats", "-ss", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                     "-i", path, "-map", $"0:{streamIndex}", "-vf", "idet", "-frames:v", frames.ToString(), "-an", "-sn", "-f", "null", "-" })
            start.ArgumentList.Add(argument);
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return ParseIdet(await error);
    }

    /// <summary>Share of TFF+BFF among determined frames in the last "Multi frame detection" line.</summary>
    public static double? ParseIdet(string log)
    {
        var line = log.Split('\n').LastOrDefault(l => l.Contains("Multi frame detection:"));
        if (line == null)
            return null;
        var counts = System.Text.RegularExpressions.Regex.Matches(line, @"(TFF|BFF|Progressive):\s*(\d+)")
            .ToDictionary(m => m.Groups[1].Value, m => long.Parse(m.Groups[2].Value));
        var interlaced = counts.GetValueOrDefault("TFF") + counts.GetValueOrDefault("BFF");
        var total = interlaced + counts.GetValueOrDefault("Progressive");
        return total == 0 ? null : (double)interlaced / total;
    }

    private static async Task RunAsync(IEnumerable<string> arguments, string output, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe"))
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException($"ffmpeg failed: {(await error).Trim()}");
    }

    /// <summary>Copies one picture stream (e.g. embedded cover art) to <paramref name="output"/> without re-encoding.</summary>
    public static async Task ExtractPictureAsync(string path, int streamIndex, string output, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe"))
        {
            ArgumentList =
            {
                "-v", "error", "-y", "-i", path, "-map", $"0:{streamIndex}", "-c", "copy", "-frames:v", "1",
                "-f", "image2", "-update", "1", output,
            },
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException($"ffmpeg could not extract stream {streamIndex}: {(await error).Trim()}");
    }
}
