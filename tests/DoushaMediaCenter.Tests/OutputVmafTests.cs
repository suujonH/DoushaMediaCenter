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

/// <summary>VMAF of finished outputs: the OutputVmaf rows.</summary>
public sealed class OutputVmafTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly TaskCenter _tasks = new();
    private readonly TranscodeService _service;
    private readonly string _streaming;
    private readonly string _work;

    public OutputVmafTests()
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
}
