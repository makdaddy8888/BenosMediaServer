using BenosMediaServer.Server;

namespace BenosMediaServer.Server.Tests;

public class FilenameParserTests
{
    [Fact]
    public void Parse_MovieTitleAndNoiseTags()
    {
        var parsed = FilenameParser.Parse("12 Years a Slave DVDSCR.avi", "movies");
        Assert.Equal("12 Years a Slave", parsed.Title);
        Assert.Equal("movie", parsed.MediaKind);
        Assert.Null(parsed.Year);
    }

    [Fact]
    public void Parse_MovieYear()
    {
        var parsed = FilenameParser.Parse("1917 (2019).mp4", "movies");
        Assert.Equal("1917", parsed.Title);
        Assert.Equal(2019, parsed.Year);

        var bareYearTitle = FilenameParser.Parse("1917.mp4", "movies");
        Assert.Equal("1917", bareYearTitle.Title);
        Assert.Null(bareYearTitle.Year);
    }

    [Theory]
    [InlineData("Ray.Gunn.2026.1080p.WEBRip.x264.AAC5.1-[YTS.GG - YTS.BZ].mp4", "Ray Gunn", 2026)]
    [InlineData("Ebenezer.2026.iNTERNAL.1080p.10bit.HC.HDRip.2CH.x265.HEVC-ASP.mkv", "Ebenezer", 2026)]
    [InlineData("Top.Gun.1986.REMASTERED.1080p.10bit.BluRay.8CH.x265.HEVC-PSA.mkv", "Top Gun", 1986)]
    [InlineData("1917 (2019) [1080p BluRay].mkv", "1917", 2019)]
    [InlineData("Indiana Jones 1 1981 Raiders Of The Lost Ark.mp4", "Indiana Jones 1 Raiders Of The Lost Ark", 1981)]
    public void Parse_MovieReleaseSuffix(string fileName, string title, int year)
    {
        var parsed = FilenameParser.Parse(fileName, "movies");
        Assert.Equal(title, parsed.Title);
        Assert.Equal(year, parsed.Year);
    }

    [Fact]
    public void Parse_Episode()
    {
        var parsed = FilenameParser.Parse("How to Get Away with Murder S04E01.mkv", "movies");
        Assert.Equal("episode", parsed.MediaKind);
        Assert.Equal("How to Get Away with Murder", parsed.ShowTitle);
        Assert.Equal(4, parsed.Season);
        Assert.Equal(1, parsed.Episode);
    }

    [Fact]
    public void Parse_HomeVideoKeepsFilenameIdentity()
    {
        var parsed = FilenameParser.Parse("00000_2010-04-26_16-59-18.mp4", "homevideos");
        Assert.Equal("homevideo", parsed.MediaKind);
        Assert.Equal(2010, parsed.Year);
    }
}
