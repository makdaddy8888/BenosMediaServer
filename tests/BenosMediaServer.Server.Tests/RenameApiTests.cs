using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BenosMediaServer.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BenosMediaServer.Server.Tests;

public class RenameApiTests
{
    internal static void SelectMovie(LibraryStore store, string id, string title, int? year)
    {
        var details = new MovieDetails(title, year, null, null, [], [], [], [], [], [], [], null, null, "test");
        using var c = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        c.Open();
        using var command = c.CreateCommand();
        command.CommandText = """
            INSERT INTO movie_details (item_id, details_json, updated_utc) VALUES ($id, $json, $time)
            ON CONFLICT(item_id) DO UPDATE SET details_json = excluded.details_json
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(details, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        command.Parameters.AddWithValue("$time", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("Mission: Impossible - Fallout", 2018, "a.mp4", "Mission - Impossible - Fallout (2018)")]
    [InlineData("Face/Off?", 1997, "a.mp4", "Face-Off (1997)")]
    [InlineData("Arthur", 2011, "Arthur (2011) CD2.avi", "Arthur (2011) CD2")]
    [InlineData("CON", null, "a.mp4", "_CON")]
    public void BuildBaseName_CreatesValidFilename(string title, int? year, string old, string expected)
    {
        Assert.Equal(expected, RenameService.BuildBaseName(title, year, old));
    }

    [Fact]
    public async Task Rename_PreservesLibraryEntryAndCompanionsAndCanUndo()
    {
        using var factory = new BenosAppFactory();
        using var client = factory.CreateClient();
        var root = factory.MediaRoot;
        var original = Path.Combine(root, "sample.mp4");
        var bytes = await File.ReadAllBytesAsync(original);
        await File.WriteAllTextAsync(Path.Combine(root, "sample.en.srt"), "subtitle");
        await File.WriteAllTextAsync(Path.Combine(root, "sample-poster.jpg"), "poster");
        await File.WriteAllTextAsync(Path.Combine(root, "sample.Extended.srt"), "other");
        File.Copy(original, Path.Combine(root, "sample.Extended.mkv"));
        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();

        var item = (await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items"))!.Single(i => i.FileName == "sample.mp4");
        var store = factory.Services.GetRequiredService<LibraryStore>();
        var metadata = factory.Services.GetRequiredService<MetadataStore>();
        metadata.Upsert(new MetadataRecord
        {
            ItemId = item.Id, Title = "Wrong title", MediaKind = "movie", MatchStatus = "matched",
            PosterFile = Path.Combine(root, "sample-poster.jpg"), UpdatedUtc = DateTime.UtcNow
        });
        using (var c = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            c.Open();
            using var command = c.CreateCommand();
            command.CommandText = "INSERT INTO media_ratings (item_id, rating) VALUES ($id, 4)";
            command.Parameters.AddWithValue("$id", item.Id);
            command.ExecuteNonQuery();
        }

        var url = $"/api/library/items/{item.Id}/rename";
        async Task<JsonElement> State() => await client.GetFromJsonAsync<JsonElement>(url);
        Task<HttpResponseMessage> Confirm(JsonElement state)
        {
            var p = state.GetProperty("preview");
            return client.PostAsJsonAsync(url, new
            {
                currentFileName = p.GetProperty("currentFileName").GetString(),
                newFileName = p.GetProperty("newFileName").GetString(),
                files = p.GetProperty("files"),
                updateTitle = true
            });
        }

        Assert.False((await State()).GetProperty("available").GetBoolean());
        factory.Services.GetRequiredService<MovieDetailsService>();
        SelectMovie(store, item.Id, "Correct: Movie", 2020);

        var initial = await State();
        Assert.Equal(HttpStatusCode.Forbidden, (await Confirm(initial)).StatusCode);
        Assert.True(File.Exists(original));
        client.DefaultRequestHeaders.Add("X-Benos-Request", "1");

        var collision = Path.Combine(root, "Correct - Movie (2020).en.srt");
        await File.WriteAllTextAsync(collision, "existing");
        Assert.Equal(HttpStatusCode.Conflict, (await Confirm(initial)).StatusCode);
        Assert.True(File.Exists(original));
        Assert.Equal("existing", await File.ReadAllTextAsync(collision));
        File.Delete(collision);

        SelectMovie(store, item.Id, "Another Movie", 2020);
        Assert.Equal(HttpStatusCode.Conflict, (await Confirm(initial)).StatusCode);
        SelectMovie(store, item.Id, "Correct: Movie", 2020);

        var response = await Confirm(await State());
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var renamed = Path.Combine(root, "Correct - Movie (2020).mp4");
        Assert.False(File.Exists(original));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(renamed));
        Assert.Equal("subtitle", await File.ReadAllTextAsync(collision));
        Assert.True(File.Exists(Path.Combine(root, "Correct - Movie (2020)-poster.jpg")));
        Assert.True(File.Exists(Path.Combine(root, "sample.Extended.srt")));

        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        var items = (await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items"))!;
        Assert.Equal(2, items.Count);
        var saved = (await client.GetFromJsonAsync<LibraryItemDto>($"/api/library/items/{item.Id}"))!;
        Assert.Equal("Correct - Movie (2020).mp4", saved.FileName);
        Assert.Equal("Correct: Movie", saved.Title);
        Assert.Equal(4, saved.Rating);
        Assert.False(saved.Missing);
        Assert.Equal(Path.Combine(root, "Correct - Movie (2020)-poster.jpg"), metadata.Get(item.Id)!.PosterFile);
        Assert.Equal(bytes, await client.GetByteArrayAsync($"/api/library/items/{item.Id}/stream"));

        var after = await State();
        var undo = await client.PostAsJsonAsync(url + "/undo",
            new { historyId = after.GetProperty("undo").GetProperty("historyId").GetInt64() });
        Assert.True(undo.IsSuccessStatusCode, await undo.Content.ReadAsStringAsync());
        Assert.True(File.Exists(original));
        Assert.False(File.Exists(renamed));
        Assert.True(File.Exists(Path.Combine(root, "sample.en.srt")));
        Assert.Equal("sample.mp4", store.GetItem(item.Id)!.FileName);
        Assert.Equal("Wrong title", metadata.Get(item.Id)!.Title);
    }
}
