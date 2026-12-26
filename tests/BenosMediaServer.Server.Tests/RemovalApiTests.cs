using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BenosMediaServer.Server;

namespace BenosMediaServer.Server.Tests;

public class RemovalApiTests
{
    private static Task<HttpResponseMessage> Post(HttpClient client, string url, string? mode = null, bool header = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { mode })
        };
        if (header)
            request.Headers.Add("X-Benos-Request", "1");
        return client.SendAsync(request);
    }

    [Fact]
    public async Task Removal_PersistsAcrossScansAndRestoresFiles()
    {
        using var factory = new BenosAppFactory();
        using var client = factory.CreateClient();
        var sample = Path.Combine(factory.MediaRoot, "sample.mp4");
        var copy = Path.Combine(factory.MediaRoot, "copy.mp4");
        var broken = Path.Combine(factory.MediaRoot, "broken.mp4");
        File.Copy(sample, copy);
        await File.WriteAllTextAsync(broken, "not a video");
        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();

        async Task<List<MediaItemRecord>> Items() =>
            (await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items?libraryId=test"))!;
        async Task<List<string>> Visible() =>
            (await client.GetFromJsonAsync<List<JsonElement>>("/api/library/items"))!
            .Select(item => item.GetProperty("fileName").GetString()!).ToList();
        async Task<int> Count() =>
            (await client.GetFromJsonAsync<List<LibraryRecord>>("/api/libraries"))!.Single().ItemCount;

        var items = await Items();
        var first = items.Single(i => i.FileName == "sample.mp4");
        var second = items.Single(i => i.FileName == "copy.mp4");
        var third = items.Single(i => i.FileName == "broken.mp4");

        Assert.Equal(HttpStatusCode.Forbidden,
            (await Post(client, $"/api/library/items/{first.Id}/remove", "permanent", false)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Post(client, $"/api/library/items/{first.Id}/remove", "unknown")).StatusCode);
        Assert.True(File.Exists(sample));

        (await Post(client, $"/api/library/items/{first.Id}/remove", "hide")).EnsureSuccessStatusCode();
        Assert.True(File.Exists(sample));
        Assert.Equal(2, await Count());

        (await Post(client, $"/api/library/items/{second.Id}/remove", "trash")).EnsureSuccessStatusCode();
        Assert.False(File.Exists(copy));
        var trashed = Path.Combine(factory.MediaRoot, RemovalService.TrashFolder, second.Id, "copy.mp4");
        Assert.True(File.Exists(trashed));

        (await Post(client, $"/api/library/items/{third.Id}/remove", "permanent")).EnsureSuccessStatusCode();
        Assert.False(File.Exists(broken));

        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        Assert.Empty(await Visible());
        Assert.Equal(0, await Count());
        Assert.Equal(HttpStatusCode.Conflict,
            (await Post(client, $"/api/removed/{third.Id}/restore")).StatusCode);

        await File.WriteAllTextAsync(copy, "replacement");
        Assert.Equal(HttpStatusCode.Conflict,
            (await Post(client, $"/api/removed/{second.Id}/restore")).StatusCode);
        Assert.Equal("replacement", await File.ReadAllTextAsync(copy));
        Assert.True(File.Exists(trashed));
        File.Delete(copy);

        (await Post(client, $"/api/removed/{first.Id}/restore")).EnsureSuccessStatusCode();
        (await Post(client, $"/api/removed/{second.Id}/restore")).EnsureSuccessStatusCode();
        Assert.True(File.Exists(copy));
        Assert.False(File.Exists(trashed));
        Assert.Equal(2, (await Visible()).Count);
        Assert.Equal(2, await Count());

        await File.AppendAllTextAsync(copy, "changed");
        Assert.Equal(HttpStatusCode.Conflict,
            (await Post(client, $"/api/library/items/{second.Id}/remove", "permanent")).StatusCode);
        Assert.True(File.Exists(copy));

        (await Post(client, $"/api/library/items/{first.Id}/remove", "hide")).EnsureSuccessStatusCode();
        (await Post(client, $"/api/removed/{first.Id}/delete", "trash")).EnsureSuccessStatusCode();
        Assert.False(File.Exists(sample));
        (await Post(client, $"/api/removed/{first.Id}/delete", "permanent")).EnsureSuccessStatusCode();
        Assert.False(Directory.Exists(Path.Combine(factory.MediaRoot, RemovalService.TrashFolder)));
        Assert.True(File.Exists(copy));
    }
}
