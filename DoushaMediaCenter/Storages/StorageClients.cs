using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Storages;

public static class StorageClients
{
    // R2 gets its own branch in phase 5; for now it is handled like S3.
    public static IStorageClient Create(StorageRecord record) =>
        record.Kind == StorageKind.Local
            ? new LocalFolderStorage(record.Path ?? throw new InvalidOperationException("未设置目录"))
            : new S3Storage(record);
}
