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

        var rows = new MediaInfoStore(db.Database).Describe(sha, "a.mkv");
        Assert.Equal(["文件", "视频", "音频", "额外数据"], rows.Where(e => e.IsHeader).Select(e => e.Name));
        var entries = rows.Where(e => !e.IsHeader).ToDictionary(e => e.Name, e => e.Value);

        Assert.Equal("1920×1080", entries["分辨率"]);
        Assert.Equal("0:01:00", entries["时长"]);
        Assert.Equal("23.976 fps", entries["帧率"]);
        Assert.Equal("隔行", entries["扫描"]);
        Assert.Equal("测试", entries["标题"]);
        Assert.True(rows.Single(e => e.Name == "注释").IsUnset);  // editable, shown though empty
        Assert.Equal("是", entries["　默认"]);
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
