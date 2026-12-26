using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BenosMediaServer.Server;
using Microsoft.Extensions.DependencyInjection;

namespace BenosMediaServer.Server.Tests;

public class EditApiTests
{
    [Fact]
    public async Task EditingVideo_PersistsMetadataImagesAndPeople()
    {
        using var factory = new BenosAppFactory();
        using var client = factory.CreateClient();
        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        var item = Assert.Single((await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items"))!);
        var originalVideo = await File.ReadAllBytesAsync(Path.Combine(factory.MediaRoot, "sample.mp4"));
        var url = $"/api/library/items/{item.Id}/edit";

        using (var rejected = await client.PostAsync(url, Form("Rejected")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        }

        client.DefaultRequestHeaders.Add("X-Benos-Request", "1");

        using var frame = Form("Family picnic", "frame");
        frame.Add(new StringContent("0.2"), "frameTime");
        frame.Add(new StringContent("""[{"name":"Alex","kind":"person"},{"name":"Buddy","kind":"pet"}]"""), "people");
        var response = await client.PostAsync(url, frame);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = (await response.Content.ReadFromJsonAsync<LibraryItemDto>())!;
        Assert.Equal("Family picnic", saved.Title);
        Assert.Equal(2020, saved.Year);
        Assert.True(saved.HasCustomPoster);
        Assert.Equal(2, saved.People.Count);

        var people = await client.GetFromJsonAsync<List<PersonSummary>>("/api/people");
        Assert.Equal(2, people!.Count);
        Assert.All(people, person => Assert.Equal(1, person.VideoCount));

        var search = await client.GetFromJsonAsync<List<LibraryItemDto>>("/api/library/items?q=Buddy");
        Assert.Equal(item.Id, Assert.Single(search!).Id);

        var metadata = factory.Services.GetRequiredService<MetadataStore>();
        metadata.Upsert(new MetadataRecord
        {
            ItemId = item.Id,
            Title = "Automatically refreshed title",
            MediaKind = "movie",
            MatchStatus = "matched",
            UpdatedUtc = DateTime.UtcNow
        });
        var afterRefresh = await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}");
        Assert.Equal("Family picnic", afterRefresh!.Title);

        var captured = await client.GetByteArrayAsync($"/api/library/items/{item.Id}/poster");
        Assert.NotEmpty(captured);

        using (var upload = Form("Uploaded picture", "upload"))
        {
            upload.Add(new StringContent(JsonSerializer.Serialize(saved.People, new JsonSerializerOptions(JsonSerializerDefaults.Web))), "people");
            upload.Add(new ByteArrayContent(captured), "image", "picture.jpg");
            var uploaded = await client.PostAsync(url, upload);
            Assert.True(uploaded.IsSuccessStatusCode, await uploaded.Content.ReadAsStringAsync());
        }

        using (var invalid = Form("Should not save", "upload"))
        {
            invalid.Add(new StringContent("[]"), "people");
            invalid.Add(new ByteArrayContent("<svg></svg>"u8.ToArray()), "image", "bad.svg");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(url, invalid)).StatusCode);
        }
        Assert.Equal("Uploaded picture", (await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}"))!.Title);

        var person = people.Single(p => p.Kind == "person");
        var renamed = await client.PutAsJsonAsync($"/api/people/{person.Id}", new { name = "Alexandra", kind = "person" });
        Assert.Equal(HttpStatusCode.NoContent, renamed.StatusCode);

        using (var restore = Form("Restored picture", "restore"))
        {
            restore.Add(new StringContent(JsonSerializer.Serialize(new[] { new { id = person.Id } })), "people");
            var restored = await client.PostAsync(url, restore);
            Assert.True(restored.IsSuccessStatusCode, await restored.Content.ReadAsStringAsync());
            var restoredItem = (await restored.Content.ReadFromJsonAsync<LibraryItemDto>())!;
            Assert.False(restoredItem.HasCustomPoster);
            Assert.Equal("Alexandra", Assert.Single(restoredItem.People).Name);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/people/{person.Id}")).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}"))!.People);
        Assert.Equal(originalVideo, await File.ReadAllBytesAsync(Path.Combine(factory.MediaRoot, "sample.mp4")));
    }

    private static MultipartFormDataContent Form(string title, string imageMode = "keep")
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(title), "title" },
            { new StringContent("2020"), "year" },
            { new StringContent("A description"), "overview" },
            { new StringContent(imageMode), "imageMode" }
        };
        return form;
    }
}
