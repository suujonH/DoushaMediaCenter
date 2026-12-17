using System.Runtime.Versioning;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Storages;

/// <summary>
/// Where files are uploaded to: a media's own streaming storage first, else its library's, else the default one. What is in
/// 未分类 or in no library is not uploaded.
/// </summary>
[SupportedOSPlatform("windows")]
public static class StreamingTarget
{
    public const string Missing = "未设置流媒体位置（媒体库 › 属性）";

    /// <summary>Not a failure: the file's uploads start once it is in a library.</summary>
    public const string Waiting = "待归入媒体库";

    /// <summary>The storage for this file's stream, or null when it is in no library or there is none to use.</summary>
    public static StorageRecord? Resolve(StorageStore storages, LibraryStore library, string sha256)
    {
        if (!library.IsFiled(sha256))
            return null;
        if (library.StreamingStorageFor(sha256) is { } own && storages.Get(own) is { CanStream: true } preferred)
            return preferred;
        return ForLibrary(storages, library.LibraryOf(sha256), l => l.Streaming);
    }

    /// <summary>
    /// The library's storage for one kind of file. One that is set but cannot be used is not replaced by another: null.
    /// A library without a setting (or whose storage was deleted) uses the default.
    /// </summary>
    public static StorageRecord? ForLibrary(StorageStore storages, LibraryRecord? library, Func<LibraryLocations, string?> kind)
    {
        var storage = (library == null ? null : Find(storages, kind(library.Locations))) ?? Find(storages, kind(storages.Defaults()));
        return storage is { CanStream: true } ? storage : null;
    }

    private static StorageRecord? Find(StorageStore storages, string? id) => id == null ? null : storages.Get(id);

    /// <summary>
    /// Gives the defaults that are not set (or whose storage was deleted) their first value: the only usable storage, if
    /// there is exactly one. True if anything changed and must be saved.
    /// </summary>
    public static bool FillDefaults(StorageStore storages, StorageSettings settings)
    {
        var list = storages.List();
        var usable = list.Where(s => s.CanStream).Take(2).ToList();
        string? Fill(string? id) => id != null && list.Any(s => s.Id == id) ? id : usable.Count == 1 ? usable[0].Id : null;
        var now = settings.DefaultLocations;
        var filled = new LibraryLocations(Fill(now.Streaming), storages.ImageStorage?.Id, Fill(now.Audio), Fill(now.Subtitle));
        if (filled == now)
            return false;
        settings.DefaultLocations = filled;
        return true;
    }
}
