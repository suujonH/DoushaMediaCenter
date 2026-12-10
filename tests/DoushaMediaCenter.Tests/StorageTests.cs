using System.Security.Cryptography;
using System.Text.Json;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dmc-tests", Guid.NewGuid().ToString("N"));

    public StorageTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Archive_layout_uses_hash_prefix_and_lowercase_extension()
    {
        var sha = "ab" + new string('c', 62);
        Assert.Equal($"ab/{sha}.mkv", Archive.RelativePath(sha, "Movie.MKV"));
        Assert.Equal(Path.Combine(@"\\nas\MediaArchive", "ab", sha + ".mkv"), Archive.FullPath(@"\\nas\MediaArchive", sha, "Movie.MKV"));
    }

    [Fact]
    public void Only_files_inside_the_working_directory_count_as_app_owned()
    {
        Assert.True(Archive.IsInside(@"C:\App\work\a.mkv", @"C:\App\work"));
        Assert.True(Archive.IsInside(@"c:\app\WORK\sub\a.mkv", @"C:\App\work\"));
        Assert.False(Archive.IsInside(@"C:\App\work-other\a.mkv", @"C:\App\work"));
        Assert.False(Archive.IsInside(@"D:\Videos\a.mkv", @"C:\App\work"));
        Assert.False(Archive.IsInside(@"C:\App\work\..\a.mkv", @"C:\App\work"));
    }

    [Fact]
    public async Task Verified_copy_writes_part_then_renames_and_rejects_wrong_hash()
    {
        var source = Path.Combine(_dir, "src.bin");
        var data = RandomNumberGenerator.GetBytes(3 << 20);
        await File.WriteAllBytesAsync(source, data);
        var sha = Convert.ToHexStringLower(SHA256.HashData(data));
        var target = Path.Combine(_dir, "nas", sha[..2], sha + ".bin");

        await Archive.CopyVerifiedAsync(source, target, sha, (_, _, _) => { }, CancellationToken.None);
        Assert.Equal(data, await File.ReadAllBytesAsync(target));
        Assert.False(File.Exists(target + ".part"));

        var wrong = Path.Combine(_dir, "nas", "wrong.bin");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Archive.CopyVerifiedAsync(source, wrong, new string('0', 64), (_, _, _) => { }, CancellationToken.None));
        Assert.False(File.Exists(wrong));
        Assert.False(File.Exists(wrong + ".part"));
    }

    [Fact]
    public void Secrets_are_stored_dpapi_protected()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var settings = new PipelineSettings();
        settings.Storage.Distribution.SecretAccessKey = "super-secret-key";
        settings.Publish.Token = "backend-token";
        settings.Normalize();
        var json = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("super-secret-key", json);
        Assert.DoesNotContain("backend-token", json);
        Assert.DoesNotContain(settings.Dispatch.JoinSecret!, json);
        Assert.Contains("dpapi:", json);

        var back = JsonSerializer.Deserialize<PipelineSettings>(json)!;
        Assert.Equal("super-secret-key", back.Storage.Distribution.SecretAccessKey);
        Assert.Equal("backend-token", back.Publish.Token);
        Assert.Equal(settings.Dispatch.JoinSecret, back.Dispatch.JoinSecret);
    }
}
