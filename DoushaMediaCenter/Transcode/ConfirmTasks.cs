using System.Diagnostics;
using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// "确认编码" for one job: copy the original to the NAS archive, upload it to the distribution bucket, then delete
/// the local copy if the app owns it (it lives in the working directory) and queue the job for workers.
/// </summary>
public sealed class ConfirmGroup : TaskGroup
{
    public ConfirmGroup(TranscodeJobRecord job, PipelineSettings settings, TranscodeStore store)
        : base(TaskKind.Upload, "确认编码 · " + job.FileName)
    {
        Job = job;
        Store = store;
        ArchiveRoot = settings.Storage.ArchiveRoot?.Trim() ?? throw new InvalidOperationException("未设置 NAS 归档目录");
        WorkingDirectory = settings.Storage.EffectiveWorkingDirectory;
        Distribution = settings.Storage.Distribution;
        DeleteOriginal = settings.Storage.DeleteOriginalAfterArchive;
        ArchivePath = Archive.FullPath(ArchiveRoot, job.Sha256, job.FileName);
        LocalPath = new[] { job.SourcePath, Library.LocalPaths.Find(job.Sha256) }
            .FirstOrDefault(path => path != null && File.Exists(path) && new FileInfo(path).Length == job.SourceSize);

        var archive = Add(new ArchiveTask(this));
        var upload = new UploadSourceTask(this);
        upload.After(archive);
        Add(upload);
        var finish = new FinishConfirmTask(this);
        finish.After(upload);
        Add(finish);
    }

    public TranscodeJobRecord Job { get; }
    public TranscodeStore Store { get; }
    public string ArchiveRoot { get; }
    public string WorkingDirectory { get; }
    public S3Location Distribution { get; }
    public string ArchivePath { get; }

    /// <summary>Delete the user's original after the archive copy is verified.</summary>
    public bool DeleteOriginal { get; }

    /// <summary>Set once this run has checked the archive copy's SHA-256 (copied or re-hashed).</summary>
    public bool ArchiveVerified { get; set; }

    /// <summary>The local original if it is still there unchanged (same size); else the archive copy is read.</summary>
    public string? LocalPath { get; }

    public string ReadPath => LocalPath ?? ArchivePath;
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
                    }, (done, speed) => progress(done, total * 2, $"复制 {Size(done)} / {Size(total)} · {Size(speed)}/s"));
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
                }, (done, speed) => progress(total + done, total * 2, $"校验 {Size(done)} / {Size(total)} · {Size(speed)}/s"));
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
        Action<long, long> progress)
    {
        var buffer = new byte[4 << 20];
        var clock = Stopwatch.StartNew();
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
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

/// <summary>Copies the original into the NAS archive; skipped when a copy of the same size is already there.</summary>
public sealed class ArchiveTask(ConfirmGroup job) : TrackedTask(TaskKind.Upload, "复制到 NAS 归档")
{
    public override IReadOnlyList<string> Pools { get; } =
        [ResourcePools.Transfer, ResourcePools.Disk(job.ReadPath)];

    public override double Weight => job.Job.SourceSize;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(job.ArchiveRoot))
            throw new IOException($"无法访问归档目录 {job.ArchiveRoot}");
        var existing = new FileInfo(job.ArchivePath);
        if (existing.Exists && existing.Length == job.Job.SourceSize)
        {
            // A size match is enough to skip the copy, but not to delete the original: hash the archive copy first.
            if (!job.DeleteOriginal || job.LocalPath == null)
            {
                progress.Report(1, "已在归档中");
                return;
            }
            var hash = await Archive.HashAsync(job.ArchivePath, (done, total, text) =>
                progress.Report(total == 0 ? null : (double)done / total, text), cancellationToken);
            if (hash == job.Job.Sha256)
            {
                job.ArchiveVerified = true;
                progress.Report(1, "已在归档中 · 校验通过");
                return;
            }
            Log.Warning("Archive", $"Archive copy of {job.Job.FileName} does not match its SHA-256; copying again");
        }
        if (job.LocalPath is not { } source)
            throw new FileNotFoundException("本地文件不存在，归档中也没有");

        job.Store.SetLocalProgress(job.Job.Id, "Archiving", 0);
        await Archive.CopyVerifiedAsync(source, job.ArchivePath, job.Job.Sha256, (done, total, text) =>
        {
            progress.Report(total == 0 ? null : (double)done / total, text);
        }, cancellationToken);
        job.ArchiveVerified = true;
        Log.Info("Archive", $"Archived {job.Job.FileName} to {job.ArchivePath}");
        progress.Report(1, "已归档 · 校验通过");
    }
}

/// <summary>Uploads the original (local copy, else the archive copy) to the distribution bucket as source/&lt;sha256&gt;.</summary>
public sealed class UploadSourceTask(ConfirmGroup job) : TrackedTask(TaskKind.Upload, "上传到 S3 分发桶")
{
    public override IReadOnlyList<string> Pools { get; } =
        [ResourcePools.Transfer, ResourcePools.Disk(job.ReadPath)];

    public override double Weight => job.Job.SourceSize;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        using var s3 = new S3Storage(job.Distribution);
        var key = S3Storage.SourceKey(job.Job.Sha256);
        if (await s3.GetSizeAsync(key, cancellationToken) == job.Job.SourceSize)
        {
            progress.Report(1, "分发桶中已有");
            return;
        }
        // The local copy may have gone since the group was made; the archive copy was verified just before.
        var path = job.LocalPath is { } local && File.Exists(local) ? local : job.ArchivePath;
        var clock = Stopwatch.StartNew();
        await s3.UploadAsync(path, key, (done, total) =>
        {
            var speed = (long)(done / Math.Max(clock.Elapsed.TotalSeconds, 0.001));
            var fraction = total > 0 ? (double)done / total : 0;
            progress.Report(fraction, $"{Archive.Size(done)} / {Archive.Size(total)} · {Archive.Size(speed)}/s");
            job.Store.SetLocalProgress(job.Job.Id, "Uploading", Math.Round(fraction * 100, 1));
        }, cancellationToken);
        Log.Info("Upload", $"Uploaded {job.Job.FileName} to {key}");
        progress.Report(1, "已上传");
    }
}

/// <summary>
/// Deletes the local original if it lives in the app's working directory (a copy the app made), or, when
/// "归档后删除原片" is on and the archive copy was verified this run, the user's own file; then hands the job to the workers.
/// </summary>
public sealed class FinishConfirmTask(ConfirmGroup job) : TrackedTask(TaskKind.Save, "排队等待 Worker")
{
    protected internal override Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var message = "已加入队列";
        if (job.LocalPath is { } local && Archive.IsInside(local, job.WorkingDirectory))
        {
            Archive.TryDelete(local);
            message += " · 已删除工作目录中的副本";
            Log.Info("Archive", $"Deleted working copy {local}");
        }
        else if (job.LocalPath is { } original && job.DeleteOriginal && job.ArchiveVerified
                 && !string.Equals(Path.GetFullPath(original), Path.GetFullPath(job.ArchivePath), StringComparison.OrdinalIgnoreCase))
        {
            Archive.TryDelete(original);
            if (!File.Exists(original))
            {
                message += " · 已删除原片";
                Log.Info("Archive", $"Deleted original {original} (archived at {job.ArchivePath})");
            }
        }
        if (job.Store.Get(job.Job.Id) is { State: JobState.Archiving })
            job.Store.SetState(job.Job.Id, JobState.Queued);
        progress.Report(1, message);
        return Task.CompletedTask;
    }
}
