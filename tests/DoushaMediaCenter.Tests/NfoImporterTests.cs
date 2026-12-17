using System.Text;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Tests;

public sealed class NfoImporterTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private string Write(string relative, string text) => Write(relative, Encoding.UTF8.GetBytes(text));

    private string Write(string relative, byte[] bytes)
    {
        var path = Path.GetFullPath(Path.Combine(_db.Directory, "drop", relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Only_the_known_files_beside_and_the_series_above_are_kept()
    {
        var store = new ScrapeStore(_db.Database);
        var video = Write("剧/季/a.mkv", "x");
        var own = Write("剧/季/a.nfo", "own");
        var season = Write("剧/季/season.nfo", "season");
        var show = Write("剧/tvshow.nfo", "show");
        Write("剧/季/b.nfo", "another");
        Write("剧/movie.nfo", "not here");
        Write("剧/季/movie.nfo", new byte[NfoImporter.MaxSize + 1]);
        var sha = _db.AddVideo();

        new NfoImporter(store).Import(sha, video);
        Assert.Equal(new[] { own, season, show }.Order(), store.ListNfo(sha).Select(n => n.Path).Order());

        // Dropped again with a changed NFO; the files themselves stay as they are.
        File.WriteAllText(own, "new");
        new NfoImporter(store).Import(sha, video);
        Assert.Equal("new", store.ListNfo(sha).Single(n => n.Path == own).Content);
        Assert.Equal("new", File.ReadAllText(own));

        _db.Execute("DELETE FROM File WHERE Sha256 = $sha", ("$sha", sha));
        Assert.Empty(store.ListNfo(sha));
    }

    [Fact]
    public void Encodings_are_recognized()
    {
        const string text = "<title>黑客帝国</title>";
        var gb = CodePagesEncodingProvider.Instance.GetEncoding("gb18030")!;
        var sjis = CodePagesEncodingProvider.Instance.GetEncoding("shift_jis")!;
        Assert.Equal(text, NfoImporter.Decode(Encoding.UTF8.GetBytes(text)));
        Assert.Equal(text, NfoImporter.Decode([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)]));
        Assert.Equal(text, NfoImporter.Decode([.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(text)]));
        Assert.Equal(text, NfoImporter.Decode(Encoding.Unicode.GetBytes(text)));
        Assert.Equal(text, NfoImporter.Decode(Encoding.BigEndianUnicode.GetBytes(text)));
        Assert.Equal(text, NfoImporter.Decode(gb.GetBytes(text)));
        const string japanese = "<?xml version=\"1.0\" encoding=\"Shift_JIS\"?><title>名探偵コナン</title>";
        Assert.Equal(japanese, NfoImporter.Decode(sjis.GetBytes(japanese)));
        // Nothing it could be: still some text, never an error.
        Assert.Equal(3, NfoImporter.Decode([0x41, 0xFF, 0xFF]).Length);
        Assert.StartsWith("<?xml", NfoImporter.Decode([.. "<?xml encoding=\"nonsense\"?>"u8, 0xFF]));
    }

    [Fact]
    public async Task A_dropped_file_that_is_recorded_already_brings_its_nfo()
    {
        var store = new ScrapeStore(_db.Database);
        var video = Write("片/a.mkv", "not a video");
        Write("片/a.nfo", "text");
        var sha = _db.AddVideo();
        var info = new FileInfo(video);
        _db.Execute("UPDATE File SET Size = $size, LastModified = $at WHERE Sha256 = $sha",
            ("$size", info.Length), ("$at", new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()), ("$sha", sha));
        Assert.Equal(sha, await new FileRegistry(_db.Database, new TaskCenter()).EnsureRecordedAsync(video));
        Assert.Equal("text", Assert.Single(store.ListNfo(sha)).Content);
    }
}
