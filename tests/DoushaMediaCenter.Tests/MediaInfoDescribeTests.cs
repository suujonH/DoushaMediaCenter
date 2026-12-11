using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Tests;

public class MediaInfoDescribeTests
{
    [Fact]
    public void DescribesRecordedInfoWithoutTheFile()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        db.Execute("UPDATE MediaInfo SET Interlaced = 1, Tags = '{\"title\":\"测试\"}' WHERE Sha256 = $sha", ("$sha", sha));

        var entries = new MediaInfoStore(db.Database).Describe(sha).ToDictionary(e => e.Name, e => e.Value);

        Assert.Equal("1920×1080", entries["分辨率"]);
        Assert.Equal("0:01:00", entries["时长"]);
        Assert.Equal("23.976 fps", entries["帧率"]);
        Assert.Equal("隔行", entries["扫描"]);
        Assert.Equal("测试", entries["title"]);
        Assert.Contains("stereo", entries["音轨 1"]);
        Assert.False(entries.ContainsKey("HDR"));
    }

    [Fact]
    public void UnknownFileHasNoRows()
    {
        using var db = new TestDatabase();
        Assert.Empty(new MediaInfoStore(db.Database).Describe("00"));
    }
}
