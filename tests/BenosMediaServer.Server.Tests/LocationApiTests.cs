using System.Diagnostics;
using System.Net.Http.Json;
using BenosMediaServer.Server;

namespace BenosMediaServer.Server.Tests;

public class LocationApiTests
{
    [Fact]
    public async Task Location_ReadsEmbeddedCoordinatesAndPreservesUserEdits()
    {
        using var factory = new BenosAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Benos-Request", "1");

        var source = Path.Combine(factory.MediaRoot, "sample.mp4");
        var tagged = Path.Combine(factory.MediaRoot, "tagged.mp4");
        var info = new ProcessStartInfo
        {
            FileName = ToolPath.Resolve("ffmpeg", "ffmpeg.exe", "ffmpeg"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[]
        {
            "-y", "-loglevel", "error", "-i", source, "-c", "copy",
            "-metadata", "location=-33.8688+151.2093/", tagged
        })
        {
            info.ArgumentList.Add(arg);
        }
        using (var process = Process.Start(info)!)
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        var items = (await client.GetFromJsonAsync<List<LibraryItemDto>>("/api/library/items"))!;
        var item = Assert.Single(items, i => i.FileName == "tagged.mp4");
        Assert.Equal("-33.8688, 151.2093", item.Location);

        var detail = (await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}"))!;
        Assert.Equal(tagged, detail.FilePath);

        await Save(client, item.Id, "Sydney, Australia");
        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        var search = (await client.GetFromJsonAsync<List<LibraryItemDto>>("/api/library/items?q=Sydney"))!;
        Assert.Equal(item.Id, Assert.Single(search).Id);

        await Save(client, item.Id, null);
        Assert.Equal("Sydney, Australia",
            (await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}"))!.Location);

        await Save(client, item.Id, "");
        Assert.Null((await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}"))!.Location);
    }

    private static async Task Save(HttpClient client, string id, string? location)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Located video"), "title" },
            { new StringContent("May 2026"), "date" },
            { new StringContent("[]"), "people" }
        };
        if (location is not null)
        {
            form.Add(new StringContent(location), "location");
        }
        var response = await client.PostAsync($"/api/library/items/{id}/edit", form);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }
}
