using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BenosMediaServer.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BenosMediaServer.Server.Tests;

public class ProgressApiTests
{
    [Fact]
    public async Task LastPlayed_ListsAvailableVideosInRecentOrderAndRemovesClearedProgress()
    {
        using var factory = new BenosAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Benos-Request", "1");
        File.Copy(Path.Combine(factory.MediaRoot, "sample.mp4"), Path.Combine(factory.MediaRoot, "second.mp4"));
        File.Copy(Path.Combine(factory.MediaRoot, "sample.mp4"), Path.Combine(factory.MediaRoot, "third.mp4"));
        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        var items = (await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items"))!;
        var first = items.Single(i => i.FileName == "sample.mp4");
        var second = items.Single(i => i.FileName == "second.mp4");
        var third = items.Single(i => i.FileName == "third.mp4");

        async Task<JsonElement[]> List() =>
            (await client.GetFromJsonAsync<JsonElement[]>("/api/library/progress"))!;
        async Task Save(string id, double position)
        {
            var response = await client.PostAsJsonAsync($"/api/library/items/{id}/progress", new { position, duration = 100 });
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        static string Id(JsonElement entry) => entry.GetProperty("item").GetProperty("id").GetString()!;

        Assert.Empty(await List());
        await Save(first.Id, 20);
        await Save(second.Id, 40);
        await Save(third.Id, 60);
        await Save(first.Id, 30);

        var list = await List();
        Assert.Equal(new[] { first.Id, third.Id, second.Id }, list.Select(Id));
        Assert.Equal(30, list[0].GetProperty("position").GetDouble());
        Assert.Equal(100, list[0].GetProperty("duration").GetDouble());

        var store = factory.Services.GetRequiredService<LibraryStore>();
        using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_items SET missing = 1 WHERE id = $id";
            command.Parameters.AddWithValue("$id", third.Id);
            command.ExecuteNonQuery();
        }
        Assert.Equal(new[] { first.Id, second.Id }, (await List()).Select(Id));

        await Save(first.Id, 0);
        Assert.Equal(second.Id, Id(Assert.Single(await List())));
    }
}
