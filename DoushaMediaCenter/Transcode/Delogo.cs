using System.Diagnostics;
using System.Text.Json;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Transcode;

/// <summary>A logo in the picture, in source pixels. <see cref="Corner"/>: in a corner, where channel logos sit.</summary>
public sealed record LogoBox(int X, int Y, int W, int H, bool Corner = false);

/// <summary>The logos found, and <see cref="Frame"/>: the picture at <see cref="At"/> seconds to show (and mark) them on.</summary>
public sealed record LogoDetection(int Width, int Height, IReadOnlyList<LogoBox> Boxes, double At, string? Frame = null);

/// <summary>
/// Runs Tools/delogo/ltx_delogo.py (Python with PyTorch and diffusers): finding logos, and repainting them with
/// LTX-Video. The script reports progress as JSON lines.
/// </summary>
public static class Delogo
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static string Script => Path.Combine(AppContext.BaseDirectory, "Tools", "delogo", "ltx_delogo.py");

    public static async Task<LogoDetection> DetectAsync(string source, string framePng, CancellationToken cancellationToken)
    {
        LogoDetection? result = null;
        Directory.CreateDirectory(Path.GetDirectoryName(framePng)!);
        await RunAsync(["detect", "--input", source, "--frame", framePng], line =>
        {
            if (line.TryGetProperty("boxes", out _))
                result = line.Deserialize<LogoDetection>(Json);
        }, cancellationToken);
        return (result ?? throw new InvalidOperationException("没有得到检测结果"))
            with { Frame = File.Exists(framePng) ? framePng : null };
    }

    /// <summary>With <paramref name="track"/>, the boxes are where the logos are at <paramref name="at"/> seconds.</summary>
    public static Task RemoveAsync(string source, string output, IReadOnlyList<LogoBox> boxes, bool track, double at,
        Action<double> progress, CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "remove", "--input", source, "--output", output,
            "--boxes", JsonSerializer.Serialize(boxes.Select(b => new { x = b.X, y = b.Y, w = b.W, h = b.H })),
        };
        if (track)
            args.AddRange(["--track", "--at", at.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        return RunAsync(args, line =>
        {
            if (line.TryGetProperty("progress", out var done))
                progress(done.GetDouble());
        }, cancellationToken);
    }

    private static async Task RunAsync(IReadOnlyList<string> args, Action<JsonElement> onLine, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("python")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(Script);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Python");
        // stderr (model loading, ffmpeg) is only kept for the error message.
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var stderr = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                errors.Enqueue(line);
                while (errors.Count > 20)
                    errors.TryDequeue(out _);
            }
        });
        string? error = null;
        await using (cancellationToken.Register(() =>
                     {
                         try { process.Kill(entireProcessTree: true); }
                         catch (InvalidOperationException) { }
                     }))
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } text)
            {
                if (!text.StartsWith('{'))
                    continue;
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("error", out var e))
                    error = e.GetString();
                else
                    onLine(doc.RootElement.Clone());
            }
            await process.WaitForExitAsync(cancellationToken);
        }
        await stderr;
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 || error != null)
        {
            Log.Warning("Delogo", string.Join("\n", errors));
            throw new InvalidOperationException(error ?? $"处理失败（退出码 {process.ExitCode}）");
        }
    }
}
