using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <summary>Packages the kept whole-file encode locally. Not in the encoder pool: nothing is encoded again.</summary>
internal sealed class AdoptPackageTask(AdoptionService owner, AdoptionRecord record, PackageInput input, string fileName)
    : TrackedTask(TaskKind.Encode, "打包本机转码 · " + fileName)
{
    public override string? MediaName => fileName;
    public override string? MediaSha256 => record.Sha256;
    public override string StageName => "打包";

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        try
        {
            await AdoptPackager.RunAsync(input, (p, t) => progress.Report(p, t), cancellationToken);
            owner.Store.SetState(record.Sha256, record.Id, AdoptionState.Packaging, AdoptionState.Ready);
            owner.RequestCheck();
        }
        catch (Exception) when (owner.SystemStopping())
        {
            // Windows ended ffmpeg, not a fault of the file: the setting stays Packaging, which starts over after the restart.
            owner.PackageAgainUnlessStopped(record);
            throw;
        }
        catch (OperationCanceledException)
        {
            owner.Store.SetState(record.Sha256, record.Id, AdoptionState.Packaging, AdoptionState.Failed, "已取消");
            owner.Failed(record, "打包已取消");
            AdoptionService.DeleteDirectory(record.PackagePath);
            throw;
        }
        catch (Exception e)
        {
            owner.Store.SetState(record.Sha256, record.Id, AdoptionState.Packaging, AdoptionState.Failed, "打包失败：" + e.Message);
            owner.Failed(record, "打包失败：" + e.Message);
            AdoptionService.DeleteDirectory(record.PackagePath);
            throw;
        }
    }
}

/// <summary>
/// Uploads the local package to the streaming storage under a fresh media/adopt-&lt;guid&gt;/ prefix (manifest last), then records
/// it as the file's output. The setting goes Ready -> Uploading only when the task starts, so a task canceled while queued
/// changes nothing. The prefix is held for deletion before the first byte (a crash leaves a purge row, not orphans); a
/// failure puts the setting back to Ready and releases the hold, a commit removes it.
/// </summary>
internal sealed class AdoptUploadTask(AdoptionService owner, AdoptionRecord record, StorageRecord storage, string fileName)
    : TrackedTask(TaskKind.Upload, "上传本机转码 · " + fileName)
{
    public override string? MediaName => fileName;
    public override string? MediaSha256 => record.Sha256;
    public override string StageName => "上传";

    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Transfer];

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var sha = record.Sha256;
        // Moved back to 未分类 while queued: the next check starts over.
        if (owner.TargetOf(sha) == null)
            return;
        // Replaced, already uploading or superseded meanwhile: nothing to do.
        if (!owner.Store.SetState(sha, record.Id, AdoptionState.Ready, AdoptionState.Uploading))
            return;

        var outputId = "adopt-" + Guid.NewGuid().ToString("N");
        var prefix = $"media/{outputId}/";
        var held = false;
        var committed = false;
        try
        {
            if (AdoptPackager.Load(record.PackagePath) is not { } manifest)
                throw new PermanentException("打包结果不存在，请重新设置");
            var outDir = AdoptPackager.OutDir(record.PackagePath);
            var jobId = record.JobId;
            if (string.IsNullOrEmpty(jobId) || owner.Transcode.Store.Get(jobId) == null)
                throw new PermanentException("转码任务已删除");

            var paths = Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories)
                .Where(p => !p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(Path.GetFileName(p), "manifest.json", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).ToList();
            var total = paths.Sum(p => new FileInfo(p).Length);
            var files = new List<PackageFile>();
            long before = 0;
            StageReporter? stage = null;
            if (owner.Transcode.GpuOnly())
            {
                owner.Transcode.Store.SetStage(jobId, new StageRecord(JobStage.Process, StageState.Running, 0, Total: total));
                stage = new StageReporter(owner.Transcode.Store, jobId, JobStage.Process, total);
            }
            owner.Store.HoldPartial(storage.Id, prefix);
            held = true;
            using var client = owner.Transcode.StorageFactory(storage);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = prefix + Path.GetRelativePath(outDir, path).Replace('\\', '/');
                var size = new FileInfo(path).Length;
                string hash;
                await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                    hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
                var offset = before;
                void Report(long done, long of, string text)
                {
                    progress.Report(total > 0 ? (offset + done) / (double)total : null, text);
                    stage?.Report(offset + done, total);
                }
                if (client is S3Storage s3)
                    await s3.PutFileWithTypeAsync(path, key, AdoptUpload.ContentTypeOf(key), Report, cancellationToken);
                else
                    await client.PutFileAsync(path, key, hash, Report, cancellationToken);
                before += size;
                files.Add(new PackageFile(key, size, hash));
            }

            var final = manifest.WithPrefix(prefix, files);
            var indented = new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = true };
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(final, indented));
            await File.WriteAllBytesAsync(Path.Combine(outDir, "manifest.json"), bytes, cancellationToken);
            await client.PutBytesAsync(prefix + "manifest.json", bytes, "application/json", null, cancellationToken);

            var json = JsonSerializer.Serialize(final, ProtocolJson.Options);
            committed = owner.Store.CommitUpload(sha, record.Id, outputId, jobId, storage.Id, prefix, json, fileName,
                owner.Transcode.Store, replaceWorker: owner.Transcode.GpuOnly());
            if (committed)
            {
                Log.Info("Adopt", $"已上传本机转码 {fileName} 到 {storage.Name}");
                // Measured right after the local encode, of this very video.
                if (owner.MeasuredVmaf(record) is { } v)
                    owner.Transcode.Store.SaveVmaf(outputId, [v]);
                AdoptionService.DeleteDirectory(record.PackagePath);
                owner.DropEncodes(record);
                owner.RequestCheck();  // completes the job
            }
            else
            {
                // Replaced or superseded by a Worker output meanwhile: not an error, the upload is just not used.
                Log.Info("Adopt", $"本机转码已被取代，丢弃上传 {fileName}");
                owner.Store.ReleasePartial(storage.Id, prefix);
                AdoptionService.DeleteDirectory(record.PackagePath);
            }
        }
        catch (Exception e) when (committed)
        {
            // After the commit nothing may be purged or reverted: the output is live.
            Log.Warning("Adopt", $"Finishing the upload of {fileName} failed after it was committed: {e.Message}");
        }
        catch (PermanentException e)
        {
            Release(held, prefix);
            owner.Store.SetState(sha, record.Id, AdoptionState.Uploading, AdoptionState.Failed, e.Message);
            owner.Failed(record, e.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            Revert("上传已取消", held, prefix);
            throw;
        }
        catch (Exception e)
        {
            Revert("上传失败：" + e.Message, held, prefix);
            throw;
        }
    }

    private void Revert(string message, bool held, string prefix)
    {
        // Release first: once the state is Ready another upload may start.
        Release(held, prefix);
        owner.Store.SetState(record.Sha256, record.Id, AdoptionState.Uploading, AdoptionState.Ready, message);
        // It is tried again by the next check.
        if (owner.Transcode.GpuOnly() && record.JobId is { } job)
            owner.Transcode.Store.EndStage(job, JobStage.Process, StageState.Running, StageState.NotStarted);
    }

    private void Release(bool held, string prefix)
    {
        if (held)
            owner.Store.ReleasePartial(storage.Id, prefix);
    }

    /// <summary>An error retrying cannot fix (the package or the job is gone): the setting goes to Failed.</summary>
    private sealed class PermanentException(string message) : Exception(message);
}

internal static class AdoptUpload
{
    public static string ContentTypeOf(string key) => Path.GetExtension(key).ToLowerInvariant() switch
    {
        ".mp4" => key.Contains("/audio/", StringComparison.Ordinal) ? "audio/mp4" : "video/mp4",
        ".m3u8" => "application/vnd.apple.mpegurl",
        ".vtt" => "text/vtt; charset=utf-8",
        ".json" => "application/json",
        _ => "application/octet-stream",
    };
}
