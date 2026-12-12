using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public class DeleteOriginalTests
{
    private static async Task<(bool OriginalExists, bool ArchiveExists, string State)> RunAsync()
    {
        using var db = new TestDatabase();
        var original = Path.Combine(db.Directory, "drop", "片段.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        var bytes = RandomNumberGenerator.GetBytes(64 * 1024);
        await File.WriteAllBytesAsync(original, bytes);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        db.Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, $size, 0, 'video/mp2t', 1)",
            ("$sha", sha), ("$size", bytes.Length));
        var store = new TranscodeStore(db.Database);
        store.Add("job", sha, "片段.ts", original, "p", "{}", JobState.Pending);

        var storages = new TestStorages(db);
        var record = storages.AddLocalArchive();
        var key = "未分类/uid.ts";
        var job = store.Get("job")!;
        store.SetStage("job", new StageRecord(JobStage.Archive, StageState.Running, 0));
        var archive = new ArchiveTask(store, new FileStore(db.Database), job, storages.Create(record), record, key, original, () => { });
        await archive.ExecuteAsync(new TaskProgress(archive), CancellationToken.None);

        var archivePath = Path.Combine(storages.ArchiveRoot, "未分类", "uid.ts");
        Assert.Equal(sha, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(archivePath))));
        Assert.Equal(new FileArchive(record.Id, key), new FileStore(db.Database).GetArchive(sha));
        return (File.Exists(original), File.Exists(archivePath), store.Get("job")!.Stage(JobStage.Archive).State.ToString());
    }

    [Fact]
    public async Task OriginalIsNeverDeleted()
    {
        var (original, archive, state) = await RunAsync();
        Assert.True(original);
        Assert.True(archive);
        Assert.Equal(nameof(StageState.Done), state);
    }
}
