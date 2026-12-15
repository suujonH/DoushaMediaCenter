using System.Runtime.Versioning;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Storages;

/// <summary>Where a file's stream goes: the media's own streaming storage first, else its library's.</summary>
[SupportedOSPlatform("windows")]
public static class StreamingTarget
{
    public const string Missing = "未设置流媒体位置（媒体库 › 属性）";

    /// <summary>The storage for this file, or null when its library has none to use. Files in no library count as 未分类.</summary>
    public static StorageRecord? Resolve(StorageStore storages, LibraryStore library, string sha256)
    {
        if (library.StreamingStorageFor(sha256) is { } own && storages.Get(own) is { CanStream: true } preferred)
            return preferred;
        return ForLibrary(storages.List(), library.LibraryOf(sha256)?.StreamingStorageId);
    }

    /// <summary>A library without a setting (or whose storage was deleted) uses the only usable storage, if there is exactly one.</summary>
    public static StorageRecord? ForLibrary(IReadOnlyList<StorageRecord> storages, string? storageId)
    {
        if (storageId != null && storages.FirstOrDefault(s => s.Id == storageId) is { } set)
            return set.CanStream ? set : null;
        return Automatic(storages);
    }

    public static StorageRecord? Automatic(IReadOnlyList<StorageRecord> storages)
    {
        var usable = storages.Where(s => s.CanStream).Take(2).ToList();
        return usable.Count == 1 ? usable[0] : null;
    }
}
