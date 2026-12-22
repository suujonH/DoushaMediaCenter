using DoushaMediaCenter.Data;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Tests;

/// <summary>ArchiveNaming: the archive-relative path of a file computed from the library tree only.</summary>
public sealed class ArchiveNamingTests
{
    private const string Lib = "lib";

    private static ItemRecord Item(ItemKind kind, string name, int? year = null, int? number = null, string library = Lib) =>
        ItemRecord.New(library, null, kind, name) with { Year = year, Number = number };

    private static string Path(ItemRecord video, int position, params ItemRecord[] ancestors) =>
        ArchiveNaming.RelativePath("uid1", ".MKV", [video, .. ancestors], position);

    [Fact]
    public void Rule_1_no_item_or_an_item_in_the_unsorted_library_is_filed_under_its_uid()
    {
        Assert.Equal("未分类/uid1.mkv", ArchiveNaming.RelativePath("uid1", ".MKV", [], 1));
        Assert.Equal("未分类/uid1.mkv", Path(Item(ItemKind.Video, "任意", library: LibraryStore.UnsortedId), 5));
    }

    [Fact]
    public void Rule_2_a_video_at_the_top_of_a_library_is_a_single_film()
    {
        Assert.Equal("黑客帝国 (1999)/黑客帝国 (1999).mkv", Path(Item(ItemKind.Video, "黑客帝国", 1999), 1));
        Assert.Equal("无年份/无年份.mkv", Path(Item(ItemKind.Video, "无年份"), 4));
    }

    [Fact]
    public void A_work_number_names_folder_and_file()
    {
        var (media, a, b) = (Item(ItemKind.Collection, "很长的标题", 2024), Item(ItemKind.Video, "e"), Item(ItemKind.Video, "f"));
        string Of(ItemRecord video, int count, ItemRecord parent, params (ItemRecord Item, string Number)[] numbers) =>
            ArchiveNaming.RelativePath("u", ".mp4", [video, parent], 1, count, numbers.ToDictionary(n => n.Item.Id, n => n.Number));
        Assert.Equal("ABC-123/ABC-123.mp4", Of(a, 1, media, (media, "ABC-123"), (a, "ABC-123")));
        Assert.Equal("ABC-123/ABC-123.mp4", Of(a, 1, media, (a, "ABC-123")));
        Assert.Equal("ABC-123/ABC-123 - 01.mp4", Of(a, 2, media, (media, "ABC-123"), (a, "ABC-123")));
        Assert.Equal("很长的标题 (2024)/ABC-123.mp4", Of(a, 2, media, (a, "ABC-123"), (b, "ABC-124")));
        Assert.Equal("FC2/ABC-123.mp4", Of(a, 1, media with { ArchiveFolder = "FC2" }, (media, "ABC-123")));
        Assert.Equal("很长的标题 (2024)/很长的标题 (2024).mp4", Of(a, 1, media, (b, "ABC-124")));
        Assert.Equal("ABC-123/ABC-123.mp4", ArchiveNaming.RelativePath("u", ".mp4", [a], 1, 1, new Dictionary<string, string> { [a.Id] = "ABC-123" }));
        Assert.Equal("ABC-123", ArchiveNaming.FolderOf(media, a, new Dictionary<string, string> { [a.Id] = "ABC-123" }));
        var unsorted = Item(ItemKind.Video, "x", library: LibraryStore.UnsortedId);
        Assert.Equal("未分类/u.mp4", ArchiveNaming.RelativePath("u", ".mp4", [unsorted], 1, 1, new Dictionary<string, string> { [unsorted.Id] = "ABC-123" }));
    }

    [Fact]
    public void Rule_3_and_4_a_video_directly_in_a_media_is_numbered()
    {
        var media = Item(ItemKind.Collection, "三部曲", 2001);
        Assert.Equal("三部曲 (2001)/三部曲 (2001) - 03.mkv", Path(Item(ItemKind.Video, "第三部"), 3, media));
        Assert.Equal("三部曲 (2001)/三部曲 (2001) - 12.mkv", Path(Item(ItemKind.Video, "x"), 12, media));
    }

    [Fact]
    public void Rule_5_a_group_with_a_season_number_becomes_a_season_folder()
    {
        var media = Item(ItemKind.Collection, "绝命毒师", 2008);
        var season = Item(ItemKind.Session, "第一季", number: 1);
        Assert.Equal("绝命毒师 (2008)/Season 01/绝命毒师 (2008) - S01E03.mkv", Path(Item(ItemKind.Video, "e"), 3, season, media));

        // The number is parsed from the name when it is not set.
        Assert.Equal("绝命毒师 (2008)/Season 02/绝命毒师 (2008) - S02E01.mkv",
            Path(Item(ItemKind.Video, "e"), 1, Item(ItemKind.Session, "第 2 季"), media));
    }

    [Fact]
    public void Rule_5_a_group_without_a_season_number_keeps_its_own_folder()
    {
        var media = Item(ItemKind.Collection, "纪录片");
        var group = Item(ItemKind.Session, "特别篇");
        Assert.Equal("纪录片/特别篇/纪录片 - 特别篇 - 02.mkv", Path(Item(ItemKind.Video, "e"), 2, group, media));
    }

    [Fact]
    public void Rule_6_a_group_without_a_media_stands_in_for_the_media()
    {
        var group = Item(ItemKind.Session, "合辑", 2020);
        Assert.Equal("合辑 (2020)/合辑 (2020) - 07.mkv", Path(Item(ItemKind.Video, "e"), 7, group));
    }

    [Fact]
    public void The_topmost_collection_is_the_media_and_the_nearest_session_the_group()
    {
        var outer = Item(ItemKind.Collection, "系列");
        var inner = Item(ItemKind.Collection, "子系列");
        var season = Item(ItemKind.Session, "Season 3");
        Assert.Equal("系列/Season 03/系列 - S03E01.mkv", Path(Item(ItemKind.Video, "e"), 1, season, inner, outer));
    }

    [Fact]
    public void A_media_holding_one_video_directly_is_a_movie()
    {
        var media = Item(ItemKind.Collection, "封神", 2023);
        Assert.Equal("封神 (2023)/封神 (2023).mkv", ArchiveNaming.RelativePath("u", ".mkv", [Item(ItemKind.Video, "e"), media], 1, videoCount: 1));
        Assert.Equal("封神 (2023)/封神 (2023) - 02.mkv", ArchiveNaming.RelativePath("u", ".mkv", [Item(ItemKind.Video, "e"), media], 2, videoCount: 2));
    }

    [Fact]
    public void Every_segment_is_sanitized_and_the_extension_lowercased()
    {
        var media = Item(ItemKind.Collection, "A/B: C?");
        Assert.Equal("A_B_ C_/A_B_ C_ - 01.mp4", ArchiveNaming.RelativePath("u", "MP4", [Item(ItemKind.Video, "e"), media], 1));
        Assert.Equal("未分类/u", ArchiveNaming.RelativePath("u", "", [], 1));
    }

    [Theory]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("a\tb\nc", "a_b_c")]
    [InlineData("  many   spaces \t here ", "many spaces _ here")]
    [InlineData("name...", "name")]
    [InlineData("name. . ", "name")]
    [InlineData("...", "_")]
    [InlineData("   ", "_")]
    [InlineData("", "_")]
    [InlineData("正常 名字 (2001)", "正常 名字 (2001)")]
    public void Sanitize_replaces_forbidden_characters_collapses_spaces_and_trims_dots(string input, string expected) =>
        Assert.Equal(expected, ArchiveNaming.Sanitize(input));

    [Fact]
    public void Sanitize_limits_the_length_to_100_and_trims_a_dot_left_at_the_end()
    {
        Assert.Equal(new string('x', 100), ArchiveNaming.Sanitize(new string('x', 150)));
        Assert.Equal(new string('x', 99), ArchiveNaming.Sanitize(new string('x', 99) + "." + new string('y', 20)));
    }

    [Theory]
    [InlineData("第2季", 2)]
    [InlineData("第 12 季", 12)]
    [InlineData("Season 2", 2)]
    [InlineData("season3", 3)]
    [InlineData("S4", 4)]
    [InlineData("s05", 5)]
    [InlineData("特别篇", null)]
    [InlineData("Specials", null)]
    public void SeasonOf_parses_chinese_english_and_short_forms(string name, int? expected) =>
        Assert.Equal(expected, ArchiveNaming.SeasonOf(Item(ItemKind.Session, name)));

    [Fact]
    public void SeasonOf_prefers_the_stored_number_over_the_name() =>
        Assert.Equal(7, ArchiveNaming.SeasonOf(Item(ItemKind.Session, "第 2 季", number: 7)));
}
