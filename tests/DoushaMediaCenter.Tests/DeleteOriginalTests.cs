using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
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

        var archiveRoot = Path.Combine(db.Directory, "nas");
        Directory.CreateDirectory(archiveRoot);
        var job = store.Get("job")!;
        store.SetStage("job", new StageRecord(JobStage.Archive, StageState.Running, 0));
        var archive = new ArchiveTask(store, job, archiveRoot, original, () => { });
        await archive.ExecuteAsync(new TaskProgress(archive), CancellationToken.None);

        Assert.Equal(sha, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(archive.ArchivePath))));
        return (File.Exists(original), File.Exists(archive.ArchivePath), store.Get("job")!.Stage(JobStage.Archive).State.ToString());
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
