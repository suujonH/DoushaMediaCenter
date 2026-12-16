using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

public sealed partial class TranscodeService
{
    private const int SourceDeleteAttempts = 10;

    /// <summary>Wait before another try (longer each time) while the file is in use or the archive cannot be reached.</summary>
    internal TimeSpan SourceDeleteRetry { get; set; } = TimeSpan.FromMinutes(1);

    private readonly Lock _sourceDeleteGate = new();
    private readonly HashSet<string> _sourceDeletes = [];

    /// <summary>
    /// Deletes the source file on this computer once its stream is uploaded and it is archived (called when either has
    /// finished, so the later one does it). Files of earlier sessions are not looked for.
    /// </summary>
    public void DeleteLocalSource(string sha256)
    {
        if (!settings.Value.DeleteSource || SourceToDelete(sha256) == null)
            return;
        lock (_sourceDeleteGate)
        {
            if (!_sourceDeletes.Add(sha256))
                return;
        }
        Enqueue(1);

        void Enqueue(int attempt)
        {
            if (SourceToDelete(sha256) is not var (job, path) || !settings.Value.DeleteSource)
            {
                End();
                return;
            }
            tasks.Enqueue(new DeleteSourceFileTask(this, job, path, retry =>
            {
                if (retry && attempt < SourceDeleteAttempts)
                    _ = Task.Delay(SourceDeleteRetry * attempt).ContinueWith(_ => Enqueue(attempt + 1), TaskScheduler.Default);
                else
                    End();
            }));
        }

        void End()
        {
            lock (_sourceDeleteGate)
                _sourceDeletes.Remove(sha256);
        }
    }

    /// <summary>The completed job and its local file; null unless the stream is up, the file is archived and no job needs it.</summary>
    internal (TranscodeJobRecord Job, string Path)? SourceToDelete(string sha256)
    {
        if (IsReplacing(sha256) || Store.FindActive(sha256) != null || Store.CurrentOutput(sha256) == null || Archives.Find(sha256) == null)
            return null;
        foreach (var job in Store.List().Where(j => j.Sha256 == sha256 && j.State == JobState.Completed))
        {
            if (FindLocal(job) is { } path)
                return (job, path);
        }
        return null;
    }

    internal bool IsWorkingCopy(string path) => Archive.IsInside(path, Storage.EffectiveWorkingDirectory);

    /// <summary>Whether the archive really holds the file now (the DB alone is not enough to delete an original).</summary>
    internal async Task<bool> IsArchivedAsync(TranscodeJobRecord job, CancellationToken ct)
    {
        if (Archives.Find(job.Sha256) is not { } archive || storages.Get(archive.StorageId) is not { } record)
            return false;
        using var client = StorageFactory(record);
        return await client.GetSizeAsync(archive.Key, ct) == job.SourceSize;
    }
}

/// <summary>
/// Deletes the source file of a completed job: its content must still be what was archived, and the archive must hold
/// another copy. The user's own file goes to the Recycle Bin, the app's working copy is deleted.
/// </summary>
internal sealed class DeleteSourceFileTask(TranscodeService service, TranscodeJobRecord job, string path, Action<bool> finished)
    : TrackedTask(TaskKind.Hash, "删除源文件 · " + job.FileName)
{
    public override string? MediaName => job.FileName;
    public override string? MediaSha256 => job.Sha256;
    public override string StageName => "删除源文件";

    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Disk(path)];

    public override double Weight => job.SourceSize;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var retry = false;
        try
        {
            if (QualityProbeTask.ActiveOf(job.Sha256).Count > 0 || !await service.IsArchivedAsync(job, cancellationToken))
            {
                retry = true;
                progress.Report(null, "稍后再试");
                return;
            }
            // Edited in place since (even at the same size): this is not the archived content any more.
            if (await HashAsync(progress, cancellationToken) != job.Sha256)
            {
                Log.Warning("Archive", $"源文件内容已改变，保留：{path}");
                progress.Report(1, "内容已改变，已保留");
                return;
            }
            if (!await IsSeparateCopyAsync(cancellationToken))
            {
                Log.Warning("Archive", $"源文件就是归档文件，保留：{path}");
                progress.Report(1, "就是归档文件，已保留");
                return;
            }
            // A new job or a replacement may have started while hashing.
            if (service.SourceToDelete(job.Sha256) == null)
                return;
            if (service.IsWorkingCopy(path))
                File.Delete(path);
            else
                TranscodeService.RecycleFile(path);
            Log.Info("Archive", $"已归档并上传，删除源文件 {path}");
            progress.Report(1, "已删除");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // In use (player, encoder) or the archive is offline.
            Log.Warning("Archive", $"暂时不能删除源文件 {path}：{e.Message}");
            retry = true;
            throw;
        }
        finally
        {
            finished(retry);
        }
    }

    private async Task<string> HashAsync(TaskProgress progress, CancellationToken ct)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        long done = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            done += read;
            progress.Report(stream.Length > 0 ? (double)done / stream.Length : null, "校验源文件");
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The source may be the archived file itself under another path (a share, a mapped drive): moved aside, the archive must still have its copy.</summary>
    private async Task<bool> IsSeparateCopyAsync(CancellationToken ct)
    {
        var aside = path + ".deleting";
        File.Move(path, aside);
        try
        {
            return await service.IsArchivedAsync(job, ct);
        }
        finally
        {
            File.Move(aside, path);
        }
    }
}
