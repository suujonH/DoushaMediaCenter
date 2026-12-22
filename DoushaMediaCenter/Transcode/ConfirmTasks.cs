using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Writes a running stage's progress and the bytes of its last second to its JobStage row (and so raises TranscodeStore.Changed)
/// as <see cref="TransferMeter"/> reports them.
/// </summary>
internal sealed class StageReporter : IDisposable
{
    private readonly TransferMeter _meter;
    private long _of;

    public StageReporter(TranscodeStore store, string jobId, JobStage stage, long total) =>
        _meter = new TransferMeter((done, speed) =>
        {
            var of = Interlocked.Read(ref _of);
            store.UpdateStageProgress(jobId, stage, of > 0 ? Math.Round(100.0 * done / of, 1) : null, speed, total);
        });

    /// <param name="done">Bytes moved so far (may count a verify pass); <paramref name="of"/> is the matching total.</param>
    public void Report(long done, long of)
    {
        Interlocked.Exchange(ref _of, of);
        _meter.Add(done, last: done >= of);
    }

    public void Dispose() => _meter.Dispose();
}

/// <summary>A task that runs one stage of a job; <see cref="Started"/> tells a cancel whether <c>ExecuteAsync</c> was ever entered.</summary>
public abstract class StageTask(TaskKind kind, string title) : TrackedTask(kind, title)
{
    private volatile bool _started;

    public bool Started => _started;

    protected void MarkStarted() => _started = true;
}

/// <summary>
/// Archive stage of one job: copy the original into the archive storage under <paramref name="key"/> (hash-checked) and
/// record it in the DB; a file the DB already lists in this storage is not touched (the DB is trusted, nothing is probed).
/// Writes its own result to the stage row; <paramref name="finished"/> runs afterwards, whatever the outcome.
/// A pause or cancel is requested by <see cref="TrackedTask.Cancel"/>, after the caller has set the stage state.
/// </summary>
public sealed class ArchiveTask(TranscodeStore store, FileStore files, TranscodeJobRecord job, IStorageClient storage,
    StorageRecord record, string key, string? localPath, Action finished)
    : StageTask(TaskKind.Upload, "归档 · " + job.FileName)
{
    public override string? MediaName => job.FileName;
    public override string? MediaSha256 => job.Sha256;
    public override string StageName => "归档";

    public override IReadOnlyList<string> Pools { get; } =
        [ResourcePools.Transfer, ResourcePools.Disk(storage.LocalPathOf(key) ?? localPath ?? key)];

    public override double Weight => job.SourceSize;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        MarkStarted();
        try
        {
            using var client = storage;
            if (files.GetArchive(job.Sha256) is { } archived && archived.StorageId == record.Id)
            {
                progress.Report(1, "已在归档中");
                store.EndStage(job.Id, JobStage.Archive, StageState.Running, StageState.Done, total: job.SourceSize);
                return;
            }
            if (localPath is null || !File.Exists(localPath))
                throw new FileNotFoundException("本地文件不存在");

            using var reporter = new StageReporter(store, job.Id, JobStage.Archive, job.SourceSize);
            await client.PutFileAsync(localPath, key, job.Sha256, (done, total, text) =>
            {
                progress.Report(total == 0 ? null : (double)done / total, text);
                reporter.Report(done, total);
            }, cancellationToken);
            files.SetArchive(job.Sha256, record.Id, key);
            Log.Info("Archive", $"Archived {job.FileName} to {record.Name}: {key}");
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
/// Bucket stage of one job (local archive only): upload the original (local copy, else the archive copy) to the default
/// streaming storage as source/&lt;sha256&gt;, and remember which storage holds it. Same state handling as <see cref="ArchiveTask"/>.
/// </summary>
public sealed class UploadSourceTask(TranscodeStore store, TranscodeJobRecord job, IStorageClient bucket, string storageId,
    string? archiveLocalPath, string? localPath, Action finished) : StageTask(TaskKind.Upload, "上传源文件 · " + job.FileName)
{
    public override string? MediaName => job.FileName;
    public override string? MediaSha256 => job.Sha256;
    public override string StageName => "上传源文件";

    // No Disk pool: the upload runs beside the archive copy of the same file.
    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Transfer];

    public override double Weight => job.SourceSize;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        MarkStarted();
        try
        {
            using var client = bucket;
            var key = StorageKeys.Source(job.Sha256);
            // The local copy may have gone since this task was made; the archive copy was verified when it was written.
            var path = localPath is { } local && File.Exists(local) ? local
                : archiveLocalPath is { } archived && File.Exists(archived) ? archived
                : throw new FileNotFoundException("本地文件和归档副本都不存在，无法上传");
            using var reporter = new StageReporter(store, job.Id, JobStage.Bucket, job.SourceSize);
            // Reading the source from the NAS archive counts against the download limit too.
            var fromArchive = path == archiveLocalPath;
            long counted = 0;
            await client.PutFileAsync(path, key, job.Sha256, (done, total, text) =>
            {
                if (fromArchive)
                    Throttle.Download.Wait(done - Interlocked.Exchange(ref counted, done), cancellationToken);
                progress.Report(total > 0 ? (double)done / total : 0, text);
                reporter.Report(done, total);
            }, cancellationToken);
            store.SetSourceStorage(job.Id, storageId);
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
            store.EndStage(job.Id, JobStage.Bucket, StageState.Running, StageState.Failed, $"上传源文件失败：{e.Message}");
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
        using var meter = new TransferMeter((done, speed) => progress(done, (long)speed));
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (limiter != null)
                await limiter.WaitAsync(read, cancellationToken);
            await handle(buffer, read);
            done += read;
            meter.Add(done, last: done >= total);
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
