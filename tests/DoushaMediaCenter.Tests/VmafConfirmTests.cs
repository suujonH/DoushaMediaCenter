using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Transcode.Adopt;

namespace DoushaMediaCenter.Tests;

/// <summary>VMAF of finished outputs: the OutputVmaf rows and 确认 VMAF (VmafConfirmTask) with a fake object storage.</summary>
public sealed class VmafConfirmTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly TaskCenter _tasks = new();
    private readonly TranscodeService _service;
    private readonly string _streaming;
    private readonly string _work;

    public VmafConfirmTests()
    {
        var settings = new JsonSettings<PipelineSettings>($"vmaf-test-{Guid.NewGuid():N}.json");
        _work = settings.Value.Storage.WorkingDirectory = Path.Combine(_db.Directory, "work");
        _storages = new TestStorages(_db);
        _streaming = _storages.AddStreaming().Id;
        _service = new TranscodeService(_db.Database, settings, _tasks, new FileRegistry(_db.Database, _tasks), _storages.Store)
        {
            StorageFactory = _storages.Create,
        };
    }

    public void Dispose() => _db.Dispose();

    /// <summary>A job whose Worker finished: its output is the file's current one.</summary>
    private string AddFinished(string sha, string outputId, params string[] videoIds)
    {
        var job = Guid.NewGuid().ToString();
        var plan = JsonSerializer.Serialize(new TranscodePlan(4, "ultrafast", [], [], [], false, false), ProtocolJson.Options);
        _service.Store.Add(job, sha, "clip.mkv", null, "p", plan, JobState.Completed);
        var manifest = JsonSerializer.Serialize(new PackageManifest
        {
            JobId = job,
            SourceSha256 = sha,
            Video = videoIds.Select(id => new PackageVideo
            {
                Id = id, Codec = "h264", Key = $"media/{outputId}/video/{id}.mp4", PlaylistKey = "", Codecs = "",
            }).ToList(),
        }, ProtocolJson.Options);
        _db.Execute("INSERT INTO TranscodeOutput (Id, Sha256, JobId, StorageId, Prefix, Manifest, CompletedAt) " +
                    "VALUES ($id, $sha, $job, $storage, $prefix, $manifest, 1)",
            ("$id", outputId), ("$sha", sha), ("$job", job), ("$storage", _streaming), ("$prefix", $"media/{outputId}/"), ("$manifest", manifest));
        _db.Execute("UPDATE File SET OutputId = $id WHERE Sha256 = $sha", ("$id", outputId), ("$sha", sha));
        return job;
    }

    [Fact]
    public void A_worker_output_is_blank_until_its_vmaf_is_saved()
    {
        var job = AddFinished(_db.AddVideo(), "out-1", "1080-h264");
        Assert.Equal("out-1", _service.Store.ListVmaf()[job].OutputId);
        Assert.Empty(_service.Store.ListVmaf()[job].Vmaf);

        Assert.True(_service.Store.SaveVmaf("out-1", [new("720-h264", 80, 91, 99), new("1080-h264", 85, 95.24, 99)]));
        Assert.Equal(["1080-h264", "720-h264"], _service.Store.ListVmaf()[job].Vmaf.Select(v => v.VideoId));
        Assert.Equal("VMAF 1080p 95.2 · 720p 91.0", OutputVmaf.Describe(_service.Store.ListVmaf()[job].Vmaf));
        Assert.True(_service.Store.SaveVmaf("out-1", [new("1080-h264", 1, 2, 3)]));
        Assert.Equal("VMAF 2.0", OutputVmaf.Describe(_service.Store.ListVmaf()[job].Vmaf));
        Assert.False(_service.Store.SaveVmaf("gone", [new("1080-h264", 1, 2, 3)]));

        _db.Execute("UPDATE File SET OutputId = NULL");
        _db.Execute("DELETE FROM TranscodeOutput WHERE Id = 'out-1'");
        Assert.Empty(_service.Store.ListVmaf());
    }

    [Fact]
    public async Task Confirm_downloads_the_archive_and_the_stream_and_measures_every_rendition()
    {
        var clip = Path.Combine(_db.Directory, "clip.mkv");
        var half = Path.Combine(_db.Directory, "half.mp4");
        var full = Path.Combine(_db.Directory, "full.mp4");
        string[] h264 = ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "28"];
        if (!await FfmpegAsync(["-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=5", "-c:v", "libx264", "-preset", "ultrafast", clip]))
            return;
        Assert.True(await FfmpegAsync(["-i", clip, .. h264, "-movflags", "+frag_keyframe+empty_moov", full]));
        Assert.True(await FfmpegAsync(["-i", clip, "-vf", "scale=w=480:h=270:flags=lanczos", .. h264, half]));

        var bytes = await File.ReadAllBytesAsync(clip);
        var sha = _db.AddVideo(Convert.ToHexStringLower(SHA256.HashData(bytes)), 640, 360);
        _db.Execute("UPDATE File SET Size = $size WHERE Sha256 = $sha", ("$size", bytes.Length), ("$sha", sha));
        new FileStore(_db.Database).SetArchive(sha, _streaming, "archive/clip.mkv");
        var fake = _storages.Fake;
        fake.Seed("archive/clip.mkv", bytes);
        fake.Seed("media/out-2/video/360-h264.mp4", await File.ReadAllBytesAsync(full));
        fake.Seed("media/out-2/video/270-h264.mp4", await File.ReadAllBytesAsync(half));
        var job = AddFinished(sha, "out-2", "360-h264", "270-h264");

        var task = VmafConfirmTask.Start(_tasks, _service, job)!;
        var state = await EndOf(task);

        Assert.Contains("GetFileAsync archive/clip.mkv", fake.Calls);
        // Nothing downloaded stays behind.
        Assert.Empty(Directory.EnumerateFiles(_work, "*", SearchOption.AllDirectories));
        var vmaf = _service.Store.ListVmaf()[job].Vmaf;
        if (!await QualityProbeTests.HasGpuVmafAsync())
        {
            Assert.Empty(vmaf);
            return;
        }
        Assert.Equal(TaskState.Completed, state);
        Assert.Contains("GetFileAsync media/out-2/video/270-h264.mp4", fake.Calls);
        Assert.Equal(["360-h264", "270-h264"], vmaf.Select(v => v.VideoId));
        Assert.All(vmaf, v =>
        {
            Assert.InRange(v.Mean, 60, 100);
            Assert.InRange(v.Mean, v.Min, v.Max);
        });
    }

    [Fact]
    public async Task Confirm_leaves_the_output_blank_when_the_stream_is_gone()
    {
        var sha = _db.AddVideo();
        new FileStore(_db.Database).SetArchive(sha, _streaming, "archive/a.mkv");
        _storages.Fake.Seed("archive/a.mkv", [1]);
        var job = AddFinished(sha, "out-3", "1080-h264");
        Assert.Equal(TaskState.Failed, await EndOf(VmafConfirmTask.Start(_tasks, _service, job)!));
        Assert.Empty(_service.Store.ListVmaf()[job].Vmaf);
        Assert.Empty(Directory.EnumerateFiles(_work, "*", SearchOption.AllDirectories));
    }

    /// <summary><see cref="TrackedTask.Completion"/> needs the UI thread; the scheduler's own state does not.</summary>
    private static async Task<TaskState> EndOf(TrackedTask task)
    {
        for (var i = 0; i < 2400 && task.ScheduledState is (TaskState.Queued or TaskState.Running); i++)
            await Task.Delay(25);
        return task.ScheduledState;
    }

    private static async Task<bool> FfmpegAsync(string[] args)
    {
        try
        {
            var (exit, error) = await QualityProbe.RunToolAsync("ffmpeg.exe", ["-v", "error", "-y", .. args], null, _ => { }, CancellationToken.None);
            Assert.True(exit == 0, error);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
