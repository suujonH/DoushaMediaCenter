using System.Diagnostics;

namespace DoushaMediaCenter.Library;

/// <summary>Runs ffmpeg (next to the executable, else on PATH).</summary>
public static class Ffmpeg
{
    /// <summary>Saves one video frame at <paramref name="seconds"/> as JPEG (deinterlaced if needed, square pixels).</summary>
    public static Task GrabFrameAsync(string path, double seconds, string output, CancellationToken cancellationToken) =>
        RunAsync(["-v", "error", "-y", "-ss", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", path,
            "-map", "0:v:0", "-frames:v", "1", "-vf", "bwdif=mode=send_frame:deint=interlaced,scale=iw*sar:ih,setsar=1", "-q:v", "2",
            "-f", "image2", "-update", "1", output], output, cancellationToken);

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
        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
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
        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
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
