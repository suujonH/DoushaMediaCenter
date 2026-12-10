using System.Diagnostics;
using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Computes a file's SHA-256, detects its MIME type from the first bytes, and records it in File as added by the user.</summary>
public sealed class HashFileTask(MetadataGroup job) : TrackedTask(TaskKind.Hash, "计算 SHA-256")
{
    private readonly long _size = new FileInfo(job.FilePath).Length;

    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Disk(job.FilePath)];
    public override double Weight => _size;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var path = job.FilePath;
        var info = new FileInfo(path);
        var total = info.Length;
        string mime;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                         bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[1 << 20];
            var clock = Stopwatch.StartNew();
            long done = 0;
            int read;
            byte[]? head = null;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                head ??= buffer[..Math.Min(read, MimeType.HeadLength)];
                done += read;
                var speed = done / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
                progress.Report(total == 0 ? null : (double)done / total,
                    $"{Size.Format(done)} / {Size.Format(total)} · {Size.Format((long)speed)}/s");
            }
            mime = MimeType.Detect(head ?? [], path);
        }

        var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        job.Store.Files.Upsert(new FileRecord(sha256, total, new DateTimeOffset(info.LastWriteTimeUtc), mime), imported: true);
        job.Sha256 = sha256;
        LocalPaths.Remember(sha256, path);
        progress.Report(1, $"{Size.Format(total)} · {mime} · {sha256[..12]}…");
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
