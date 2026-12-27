using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace BenosMediaServer.Server;

public sealed record SectionInput(string? Section, string? SeriesName);

public static class SeriesClassification
{
    private static readonly Regex EpisodePattern = new(
        @"^(?<show>.+?)[\s._-]+(?:S(?<season>\d{1,2})[\s._-]*E(?<episode>\d{1,3})|(?<season>\d{1,2})x(?<episode>\d{2,3})|(?:Season|Series)[\s._-]*(?<season>\d{1,2})[\s._-]*(?:Episode|Ep)[\s._-]*(?<episode>\d{1,3}))(?=$|[\s._-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool LooksLikeEpisode(string fileName) =>
        EpisodePattern.IsMatch(Path.GetFileNameWithoutExtension(fileName));

    public static void Apply(SqliteConnection connection, List<LibraryItemDto> items, string? itemId)
    {
        var movieLibraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM libraries WHERE kind = 'movies';";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                movieLibraries.Add(reader.GetString(0));
        }

        var overrides = new Dictionary<string, (string Section, string? Name)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT item_id, section, series_name FROM media_sections WHERE ($id IS NULL OR item_id = $id);";
            command.Parameters.AddWithValue("$id", (object?)itemId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                overrides[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        }

        foreach (var item in items)
        {
            if (!movieLibraries.Contains(item.LibraryId))
                continue;

            var match = EpisodePattern.Match(Path.GetFileNameWithoutExtension(item.FileName));
            var automatic = item.MediaKind == "episode" || match.Success;
            var hasOverride = overrides.TryGetValue(item.Id, out var choice);
            item.IsSeries = hasOverride ? choice.Section == "series" : automatic;
            if (!item.IsSeries)
                continue;

            var parsedShow = match.Success ? FilenameParser.CleanTitle(match.Groups["show"].Value) : null;
            item.SeriesName = First(hasOverride ? choice.Name : null, item.ShowTitle, parsedShow, item.Title);
            if (match.Success)
            {
                item.Season ??= int.Parse(match.Groups["season"].Value);
                item.Episode ??= int.Parse(match.Groups["episode"].Value);
            }
        }
    }

    private static string First(params string?[] values) =>
        values.First(value => !string.IsNullOrWhiteSpace(value))!;

    public static void MapSeriesEndpoints(this WebApplication app)
    {
        app.MapPut("/api/library/items/{id}/section", (string id, SectionInput input, HttpContext context,
            LibraryStore library, MetadataStore metadata) =>
        {
            if (context.Request.Headers["X-Benos-Request"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var item = library.GetItem(id);
            if (item is null)
                return Results.NotFound();
            if (library.GetLibrary(item.LibraryId)?.Kind != "movies")
                return Results.BadRequest(new { error = "Only videos in movie libraries can be moved between Movies and Series." });
            if (input.Section is not ("movies" or "series"))
                return Results.BadRequest(new { error = "Choose Movies or Series." });

            var name = input.SeriesName?.Trim();
            if (input.Section == "series" && (string.IsNullOrWhiteSpace(name) || name.Length > 300))
                return Results.BadRequest(new { error = "Enter a series name of up to 300 characters." });

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = library.DatabasePath,
                Pooling = false
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO media_sections (item_id, section, series_name) VALUES ($id, $section, $name)
                ON CONFLICT(item_id) DO UPDATE SET section = excluded.section, series_name = excluded.series_name;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$section", input.Section);
            command.Parameters.AddWithValue("$name", input.Section == "series" ? name! : DBNull.Value);
            command.ExecuteNonQuery();
            return Results.Ok(metadata.GetLibraryItem(id));
        });
    }
}
