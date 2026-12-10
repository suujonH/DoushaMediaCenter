using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Copies the pictures embedded in a media file (cover art, image attachments) into the image cache as files of
/// their own (one per content: identical pictures share a row and a cache file), recorded as extracted children. The front cover, else the first picture, becomes
/// the video's cover unless one is already chosen.
/// </summary>
public sealed class ExtractPicturesTask(MetadataGroup job) : TrackedTask(TaskKind.Extract, "提取内嵌图片")
{
    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Disk(job.FilePath), ResourcePools.Ffprobe];

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var parent = job.Sha256 ?? throw new InvalidOperationException("No hash");
        job.Store.Files.RemoveDerivations(parent, DerivationKind.Extract);  // re-extracting replaces earlier links
        var pictures = job.Probe?.Covers ?? [];
        string? cover = null;
        var front = false;
        for (var i = 0; i < pictures.Count; i++)
        {
            progress.Report((double)i / pictures.Count, $"{i + 1} / {pictures.Count}");
            var picture = pictures[i];
            var image = await ExtractAsync(picture.StreamIndex, cancellationToken);
            if (cover == null || IsFront(picture) && !front)
            {
                cover = image;
                front = IsFront(picture);
            }
        }
        if (cover != null)
            job.Store.MediaInfo.SetDefaultCover(parent, cover);
        progress.Report(1, $"{pictures.Count} 张");
    }

    private static bool IsFront(CoverInfo picture) =>
        picture.Title is { } t && (t.Contains("front", StringComparison.OrdinalIgnoreCase) ||
                                   t.StartsWith("cover.", StringComparison.OrdinalIgnoreCase));

    /// <summary>Extracts one picture into the cache and records it as a child file; returns its hash.</summary>
    private async Task<string> ExtractAsync(int streamIndex, CancellationToken cancellationToken)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dmc-{Guid.NewGuid():N}.bin");
        try
        {
            await Ffmpeg.ExtractPictureAsync(job.FilePath, streamIndex, temp, cancellationToken);
            var bytes = await File.ReadAllBytesAsync(temp, cancellationToken);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var mime = MimeType.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, MimeType.HeadLength)), temp);
            var target = ImageCache.PathFor(sha256, mime);
            if (!File.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(temp, target);
            }
            job.Store.Files.Upsert(new FileRecord(sha256, bytes.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(target)), mime),
                imported: false);
            job.Store.Files.AddDerivation(job.Sha256!, sha256, DerivationKind.Extract);

            var probe = await Ffprobe.ProbeAsync(target, cancellationToken);
            if (probe?.Image is { } info)
            {
                var frames = await Ffprobe.CountFramesAsync(target, info.StreamIndex, cancellationToken);
                job.Store.MediaInfo.Replace(sha256, probe with { Image = info with { FrameCount = frames } });
            }
            else
                Log.Warning("Extract", $"Stream {streamIndex} of {job.FilePath} is not a readable image");
            return sha256;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
