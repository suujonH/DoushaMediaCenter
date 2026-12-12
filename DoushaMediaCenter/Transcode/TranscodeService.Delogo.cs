using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

public sealed partial class TranscodeService
{
    /// <summary>Why the file cannot be replaced right now, or null. Running work is stopped by the replace itself.</summary>
    public string? ReplaceBlockedReason(string sha256) => IsReplacing(sha256) ? "正在替换这个文件" : null;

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
