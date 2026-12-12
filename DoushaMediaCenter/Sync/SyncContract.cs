using System.Text.Json.Nodes;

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

/// <summary>
/// Synced tables, keys and columns. Must match the ChangeLog triggers in the resource.db template.
/// Key order equals the json_array order used for ChangeLog.RowKey. Columns include the key columns.
/// </summary>
public static class SyncSchema
{
    public const int Version = 14;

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
                ["ItemId", "Type", "Ordinal", "Sha256"]),
            ["TranscodeOutput"] = (["Id"],
                ["Id", "Sha256", "JobId", "StorageId", "Prefix", "Manifest", "CompletedAt", "Retired"]),
        };
}
