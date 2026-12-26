using Microsoft.Data.Sqlite;

namespace BenosMediaServer.Server;

public sealed class LocationService(
    LibraryStore library,
    FfprobeClient ffprobe,
    ILogger<LocationService> logger)
{
    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = library.DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Store(MediaItemRecord item, string? location)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO media_locations (item_id, location, size_bytes, last_write_utc)
            VALUES ($id, $location, $size, $modified)
            ON CONFLICT(item_id) DO UPDATE SET
                location = excluded.location,
                size_bytes = excluded.size_bytes,
                last_write_utc = excluded.last_write_utc;
            """;
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$location", (object?)location ?? DBNull.Value);
        command.Parameters.AddWithValue("$size", item.SizeBytes);
        command.Parameters.AddWithValue("$modified", item.LastWriteUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public async Task EnsureAsync(string id, CancellationToken cancellationToken)
    {
        var item = library.GetItem(id);
        if (item is null) return;

        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT COUNT(*) FROM media_locations
                WHERE item_id = $id AND size_bytes = $size AND last_write_utc = $modified;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$size", item.SizeBytes);
            command.Parameters.AddWithValue("$modified", item.LastWriteUtc.ToString("O"));
            if (Convert.ToInt32(command.ExecuteScalar()) > 0) return;
        }

        var source = library.GetLibrary(item.LibraryId);
        var path = source is null ? null : MediaPathResolver.ResolveExistingFile(source, item);
        if (path is null) return;

        try
        {
            var probe = await ffprobe.ProbeAsync(path, cancellationToken);
            Store(item, probe.Location);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to read embedded location for {ItemId}", id);
        }
    }
}
