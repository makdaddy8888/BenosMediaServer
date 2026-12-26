using System.Net.Http.Json;
using BenosMediaServer.Server;

namespace BenosMediaServer.Server.Tests;

public class FlexibleDateTests
{
    [Theory]
    [InlineData("2016", "2016-01-01T00:00:00", "2017-01-01T00:00:00", "year")]
    [InlineData("May 2026", "2026-05-01T00:00:00", "2026-06-01T00:00:00", "month")]
    [InlineData("Sept. 2020", "2020-09-01T00:00:00", "2020-10-01T00:00:00", "month")]
    [InlineData("2020-02", "2020-02-01T00:00:00", "2020-03-01T00:00:00", "month")]
    [InlineData("25/05/2016, 8:01:10 pm", "2016-05-25T20:01:10", "2016-05-25T20:01:11", "second")]
    [InlineData("05/06/2016", "2016-06-05T00:00:00", "2016-06-06T00:00:00", "day")]
    [InlineData("25th May 2016 at 8 pm", "2016-05-25T20:00:00", "2016-05-25T21:00:00", "hour")]
    [InlineData("May 25, 2016 12:00 am", "2016-05-25T00:00:00", "2016-05-25T00:01:00", "minute")]
    [InlineData("2016-05-25T20:01:10+11:00", "2016-05-25T20:01:10", "2016-05-25T20:01:11", "second")]
    [InlineData("29/02/2020", "2020-02-29T00:00:00", "2020-03-01T00:00:00", "day")]
    [InlineData("Summer 2016", "2016-12-01T00:00:00", "2017-03-01T00:00:00", "season")]
    public void ParsesDatesWithTheirOriginalPrecision(string input, string start, string end, string precision)
    {
        var result = FlexibleDateParser.Parse(input);
        Assert.Equal(input, result.Text);
        Assert.Equal(start, result.Start?[..19]);
        Assert.Equal(end, result.End?[..19]);
        Assert.Equal(precision, result.Precision);
    }

    [Theory]
    [InlineData("31/02/2016")]
    [InlineData("29/02/2019")]
    [InlineData("25/05/2016 13:00 pm")]
    [InlineData("25/05/2016 25:00")]
    [InlineData("At Grandma's house")]
    public void PreservesUnrecognizedTextWithoutInventingADate(string input)
    {
        var result = FlexibleDateParser.Parse(input);
        Assert.Equal(input, result.Text);
        Assert.Null(result.Start);
        Assert.Equal("unknown", result.Precision);
    }

    [Fact]
    public async Task SavingDate_PreservesTextAndStoresTimelineRange()
    {
        using var factory = new BenosAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Benos-Request", "1");
        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        var item = Assert.Single((await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items"))!);

        foreach (var input in new[] { "25/05/2016, 8:01:10 pm", "May 2026", "Sometime with Grandma", "" })
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent("Dated video"), "title" },
                { new StringContent(input), "date" },
                { new StringContent("[]"), "people" }
            };
            var response = await client.PostAsync($"/api/library/items/{item.Id}/edit", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var saved = (await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}"))!;
            Assert.Equal(input.Length == 0 ? null : input, saved.DateText);
            var expected = FlexibleDateParser.Parse(input);
            Assert.Equal(expected.Start, saved.DateStart);
            Assert.Equal(expected.End, saved.DateEnd);
            Assert.Equal(expected.Year, saved.Year);
        }
    }
}
