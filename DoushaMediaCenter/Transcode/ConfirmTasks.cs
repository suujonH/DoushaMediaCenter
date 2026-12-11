using System.Diagnostics;
using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Writes a running stage's progress to its JobStage row (and so raises TranscodeStore.Changed) at most ~4 times a second.
/// Speed is the average bytes per second since the stage started.
/// </summary>
internal sealed class StageReporter(TranscodeStore store, string jobId, JobStage stage, long total)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _last = -1000;

    public TimeSpan Elapsed => _clock.Elapsed;

    /// <param name="done">Bytes moved so far (may count a verify pass); <paramref name="of"/> is the matching total.</param>
    public void Report(long done, long of)
    {
        var now = _clock.ElapsedMilliseconds;
        if (now - _last < 250 && done < of)
            return;
        _last = now;
        var speed = done / Math.Max(_clock.Elapsed.TotalSeconds, 0.001);
        store.UpdateStageProgress(jobId, stage, of > 0 ? Math.Round(100.0 * done / of, 1) : null, speed, total);
    }
}

/// <summary>A task that runs one stage of a job; <see cref="Started"/> tells a cancel whether <c>ExecuteAsync</c> was ever entered.</summary>
public abstract class StageTask(TaskKind kind, string title) : TrackedTask(kind, title)
{
    private volatile bool _started;

    public bool Started => _started;

    protected void MarkStarted() => _started = true;
}

/// <summary>
/// Archive stage of one job: copy the original to the NAS archive (hash-checked), or note that the copy is already there
/// (same size). Writes its own result to the stage row; <paramref name="finished"/> runs afterwards, whatever the outcome.
/// A pause or cancel is requested by <see cref="TrackedTask.Cancel"/>, after the caller has set the stage state.
/// </summary>
public sealed class ArchiveTask(TranscodeStore store, TranscodeJobRecord job, string archiveRoot, string? localPath, Action finished)
    : StageTask(TaskKind.Upload, "归档 · " + job.FileName)
{
    public string ArchivePath { get; } = Archive.FullPath(archiveRoot, job.Sha256, job.FileName);

    public override IReadOnlyList<string> Pools { get; } =
        [ResourcePools.Transfer, ResourcePools.Disk(localPath ?? Archive.FullPath(archiveRoot, job.Sha256, job.FileName))];

    public override double Weight => job.SourceSize;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        MarkStarted();
        try
        {
            if (!Directory.Exists(archiveRoot))
                throw new IOException($"无法访问归档目录 {archiveRoot}");
            var existing = new FileInfo(ArchivePath);
            if (existing.Exists && existing.Length == job.SourceSize)
            {
                progress.Report(1, "已在归档中");
                store.EndStage(job.Id, JobStage.Archive, StageState.Running, StageState.Done, total: job.SourceSize);
                return;
            }
            if (localPath is null || !File.Exists(localPath))
                throw new FileNotFoundException("本地文件不存在，归档中也没有");

            var reporter = new StageReporter(store, job.Id, JobStage.Archive, job.SourceSize);
            await Archive.CopyVerifiedAsync(localPath, ArchivePath, job.Sha256, (done, total, text) =>
            {
                progress.Report(total == 0 ? null : (double)done / total, text);
                reporter.Report(done, total);
            }, cancellationToken);
            Log.Info("Archive", $"Archived {job.FileName} to {ArchivePath}");
            progress.Report(1, "已归档 · 校验通过");
            store.EndStage(job.Id, JobStage.Archive, StageState.Running, StageState.Done, total: job.SourceSize);
        }
        catch (OperationCanceledException)
        {
            // Paused: the state is already Paused. Canceled from the task center: back to not started.
            store.EndStage(job.Id, JobStage.Archive, StageState.Running, StageState.NotStarted);
            throw;
        }
        catch (Exception e)
        {
            store.EndStage(job.Id, JobStage.Archive, StageState.Running, StageState.Failed, $"归档失败：{e.Message}");
            throw;
        }
        finally
        {
            finished();
        }
    }
}

/// <summary>
/// Bucket stage of one job: upload the original (local copy, else the archive copy) to the distribution bucket as
/// source/&lt;sha256&gt;, or note that the object is already there. Same state handling as <see cref="ArchiveTask"/>.
/// </summary>
public sealed class UploadSourceTask(TranscodeStore store, TranscodeJobRecord job, ISourceBucket bucket, string? archivePath,
    string? localPath, Action finished) : StageTask(TaskKind.Upload, "上传分发桶 · " + job.FileName)
{
    // No Disk pool: the upload runs beside the archive copy of the same file.
    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Transfer];

    public override double Weight => job.SourceSize;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        MarkStarted();
        try
        {
            using var s3 = bucket;
            var key = S3Storage.SourceKey(job.Sha256);
            if (await s3.GetSizeAsync(key, cancellationToken) == job.SourceSize)
            {
                progress.Report(1, "分发桶中已有");
                store.EndStage(job.Id, JobStage.Bucket, StageState.Running, StageState.Done, total: job.SourceSize);
                return;
            }
            // The local copy may have gone since this task was made; the archive copy was verified when it was written.
            var path = localPath is { } local && File.Exists(local) ? local
                : archivePath is { } archived && File.Exists(archived) ? archived
                : throw new FileNotFoundException("本地文件和归档副本都不存在，无法上传");
            var reporter = new StageReporter(store, job.Id, JobStage.Bucket, job.SourceSize);
            // Reading the source from the NAS archive counts against the download limit too.
            var fromArchive = path == archivePath;
            long counted = 0;
            await s3.UploadAsync(path, key, (done, total) =>
            {
                if (fromArchive)
                    Throttle.Download.Wait(done - Interlocked.Exchange(ref counted, done), cancellationToken);
                var fraction = total > 0 ? (double)done / total : 0;
                var speed = done / Math.Max(reporter.Elapsed.TotalSeconds, 0.001);
                progress.Report(fraction, $"{Archive.Size(done)} / {Archive.Size(total)} · {Archive.Size((long)speed)}/s");
                reporter.Report(done, total);
            }, cancellationToken);
            Log.Info("Upload", $"Uploaded {job.FileName} to {key}");
            progress.Report(1, "已上传");
            store.EndStage(job.Id, JobStage.Bucket, StageState.Running, StageState.Done, total: job.SourceSize);
        }
        catch (OperationCanceledException)
        {
            store.EndStage(job.Id, JobStage.Bucket, StageState.Running, StageState.NotStarted);
            throw;
        }
        catch (Exception e)
        {
            store.EndStage(job.Id, JobStage.Bucket, StageState.Running, StageState.Failed, $"上传分发桶失败：{e.Message}");
            throw;
        }
        finally
        {
            finished();
        }
    }
}

/// <summary>NAS archive layout: &lt;root&gt;/&lt;sha 2&gt;/&lt;sha&gt;.&lt;ext&gt;.</summary>
public static class Archive
{
    public static string RelativePath(string sha256, string fileName) =>
        $"{sha256[..2]}/{sha256}{Path.GetExtension(fileName).ToLowerInvariant()}";

    public static string FullPath(string root, string sha256, string fileName) =>
        Path.Combine(root, RelativePath(sha256, fileName).Replace('/', Path.DirectorySeparatorChar));

    /// <summary>True if <paramref name="path"/> is inside <paramref name="directory"/> (case-insensitive, after normalising).</summary>
    public static bool IsInside(string path, string directory)
    {
        var full = Path.GetFullPath(path);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>SHA-256 of a file as lowercase hex, reporting progress.</summary>
    public static async Task<string> HashAsync(string path, Action<long, long, string> progress, CancellationToken cancellationToken)
    {
        var total = new FileInfo(path).Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await Pump(input, total, cancellationToken, (buffer, read) =>
        {
            hash.AppendData(buffer, 0, read);
            return ValueTask.CompletedTask;
        }, (done, speed) => progress(done, total, $"校验归档副本 {Size(done)} / {Size(total)} · {Size(speed)}/s"));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Copies with hashing to a .part file, checks the hash, re-reads the copy to verify it, then renames.</summary>
    public static async Task CopyVerifiedAsync(string source, string target, string sha256, Action<long, long, string> progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        var total = new FileInfo(source).Length;
        try
        {
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
                {
                    await Pump(input, total, cancellationToken, (buffer, read) =>
                    {
                        hash.AppendData(buffer, 0, read);
                        return output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }, (done, speed) => progress(done, total * 2, $"复制 {Size(done)} / {Size(total)} · {Size(speed)}/s"), Throttle.Upload);
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256)
                    throw new InvalidOperationException("源文件内容已改变（SHA-256 不符）");
            }

            using (var verify = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using var copy = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await Pump(copy, total, cancellationToken, (buffer, read) =>
                {
                    verify.AppendData(buffer, 0, read);
                    return ValueTask.CompletedTask;
                }, (done, speed) => progress(total + done, total * 2, $"校验 {Size(done)} / {Size(total)} · {Size(speed)}/s"), Throttle.Download);
                if (Convert.ToHexStringLower(verify.GetHashAndReset()) != sha256)
                    throw new IOException("归档副本校验失败（SHA-256 不符）");
            }
            File.Move(part, target, overwrite: true);
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    private static async Task Pump(Stream input, long total, CancellationToken cancellationToken, Func<byte[], int, ValueTask> handle,
        Action<long, long> progress, RateLimiter? limiter = null)
    {
        var buffer = new byte[4 << 20];
        var clock = Stopwatch.StartNew();
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (limiter != null)
                await limiter.WaitAsync(read, cancellationToken);
            await handle(buffer, read);
            done += read;
            progress(done, (long)(done / Math.Max(clock.Elapsed.TotalSeconds, 0.001)));
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Archive", $"Could not delete {path}: {e.Message}");
        }
    }

    public static string Size(long bytes) => Library.Size.Format(bytes);
}
