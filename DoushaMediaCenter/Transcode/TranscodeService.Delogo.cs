using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

public sealed partial class TranscodeService
{
    /// <summary>Why the file cannot be replaced right now (a job is archiving, uploading or transcoding it), or null.</summary>
    public string? ReplaceBlockedReason(string sha256) =>
        Store.List().Any(j => j.Sha256 == sha256 && (j.State is JobState.Archiving or JobState.Running ||
            j.Stages.Any(st => st.State == StageState.Running && st.Stage is JobStage.Archive or JobStage.Bucket)))
            ? "文件正在归档、上传或转码，请先取消或等待结束" : null;

    /// <summary>
    /// Replaces the file with an edited version made elsewhere (the edit window's output), like SaveMetadataAsync:
    /// new hash, archive and local copy, unfinished jobs back to awaiting confirmation. The content file is copied, not moved.
    /// </summary>
    public Task<string> ReplaceWithFileAsync(string sha256, string content, bool remeasure,
        CancellationToken cancellationToken = default, IProgress<(double Done, string Text)>? progress = null) =>
        ReplaceFileAsync(sha256, (_, _) => Task.FromResult<Replacement?>(new Replacement(
            "编辑", "正在写入", Path.GetExtension(content), [], remeasure, WorkShare: 0.3,
            (temp, report, ct) => CopyContentAsync(content, temp, report, ct))), cancellationToken, progress);

    private static async Task CopyContentAsync(string from, string to, Action<double> report, CancellationToken ct)
    {
        await Task.Run(() => File.Copy(from, to, overwrite: true), ct);
        report(1);
    }
}
