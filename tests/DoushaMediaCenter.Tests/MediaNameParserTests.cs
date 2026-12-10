using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Tests;

public sealed class MediaNameParserTests
{
    [Theory]
    [InlineData("The.Matrix.1999.1080p.BluRay.x264-GROUP.mkv", "The Matrix", 1999, null, null, null)]
    [InlineData("Breaking.Bad.S02E05.720p.WEB-DL.mkv", "Breaking Bad", null, 2, 5, null)]
    [InlineData("[Nekomoe kissaten] Bocchi the Rock! - 03 [1080p][CHS].mp4", "Bocchi the Rock!", null, null, 3, null)]
    [InlineData("Blade Runner 2049 (2017) [2160p].mkv", "Blade Runner 2049", 2017, null, null, null)]
    [InlineData("1917.2019.1080p.mkv", "1917", 2019, null, null, null)]
    [InlineData("SSIS-001.mp4", "SSIS-001", null, null, null, "SSIS-001")]
    [InlineData("进击的巨人 第二季 第05集.mkv", "进击的巨人", null, 2, 5, null)]
    [InlineData("Show Name 1x03.mkv", "Show Name", null, 1, 3, null)]
    [InlineData("Movie_Name_2008.mp4", "Movie Name", 2008, null, null, null)]
    [InlineData("C:\\videos\\ssis-002 1080p.mp4", "SSIS-002", null, null, null, "SSIS-002")]
    [InlineData("/media/jav/FC2-PPV-1234567.mp4", "FC2-PPV-1234567", null, null, null, "FC2-PPV-1234567")]
    [InlineData("heyzo-1234.mp4", "HEYZO-1234", null, null, null, "HEYZO-1234")]
    [InlineData("Show.Name.S01.E02.mkv", "Show Name", null, 1, 2, null)]
    [InlineData("Some Anime EP12 [720p].mkv", "Some Anime", null, null, 12, null)]
    [InlineData("Show Name Season 3.mkv", "Show Name", null, 3, null, null)]
    [InlineData("某某剧 第十二集.mkv", "某某剧", null, null, 12, null)]
    [InlineData("某某剧 第二十三季.mkv", "某某剧", null, 23, null, null)]
    [InlineData("Dune.Part.Two.2024.2160p.UHD.BluRay.REMUX.HDR.HEVC.Atmos-GRP.mkv", "Dune Part Two", 2024, null, null, null)]
    [InlineData("Movie.2010.DDP5.1.H.264-GRP.mkv", "Movie", 2010, null, null, null)]
    public void Parses(string input, string title, int? year, int? season, int? episode, string? code)
    {
        var p = MediaNameParser.Parse(input);
        Assert.Equal(title, p.Title);
        Assert.Equal(year, p.Year);
        Assert.Equal(season, p.Season);
        Assert.Equal(episode, p.Episode);
        Assert.Equal(code, p.Code);
    }
}
