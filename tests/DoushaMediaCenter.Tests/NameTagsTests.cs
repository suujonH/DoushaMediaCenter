using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Tests;

public sealed class NameTagsTests
{
    [Theory]
    [InlineData(@"D:\dl\The.Matrix.1999.1080p.BluRay.x264-GROUP.mkv", "The Matrix")]
    [InlineData(@"D:\dl\[Nekomoe kissaten] 葬送的芙莉莲 - 03 [1080p][CHS].mp4", "葬送的芙莉莲")]
    [InlineData(@"D:\dl\名探偵コナン 黒鉄の魚影.2023.WEB-DL.mkv", "名探偵コナン 黒鉄の魚影")]
    [InlineData(@"D:\dl\进击的巨人 第二季 第05集.mkv", "进击的巨人")]
    [InlineData(@"D:\dl\hhd800.com@ssis-001.mp4", "SSIS-001")]
    [InlineData(@"D:\dl\【高清】SSIS-001-C 女優名.mp4", "SSIS-001")]
    [InlineData(@"D:\dl\FC2PPV 1234567.mp4", "FC2-PPV-1234567")]
    [InlineData(@"D:\dl\300mium-123_uncut.mp4", "300MIUM-123")]
    [InlineData(@"D:\dl\Carib-050422-001.mp4", "050422-001")]
    [InlineData(@"D:\dl\1pon_071319_870.mp4", "071319_870")]
    public void The_work_comes_first(string path, string first) => Assert.Equal(first, NameTags.Of([path], @"D:\dl")[0]);

    [Fact]
    public void Names_are_split_and_release_words_left_out()
    {
        Assert.Equal(["The Matrix", "The.Matrix.1999.2160p.UHD.DDP5.1.HEVC-GRP", "The", "Matrix", "1999"],
            NameTags.Of([@"D:\dl\The.Matrix.1999.2160p.UHD.DDP5.1.HEVC-GRP.mkv"], @"D:\dl"));
        var tags = NameTags.Of([@"D:\dl\SSIS-001 三上悠亜（中文字幕）_特典.mp4"], @"D:\dl");
        Assert.Equal(["SSIS-001", "SSIS-001 三上悠亜（中文字幕）_特典", "三上悠亜", "特典"], tags);
    }

    [Fact]
    public void One_file_brings_every_folder_below_the_root()
    {
        var tags = NameTags.Of([@"D:\dl\电影\科幻\黑客帝国 (1999)\1080p\01.mkv"], @"D:\dl\");
        Assert.Contains("电影", tags);
        Assert.Contains("科幻", tags);
        Assert.Equal("黑客帝国", tags[0]);
        Assert.DoesNotContain("dl", tags);
        Assert.DoesNotContain("1080p", tags);
        Assert.DoesNotContain("01", tags);
        // No root: two folders, and never the drive or the share.
        Assert.DoesNotContain("电影", NameTags.Of([@"D:\电影\科幻\黑客帝国\a b.mkv"]));
        Assert.Equal(["片名"], NameTags.Of([@"\\nas\share\片名.mkv"]));
        Assert.Contains("片库", NameTags.Of(["/片库/片名.mkv"]));
    }

    [Fact]
    public void Several_files_rank_by_how_often_a_tag_occurs_within_two_folders()
    {
        var tags = NameTags.Of(
        [
            @"D:\dl\外\剧集\绝命毒师\Season 1\S01E01 试播集.mkv",
            @"D:\dl\外\剧集\绝命毒师\Season 1\S01E02 猫在袋子里.mkv",
            @"D:\dl\外\剧集\绝命毒师\Season 1\S01E03.mkv",
        ], @"D:\dl");
        Assert.Equal("绝命毒师", tags[0]);
        Assert.Contains("试播集", tags);
        Assert.DoesNotContain("剧集", tags);
        Assert.DoesNotContain("Season 1", tags);
        Assert.DoesNotContain("S01E03", tags);

        // The year is in both names, but is nobody's search word.
        tags = NameTags.Of([@"D:\dl\夜航 (2021)\Night.Voyage.2021.1080p.mkv"], @"D:\dl");
        Assert.Equal(("Night Voyage", "2021"), (tags[0], tags[^1]));

        // Equally often: from a file's own name first. Spelling differences are one tag.
        tags = NameTags.Of([@"D:\dl\合集\SSIS-001.mp4", @"D:\dl\合集\ssis-001-cd2.mp4"], @"D:\dl");
        Assert.Equal(["SSIS-001", "合集"], tags.Take(2));
    }

    [Fact]
    public void A_name_of_nothing_but_a_number_is_still_offered_when_there_is_nothing_else()
    {
        Assert.Equal(["01"], NameTags.Of([@"D:\01.mp4"]));
        Assert.Empty(NameTags.Of([]));
    }
}
