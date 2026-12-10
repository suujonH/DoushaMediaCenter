using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// The transcode list: adds files with a preset (plan inferred from their recorded media info), and drives the
/// local steps of a job (确认编码 = archive + upload). Workers take it from there through the dispatch server.
/// </summary>
public sealed class TranscodeService(ResourceDatabase database, JsonSettings<PipelineSettings> settings, TaskCenter tasks, FileRegistry files)
{
    private readonly MediaInfoStore _media = new(database);

    public TranscodeStore Store { get; } = new(database);

    public JsonSettings<PipelineSettings> Settings => settings;

    /// <summary>Adds each file (recording its metadata first if needed). Returns how many jobs were added.</summary>
    public async Task<int> AddFilesAsync(IEnumerable<string> paths, TranscodePreset? preset = null, bool? confirm = null)
    {
        preset ??= settings.Value.FindPreset(null);
        var confirmNow = confirm ?? settings.Value.ConfirmOnAdd;
        var added = await Task.WhenAll(paths.Select(p => AddFileAsync(p, preset, confirmNow)));
        return added.Count(id => id != null);
    }

    public async Task<string?> AddFileAsync(string path, TranscodePreset preset, bool confirm)
    {
        var sha256 = await files.EnsureRecordedAsync(path);
        if (sha256 == null)
        {
            Log.Warning("Transcode", $"Not added, not a readable video: {path}");
            return null;
        }
        try
        {
            return await Task.Run(() => AddRecorded(sha256, path, preset, confirm));
        }
        catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Error("Transcode", $"Could not add {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>Adds a recorded file; a file already in the list (not finished) is not added twice.</summary>
    public string AddRecorded(string sha256, string? path, TranscodePreset preset, bool confirm)
    {
        if (Store.FindActive(sha256) is { } existing)
        {
            Log.Info("Transcode", $"Already in the transcode list: {existing.FileName}");
            return existing.Id;
        }
        var plan = CreatePlan(sha256, preset);
        var id = Guid.CreateVersion7().ToString();
        var name = path != null ? Path.GetFileName(path) : sha256;
        Store.Add(id, sha256, name, path, preset.Name, plan, JobState.Pending);
        Log.Info("Transcode", $"Added {name} with preset {preset.Name}");
        if (confirm)
            Confirm(id);
        return id;
    }

    public string CreatePlan(string sha256, TranscodePreset preset)
    {
        var source = _media.LoadSource(sha256) ?? throw new InvalidOperationException("没有视频信息");
        return JsonSerializer.Serialize(TranscodePlanner.Plan(source, preset, settings.Value.Audio), ProtocolJson.Options);
    }

    /// <summary>Re-plans a job that no worker has taken yet with another preset.</summary>
    public void ChangePreset(string id, TranscodePreset preset)
    {
        if (Store.Get(id) is not { State: JobState.Pending or JobState.Failed or JobState.Canceled } job)
            return;
        Store.SetPlan(id, preset.Name, CreatePlan(job.Sha256, preset));
    }

    /// <summary>确认编码: archive to the NAS and upload to the distribution bucket, then queue for workers.</summary>
    public void Confirm(string id)
    {
        // Filled in by the archive/upload step.
        Store.SetState(id, JobState.Queued);
    }
}
