using Microsoft.Data.Sqlite;

namespace BenosMediaServer.Server;

public sealed record PlaybackProgress(double Position, double Duration);

public static class ProgressEndpoints
{
    public static void MapProgressEndpoints(this WebApplication app)
    {
        app.MapGet("/api/library/progress", (LibraryStore library, MetadataStore metadata) =>
        {
            var saved = new List<(string Id, double Position, double Duration, string UpdatedUtc)>();
            using (var connection = Open(library))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT p.item_id, p.position, p.duration, p.updated_utc
                    FROM media_progress p
                    JOIN media_items i ON i.id = p.item_id
                    WHERE i.missing = 0 AND p.position > 0
                    ORDER BY p.updated_utc DESC;
                    """;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    saved.Add((reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetString(3)));
                }
            }

            var result = new List<object>();
            foreach (var entry in saved)
            {
                var item = metadata.GetLibraryItem(entry.Id);
                if (item is null || item.Missing) continue;
                result.Add(new
                {
                    item,
                    position = entry.Position,
                    duration = entry.Duration,
                    updatedUtc = entry.UpdatedUtc
                });
            }
            return Results.Ok(result);
        });

        var group = app.MapGroup("/api/library/items/{id}/progress");

        group.MapGet("", (string id, LibraryStore library) =>
        {
            if (library.GetItem(id) is null) return Results.NotFound();
            using var connection = Open(library);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT position, duration FROM media_progress WHERE item_id = $id;";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            return Results.Ok(reader.Read()
                ? new PlaybackProgress(reader.GetDouble(0), reader.GetDouble(1))
                : new PlaybackProgress(0, 0));
        });

        group.MapPost("", (string id, PlaybackProgress input, HttpRequest request, LibraryStore library) =>
        {
            if (request.Headers["X-Benos-Request"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (library.GetItem(id) is null) return Results.NotFound();
            if (!double.IsFinite(input.Position) || !double.IsFinite(input.Duration) ||
                input.Position < 0 || input.Duration < 0)
                return Results.BadRequest(new { error = "The playback position is invalid." });

            using var connection = Open(library);
            using var command = connection.CreateCommand();
            command.CommandText = input.Position == 0
                ? "DELETE FROM media_progress WHERE item_id = $id;"
                : """
                  INSERT INTO media_progress (item_id, position, duration, updated_utc)
                  VALUES ($id, $position, $duration, $updated)
                  ON CONFLICT(item_id) DO UPDATE SET
                      position = excluded.position,
                      duration = excluded.duration,
                      updated_utc = excluded.updated_utc;
                  """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$position", input.Position);
            command.Parameters.AddWithValue("$duration", input.Duration);
            command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
            return Results.NoContent();
        });
    }

    private static SqliteConnection Open(LibraryStore library)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = library.DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }
}
