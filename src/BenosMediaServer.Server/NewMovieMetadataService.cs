using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class NewMovieMetadataStatus
{
    public bool Running { get; set; }
    public string? ItemId { get; set; }
    public int Processed { get; set; }
    public int Total { get; set; }
    public int Failed { get; set; }
    public string? Message { get; set; }
}

public sealed class NewMovieMetadataService(
    LibraryStore library,
    MetadataStore metadata,
    LibraryScanService scanner,
    LibraryRefreshService refresh,
    MovieMetadataService movies,
    MetadataClients clients,
    IOptions<ServerOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<NewMovieMetadataService> logger)
{
    private readonly object _gate = new();
    private NewMovieMetadataStatus _status = new();

    public NewMovieMetadataStatus Status
    {
        get
        {
            lock (_gate)
                return new NewMovieMetadataStatus
                {
                    Running = _status.Running,
                    ItemId = _status.ItemId,
                    Processed = _status.Processed,
                    Total = _status.Total,
                    Failed = _status.Failed,
                    Message = _status.Message
                };
        }
    }

    public bool TryStart(string? itemId)
    {
        lock (_gate)
        {
            if (_status.Running) return false;
            _status = new NewMovieMetadataStatus
            {
                Running = true,
                ItemId = itemId,
                Message = itemId is null ? "Scanning movie folders for new movies." : "Updating movie metadata."
            };
            _ = Task.Run(() => RunAsync(itemId, lifetime.ApplicationStopping));
            return true;
        }
    }

    private void Update(Action<NewMovieMetadataStatus> action)
    {
        lock (_gate) action(_status);
    }

    private async Task RunAsync(string? itemId, CancellationToken ct)
    {
        try
        {
            List<string> ids;
            var corrected = new HashSet<string>();
            if (itemId is null)
            {
                await scanner.ScanAsync(ct, moviesOnly: true);
                ids = FindPending();
                corrected = FindCorrectedTitles();
                ids.AddRange(corrected.Where(id => !ids.Contains(id)));
            }
            else
            {
                ids = [itemId];
            }

            Update(s =>
            {
                s.Total = ids.Count;
                s.Message = ids.Count == 0 ? "No new movies need metadata." : "Downloading movie posters and details.";
            });

            var unmatched = 0;
            for (var index = 0; index < ids.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var id = ids[index];
                try
                {
                    var item = library.GetItem(id);
                    if (item is not null && !item.Missing)
                    {
                        var existing = metadata.Get(id);
                        if (existing?.MatchStatus != "locked")
                        {
                            var found = true;
                            var previous = itemId is not null ? ReadEnrichment(id) : null;
                            var completed = false;
                            try
                            {
                                if (itemId is not null && existing is not null)
                                    found = await RefreshExistingAsync(item, existing, ct);
                                else if (existing is null)
                                    await refresh.EnrichSingleItemAsync(item, ct);
                                else if (corrected.Contains(id))
                                {
                                    await refresh.EnrichSingleItemAsync(item, ct);
                                    if (metadata.Get(id)?.MatchStatus == "matched")
                                    {
                                        using var connection = Open();
                                        using var command = connection.CreateCommand();
                                        command.CommandText = "UPDATE movie_enrichment SET completed = 0 WHERE item_id = $id";
                                        command.Parameters.AddWithValue("$id", id);
                                        command.ExecuteNonQuery();
                                    }
                                }

                                completed = await movies.EnrichSelectedAsync(id, force: itemId is not null && found, ct);
                            }
                            finally
                            {
                                if (previous is not null)
                                    RestoreMissingEnrichment(id, previous, restoreAll: !completed);
                            }
                            if (!completed) Update(s => s.Failed++);
                            var current = metadata.GetLibraryItem(id);
                            if (!found || (current is not null && (current.MatchStatus == "parsed" || !current.HasPoster)))
                                unmatched++;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not update movie metadata for {ItemId}", id);
                    Update(s => s.Failed++);
                }
                Update(s => s.Processed++);
                if (index < ids.Count - 1)
                    await Task.Delay(500, ct);
            }

            Update(s =>
            {
                if (ids.Count == 0)
                    s.Message = "No new movies need metadata.";
                else
                {
                    var message = $"Finished updating {(ids.Count == 1 ? "1 movie" : $"{ids.Count} movies")}.";
                    if (unmatched > 0)
                        message += $" {unmatched} still missing a match or poster. Open the movie to edit its details or try again.";
                    if (s.Failed > 0)
                        message += $" {s.Failed} could not be fully updated.";
                    s.Message = message;
                }
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Update(s => s.Message = "Movie metadata update stopped.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Movie metadata update failed.");
            Update(s =>
            {
                s.Failed++;
                s.Message = $"Movie metadata update failed. {ex.Message}";
            });
        }
        finally
        {
            Update(s => s.Running = false);
        }
    }

    private async Task<bool> RefreshExistingAsync(MediaItemRecord item, MetadataRecord existing, CancellationToken ct)
    {
        var display = metadata.GetLibraryItem(item.Id);
        var kind = existing.MediaKind;
        var title = display?.Edited == true ? display.Title : existing.Title;
        var year = display?.Edited == true ? display.Year : existing.Year;
        var show = display?.Edited == true && !string.IsNullOrWhiteSpace(display.ShowTitle)
            ? display.ShowTitle : existing.ShowTitle;

        RemoteMetadata? remote;
        if (kind == "episode")
            remote = string.IsNullOrWhiteSpace(show) ? null : await clients.FindShowAsync(show, ct);
        else
            remote = await clients.FindMovieAsync(title, year, ct);

        if (remote is null) return false;

        // Remove the previous online enrichment only after finding a replacement.
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM movie_enrichment WHERE item_id = $id";
            command.Parameters.AddWithValue("$id", item.Id);
            command.ExecuteNonQuery();
        }

        metadata.Upsert(new MetadataRecord
        {
            ItemId = item.Id,
            Title = remote.Title,
            Year = remote.Year ?? existing.Year,
            MediaKind = kind,
            ShowTitle = kind == "episode" ? show ?? remote.Title : existing.ShowTitle,
            Season = existing.Season,
            Episode = existing.Episode,
            Overview = remote.Overview ?? existing.Overview,
            Genres = remote.Genres ?? existing.Genres,
            Source = remote.Source,
            SourceId = remote.SourceId,
            PosterFile = existing.PosterFile,
            MatchStatus = "matched",
            UpdatedUtc = DateTime.UtcNow
        });
        return true;
    }

    private sealed record Enrichment(string? Genres, string? Poster, bool Completed);

    private Enrichment? ReadEnrichment(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT genres, poster_file, completed FROM movie_enrichment WHERE item_id = $id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new Enrichment(reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2) != 0);
    }

    private void RestoreMissingEnrichment(string id, Enrichment previous, bool restoreAll)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO movie_enrichment (item_id, genres, poster_file, completed, updated_utc)
            VALUES ($id, $genres, $poster, $completed, $updated)
            ON CONFLICT(item_id) DO UPDATE SET
                genres = COALESCE(movie_enrichment.genres, excluded.genres),
                poster_file = COALESCE(movie_enrichment.poster_file, excluded.poster_file);

            UPDATE media_metadata SET
                genres = COALESCE(genres, $genres),
                poster_file = COALESCE(poster_file, $poster)
            WHERE item_id = $id AND match_status <> 'locked';
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$genres", (object?)previous.Genres ?? DBNull.Value);
        command.Parameters.AddWithValue("$poster", (object?)previous.Poster ?? DBNull.Value);
        command.Parameters.AddWithValue("$completed", restoreAll ? 0 : previous.Completed ? 1 : 0);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private List<string> FindPending()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.id
            FROM media_items i
            JOIN libraries l ON l.id = i.library_id
            LEFT JOIN media_metadata m ON m.item_id = i.id
            LEFT JOIN movie_enrichment e ON e.item_id = i.id
            WHERE l.kind = 'movies' AND i.missing = 0
              AND (m.item_id IS NULL OR
                   (m.match_status <> 'locked' AND (e.item_id IS NULL OR e.completed = 0)))
            ORDER BY i.rowid DESC;
            """;
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    private HashSet<string> FindCorrectedTitles()
    {
        using var connection = Open();
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'movie_details'";
        var hasDetails = Convert.ToInt32(check.ExecuteScalar()) > 0;

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT i.id, i.file_name, m.title
            FROM media_items i
            JOIN libraries l ON l.id = i.library_id
            JOIN media_metadata m ON m.item_id = i.id
            WHERE l.kind = 'movies' AND i.missing = 0
              AND m.match_status = 'parsed' AND m.media_kind = 'movie'
              AND NOT EXISTS (SELECT 1 FROM media_edits ed WHERE ed.item_id = i.id)
              {(hasDetails ? "AND NOT EXISTS (SELECT 1 FROM movie_details d WHERE d.item_id = i.id)" : "")}
            ORDER BY i.rowid DESC;
            """;
        var result = new HashSet<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var parsed = FilenameParser.Parse(reader.GetString(1), "movies");
            var stored = reader.GetString(2);
            if (parsed.MediaKind == "movie" &&
                stored.StartsWith(parsed.Title + " ", StringComparison.OrdinalIgnoreCase) &&
                FilenameParser.HasReleaseSuffix(reader.GetString(1)))
                result.Add(reader.GetString(0));
        }
        return result;
    }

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

    public bool IsMovieLibrary(string libraryId) =>
        options.Value.Libraries.Any(l => l.Id == libraryId &&
            string.Equals(l.Kind, "movies", StringComparison.OrdinalIgnoreCase));
}

public static class NewMovieMetadataEndpoints
{
    public static void MapNewMovieMetadataEndpoints(this WebApplication app)
    {
        app.MapGet("/api/movies/update", (NewMovieMetadataService service) => Results.Ok(service.Status));

        app.MapPost("/api/movies/update", (NewMovieMetadataService service) =>
            service.TryStart(null)
                ? Results.Accepted("/api/movies/update", service.Status)
                : Results.Conflict(service.Status));

        app.MapPost("/api/movies/{id}/update",
            (string id, NewMovieMetadataService service, LibraryStore library, MetadataStore metadata) =>
            {
                var item = library.GetItem(id);
                if (item is null || item.Missing) return Results.NotFound();
                if (!service.IsMovieLibrary(item.LibraryId))
                    return Results.BadRequest(new { error = "This video is not in a movie library." });
                if (metadata.Get(id)?.MatchStatus == "locked")
                    return Results.BadRequest(new { error = "This movie's metadata is locked." });
                return service.TryStart(id)
                    ? Results.Accepted("/api/movies/update", service.Status)
                    : Results.Conflict(service.Status);
            });
    }
}
