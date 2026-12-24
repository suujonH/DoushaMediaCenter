using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DoushaMediaCenter.Sync;

// Wire DTOs for the remote sync protocol (JSON, camelCase on the wire).

public sealed record LeaseRequest(string CenterId, string? Token);

public sealed record LeaseResponse(string Token, long ExpiresAt, long AppliedSeq, int SchemaVersion);

public sealed record LeaseConflict(string Holder, long ExpiresAt);

/// <summary>One row change; Op is "U" (upsert, Row set) or "D" (delete, Row null).</summary>
public sealed record SyncChange(string Table, JsonArray Key, string Op, JsonObject? Row);

public sealed record PushRequest(string Token, long BaseSeq, long UpToSeq, IReadOnlyList<SyncChange> Changes);

public sealed record PushResponse(long AppliedSeq);

public sealed record SnapshotRequest(string Token, int Part, bool Last, long UpToSeq, Dictionary<string, List<JsonObject>> Tables);

public sealed record RemoteChange(long Seq, string Table, JsonArray Key, string Op, JsonObject? Row);

public sealed record RemoteChangesResponse(IReadOnlyList<RemoteChange> Changes, long LastSeq);

public sealed record AckRequest(string Token, long Seq);

/// <summary>One storage as the backend gets it; the keys are set only for storages the backend signs itself.</summary>
public sealed record ConfigStorage(string Id, string Kind, string? Bucket, string? Endpoint, string? Region, bool UseHttp, bool ForcePathStyle,
    string AccessMode, string Delivery, int? HmacTtlSeconds, string? CacheControl, bool IsDefaultStreaming,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccessKeyId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecretAccessKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionToken = null)
{
    public override string ToString() => $"ConfigStorage {Id}"; // never the keys
}

/// <summary>The Cloudflare Worker that serves the Worker storages, and its admin secret.</summary>
public sealed record ConfigWorker(string Url, string Secret)
{
    public override string ToString() => $"ConfigWorker {Url}";
}

public sealed record ConfigLibrary(string Id, string? ImageStorageId);

public sealed record SyncConfig(IReadOnlyList<ConfigStorage> Storages, ConfigWorker? Worker, IReadOnlyList<ConfigLibrary> Libraries);

/// <summary><see cref="Workers"/> (transcode nodes) is always empty: the backend ignores it.</summary>
public sealed record ConfigRequest(string Token, IReadOnlyList<ConfigStorage> Storages, IReadOnlyList<string> Workers,
    ConfigWorker? Worker, IReadOnlyList<ConfigLibrary> Libraries);

/// <summary>A transcode result a worker handed to the backend while this MediaCenter was unreachable.</summary>
public sealed record JobReport(string JobId, string Prefix, string WorkerId, string Kind, JsonObject? Manifest, string? Error, string? Log)
{
    public const string Table = "JobReport";

    public static JobReport? From(RemoteChange change)
    {
        if (change.Table != Table || change.Row is not { } row || change.Key.Count != 2)
            return null;
        try
        {
            var jobId = change.Key[0]?.GetValue<string>();
            var prefix = change.Key[1]?.GetValue<string>();
            var workerId = row["workerId"]?.GetValue<string>();
            var kind = row["kind"]?.GetValue<string>();
            if (jobId is null || prefix is null || workerId is null || kind is null)
                return null;
            var manifest = row["manifest"] switch
            {
                JsonObject o => o,
                JsonValue v when v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s) => JsonNode.Parse(s) as JsonObject,
                _ => null,
            };
            return new JobReport(jobId, prefix, workerId, kind, manifest,
                row["error"]?.GetValue<string>(), row["log"]?.GetValue<string>());
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>Uploads the pictures referenced by synced rows before they are pushed.</summary>
public interface ISyncImages
{
    Task EnsureForChangesAsync(IReadOnlyList<SyncChange> changes, CancellationToken ct);
    Task EnsureForRowsAsync(string table, IReadOnlyList<JsonObject> rows, CancellationToken ct);
    Task EnsureAllAsync(CancellationToken ct);
}

/// <summary>
/// Synced tables, keys and columns. Must match the ChangeLog triggers in the resource.db template.
/// Key order equals the json_array order used for ChangeLog.RowKey. Columns include the key columns.
/// </summary>
public static class SyncSchema
{
    /// <summary>同步表结构版本；只在同步表的列或键变化时提升，与 resource.db 的 user_version 无关。必须等于后端 <c>SYNC_SCHEMA_VERSION</c>。</summary>
    public const int Version = 15;

    public static readonly IReadOnlyDictionary<string, (string[] Key, string[] Columns)> Tables =
        new Dictionary<string, (string[] Key, string[] Columns)>
        {
            // Local-only columns (LocalPath, Imported, ArchiveStorageId, ArchivePath) are deliberately absent.
            ["File"] = (["Sha256"],
                ["Sha256", "Uid", "Size", "LastModified", "Mime", "OutputId"]),
            ["MediaInfo"] = (["Sha256"],
                ["Sha256", "Container", "Duration", "Codec", "Profile", "PixelFormat", "Width", "Height",
                 "FrameRateNum", "FrameRateDen", "IsVariableFrameRate", "Interlaced", "ColorTransfer",
                 "BitRate", "Rotation", "Language", "Cover", "DataStreams", "Tags"]),
            ["AudioInfo"] = (["Sha256", "TrackIndex"],
                ["Sha256", "TrackIndex", "Codec", "Profile", "SampleRate", "Channels", "ChannelLayout",
                 "BitRate", "Duration", "IsDefault", "IsForced", "Language", "Tags"]),
            ["SubtitleInfo"] = (["Sha256", "TrackIndex"],
                ["Sha256", "TrackIndex", "Format", "IsDefault", "IsForced", "IsHearingImpaired",
                 "Language", "Fonts", "Tags"]),
            ["ImageInfo"] = (["Sha256"],
                ["Sha256", "Format", "Width", "Height", "BitDepth", "HasAlpha", "FrameCount",
                 "Orientation", "ColorSpace", "Tags"]),
            ["Chapter"] = (["Sha256", "ChapterIndex"],
                ["Sha256", "ChapterIndex", "Start", "Cover", "Tags"]),
            ["MediaEdit"] = (["Sha256", "Stream", "TrackIndex", "Field"],
                ["Sha256", "Stream", "TrackIndex", "Field", "Value"]),
            ["Library"] = (["Id"],
                ["Id", "Name", "Category", "SortOrder"]),
            ["Item"] = (["Id"],
                ["Id", "LibraryId", "ParentId", "Kind", "Name", "SortName", "SortOrder", "Overview", "Year",
                 "PremiereDate", "OfficialRating", "CommunityRating", "Genres", "Studios", "People",
                 "ProviderIds", "DateCreated", "DateModified", "Number", "StreamingStorageId"]),
            ["ItemFile"] = (["ItemId", "Role"],
                ["ItemId", "Role", "Sha256"]),
            ["ItemImage"] = (["ItemId", "Type", "Ordinal"],
                ["ItemId", "Type", "Ordinal", "Sha256", "Side"]),
            ["LibraryImage"] = (["LibraryId", "Type", "Ordinal"],
                ["LibraryId", "Type", "Ordinal", "Sha256"]),
            ["TranscodeOutput"] = (["Id"],
                ["Id", "Sha256", "JobId", "StorageId", "Prefix", "Manifest", "CompletedAt", "Retired"]),
        };
}
