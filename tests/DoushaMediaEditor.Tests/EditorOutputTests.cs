namespace DoushaMediaEditor.Tests;

public sealed class EditorOutputTests
{
    private static void Touch(string path, string text = "x") => File.WriteAllText(path, text);

    [Fact]
    public void NextFree_without_conflict_uses_the_plain_name()
    {
        using var t = new TempDirectory();
        var src = Path.Combine(t.Directory, "a.mp4");
        Assert.Equal(Path.Combine(t.Directory, "a.cut.mkv"), EditorOutput.NextFree(src, "cut", ".mkv"));
    }

    [Fact]
    public void NextFree_numbers_past_existing_files()
    {
        using var t = new TempDirectory();
        var src = Path.Combine(t.Directory, "a.mp4");
        Touch(Path.Combine(t.Directory, "a.cut.mkv"));
        Assert.Equal(Path.Combine(t.Directory, "a.cut (2).mkv"), EditorOutput.NextFree(src, "cut", ".mkv"));
        Touch(Path.Combine(t.Directory, "a.cut (2).mkv"));
        Assert.Equal(Path.Combine(t.Directory, "a.cut (3).mkv"), EditorOutput.NextFree(src, "cut", ".mkv"));
    }

    [Fact]
    public void NextFree_skips_names_with_a_part_file()
    {
        using var t = new TempDirectory();
        var src = Path.Combine(t.Directory, "a.mp4");
        Touch(Path.Combine(t.Directory, "a.cut.mkv.part"));
        Assert.Equal(Path.Combine(t.Directory, "a.cut (2).mkv"), EditorOutput.NextFree(src, "cut", ".mkv"));
    }

    [Fact]
    public void NextFree_normalizes_the_extension()
    {
        using var t = new TempDirectory();
        var src = Path.Combine(t.Directory, "a.mp4");
        Assert.Equal(EditorOutput.NextFree(src, "cut", ".mkv"), EditorOutput.NextFree(src, "cut", "mkv"));
        Assert.EndsWith("a.cut.mkv", EditorOutput.NextFree(src, "cut", ""));
        Assert.Equal(".mkv", EditorOutput.NormalizeExtension(null));
    }

    [Fact]
    public void NextFree_returns_a_full_path_for_a_relative_source()
    {
        var result = EditorOutput.NextFree("rel-nonexistent-dir-test.mp4", "cut", ".mkv");
        Assert.True(Path.IsPathRooted(result));
    }

    [Fact]
    public async Task SaveCopy_copies_all_bytes_and_leaves_no_part()
    {
        using var t = new TempDirectory();
        var from = Path.Combine(t.Directory, "tmp.mkv");
        var to = Path.Combine(t.Directory, "out.mkv");
        var original = Path.Combine(t.Directory, "orig.mp4");
        var bytes = new byte[3 * 1024 * 1024 + 17];
        new Random(1).NextBytes(bytes);
        File.WriteAllBytes(from, bytes);
        double last = -1;
        var progress = new SyncProgress(p => last = p);
        await EditorOutput.SaveCopyAsync(from, to, original, false, progress, CancellationToken.None);
        Assert.Equal(bytes, File.ReadAllBytes(to));
        Assert.False(File.Exists(to + ".part"));
        Assert.Equal(1, last);
    }

    [Fact]
    public async Task SaveCopy_refuses_the_original_even_with_different_case()
    {
        using var t = new TempDirectory();
        var from = Path.Combine(t.Directory, "tmp.mkv");
        var original = Path.Combine(t.Directory, "orig.mkv");
        Touch(from, "new");
        Touch(original, "old");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EditorOutput.SaveCopyAsync(from, Path.Combine(t.Directory, "ORIG.mkv"), original, true, null, CancellationToken.None));
        Assert.Equal("old", File.ReadAllText(original));
    }

    [Fact]
    public async Task SaveCopy_without_overwrite_keeps_an_existing_target()
    {
        using var t = new TempDirectory();
        var from = Path.Combine(t.Directory, "tmp.mkv");
        var to = Path.Combine(t.Directory, "out.mkv");
        Touch(from, "new");
        Touch(to, "old");
        await Assert.ThrowsAsync<IOException>(() =>
            EditorOutput.SaveCopyAsync(from, to, Path.Combine(t.Directory, "orig.mp4"), false, null, CancellationToken.None));
        Assert.Equal("old", File.ReadAllText(to));
        Assert.False(File.Exists(to + ".part"));
    }

    [Fact]
    public async Task SaveCopy_with_overwrite_replaces_the_target()
    {
        using var t = new TempDirectory();
        var from = Path.Combine(t.Directory, "tmp.mkv");
        var to = Path.Combine(t.Directory, "out.mkv");
        Touch(from, "new");
        Touch(to, "old");
        await EditorOutput.SaveCopyAsync(from, to, Path.Combine(t.Directory, "orig.mp4"), true, null, CancellationToken.None);
        Assert.Equal("new", File.ReadAllText(to));
    }

    [Fact]
    public async Task SaveCopy_cancelled_leaves_nothing()
    {
        using var t = new TempDirectory();
        var from = Path.Combine(t.Directory, "tmp.mkv");
        var to = Path.Combine(t.Directory, "out.mkv");
        Touch(from, "new");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EditorOutput.SaveCopyAsync(from, to, Path.Combine(t.Directory, "orig.mp4"), false, null, cts.Token));
        Assert.False(File.Exists(to + ".part"));
        Assert.False(File.Exists(to));
    }

    [Fact]
    public void SamePath_handles_null_and_case()
    {
        Assert.False(EditorOutput.SamePath(null, "a"));
        Assert.False(EditorOutput.SamePath("a", null));
        Assert.True(EditorOutput.SamePath(@"C:\Dir\A.mkv", @"c:\dir\a.MKV"));
    }

    [Fact]
    public void SessionKey_is_stable_short_hex_and_tracks_the_file()
    {
        using var t = new TempDirectory();
        var path = Path.Combine(t.Directory, "v.mp4");
        Touch(path, "abc");
        var key = EditorPaths.SessionKey(path);
        Assert.Equal(key, EditorPaths.SessionKey(path));
        Assert.Matches("^[0-9a-f]{16}$", key);
        File.AppendAllText(path, "d");
        Assert.NotEqual(key, EditorPaths.SessionKey(path));
        Assert.Matches("^[0-9a-f]{16}$", EditorPaths.SessionKey(Path.Combine(t.Directory, "missing.mp4")));
    }

    /// <summary>Progress that reports inline, so the last value is visible right after the await.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
