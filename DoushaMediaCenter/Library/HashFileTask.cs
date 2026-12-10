using System.Diagnostics;
using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Computes a file's SHA-256 and records it in the File table.</summary>
public sealed class HashFileTask(string path, FileStore files) : TrackedTask(TaskKind.Hash, Path.GetFileName(path))
{
    public string FilePath => path;

    /// <summary>Set once the task has completed.</summary>
    public string? Sha256 { get; private set; }

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        var total = info.Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                         bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[1 << 20];
            var clock = Stopwatch.StartNew();
            long done = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                done += read;
                var speed = done / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
                progress.Report(total == 0 ? null : (double)done / total,
                    $"{Size.Format(done)} / {Size.Format(total)} · {Size.Format((long)speed)}/s");
            }
        }

        var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        Sha256 = sha256;
        files.Upsert(new FileRecord(sha256, total, new DateTimeOffset(info.LastWriteTimeUtc)));
        progress.Report(1, $"{Size.Format(total)} · SHA-256 {sha256[..12]}…");
    }
}

internal static class Size
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes)
    {
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {Units[unit]}";
    }
}
