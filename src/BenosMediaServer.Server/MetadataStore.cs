using Microsoft.Data.Sqlite;

namespace BenosMediaServer.Server;

public sealed class MetadataStore
{
    private readonly string _connectionString;

    public MetadataStore(LibraryStore libraryStore)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = libraryStore.DatabasePath,
            Pooling = false
        }.ToString();
        ArtworkDirectory = libraryStore.ArtworkDirectory;
    }

    public string ArtworkDirectory { get; }

    public MetadataRecord? Get(string itemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT item_id, title, year, media_kind, show_title, season, episode,
                   overview, genres, source, source_id, poster_file, match_status, updated_utc
            FROM media_metadata
            WHERE item_id = $itemId;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<LibraryItemDto> GetLibraryItems(string? libraryId, string? query)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT i.id, i.library_id, i.relative_path, i.file_name, i.size_bytes, i.last_write_utc,
                   i.container, i.duration_seconds, i.video_codec, i.width, i.height, i.audio_codec,
                   i.interlaced, i.probe_error, i.missing,
                   m.title, m.year, m.media_kind, m.show_title, m.season, m.episode,
                   m.overview, m.genres, m.source, m.poster_file, m.match_status
            FROM media_items i
            LEFT JOIN media_metadata m ON m.item_id = i.id
            LEFT JOIN media_edits e ON e.item_id = i.id
            WHERE ($libraryId IS NULL OR i.library_id = $libraryId)
              AND i.missing = 0
              AND (
                    $query IS NULL
                    OR i.file_name LIKE $like
                    OR EXISTS (
                        SELECT 1 FROM media_sections ms
                        WHERE ms.item_id = i.id AND ms.section = 'series' AND ms.series_name LIKE $like
                    )
                    OR IFNULL(e.date_text, '') LIKE $like
                    OR IFNULL(
                        CASE WHEN e.location_overridden = 1 THEN e.location
                             ELSE (SELECT l.location FROM media_locations l
                                   WHERE l.item_id = i.id AND l.size_bytes = i.size_bytes
                                     AND l.last_write_utc = i.last_write_utc)
                        END, '') LIKE $like
                    OR COALESCE(e.title, m.title, '') LIKE $like
                    OR COALESCE(CASE WHEN e.item_id IS NOT NULL THEN e.show_title ELSE m.show_title END, '') LIKE $like
                    OR EXISTS (
                        SELECT 1 FROM media_people mp
                        JOIN people p ON p.id = mp.person_id
                        WHERE mp.item_id = i.id AND p.name LIKE $like
                    )
                  )
            ORDER BY COALESCE(CASE WHEN e.item_id IS NOT NULL THEN e.show_title ELSE m.show_title END, e.title, m.title, i.file_name),
                     IFNULL(CASE WHEN e.item_id IS NOT NULL THEN e.season ELSE m.season END, 0),
                     IFNULL(CASE WHEN e.item_id IS NOT NULL THEN e.episode ELSE m.episode END, 0),
                     i.file_name;
            """;
        command.Parameters.AddWithValue("$libraryId", (object?)libraryId ?? DBNull.Value);
        command.Parameters.AddWithValue("$query", string.IsNullOrWhiteSpace(query) ? DBNull.Value : query);
        command.Parameters.AddWithValue("$like", string.IsNullOrWhiteSpace(query) ? DBNull.Value : $"%{query}%");
        var results = new List<LibraryItemDto>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                results.Add(ReadItem(reader));
            }
        }

        ApplyEdits(connection, results, null);
        return results;
    }

    private static void ApplyEdits(SqliteConnection connection, List<LibraryItemDto> items, string? itemId)
    {
        if (items.Count == 0)
        {
            return;
        }

        var byId = items.ToDictionary(item => item.Id);
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT l.item_id, l.location
                FROM media_locations l
                JOIN media_items i ON i.id = l.item_id
                WHERE ($id IS NULL OR l.item_id = $id)
                  AND l.size_bytes = i.size_bytes
                  AND l.last_write_utc = i.last_write_utc;
                """;
            command.Parameters.AddWithValue("$id", (object?)itemId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (byId.TryGetValue(reader.GetString(0), out var item))
                {
                    item.Location = reader.IsDBNull(1) ? null : reader.GetString(1);
                }
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT item_id, updated_utc FROM movie_enrichment
                WHERE poster_file IS NOT NULL AND ($id IS NULL OR item_id = $id);
                """;
            command.Parameters.AddWithValue("$id", (object?)itemId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (byId.TryGetValue(reader.GetString(0), out var item))
                    item.PosterVersion = reader.GetString(1);
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT item_id, rating FROM media_ratings WHERE ($id IS NULL OR item_id = $id);";
            command.Parameters.AddWithValue("$id", (object?)itemId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (byId.TryGetValue(reader.GetString(0), out var item))
                    item.Rating = reader.GetInt32(1);
            }
        }

        foreach (var item in items)
        {
            if (item.Year is int year && year is >= 1 and <= 9999)
            {
                var date = FlexibleDateParser.Parse(year.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
                item.DateText = year.ToString(System.Globalization.CultureInfo.InvariantCulture);
                item.DateStart = date.Start;
                item.DateEnd = date.End;
                item.DatePrecision = date.Precision;
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT item_id, title, year, overview, genres, show_title, season, episode, poster_file, updated_utc,
                       date_text, date_start, date_end, date_precision, date_approximate, date_offset,
                       location, location_overridden
                FROM media_edits
                WHERE ($id IS NULL OR item_id = $id);
                """;
            command.Parameters.AddWithValue("$id", (object?)itemId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!byId.TryGetValue(reader.GetString(0), out var item))
                {
                    continue;
                }

                item.Title = reader.GetString(1);
                item.Year = reader.IsDBNull(2) ? null : reader.GetInt32(2);
                item.DateText = reader.IsDBNull(10) ? null : reader.GetString(10);
                item.DateStart = reader.IsDBNull(11) ? null : reader.GetString(11);
                item.DateEnd = reader.IsDBNull(12) ? null : reader.GetString(12);
                item.DatePrecision = reader.IsDBNull(13) ? "unknown" : reader.GetString(13);
                item.DateApproximate = reader.GetInt32(14) != 0;
                item.DateOffset = reader.IsDBNull(15) ? null : reader.GetString(15);
                if (reader.GetInt32(17) != 0)
                {
                    item.Location = reader.IsDBNull(16) ? null : reader.GetString(16);
                }
                item.Overview = reader.IsDBNull(3) ? null : reader.GetString(3);
                item.Genres = reader.IsDBNull(4) ? null : reader.GetString(4);
                item.ShowTitle = reader.IsDBNull(5) ? null : reader.GetString(5);
                item.Season = reader.IsDBNull(6) ? null : reader.GetInt32(6);
                item.Episode = reader.IsDBNull(7) ? null : reader.GetInt32(7);
                item.Edited = true;
                item.PosterVersion = reader.GetString(9);
                if (!reader.IsDBNull(8))
                {
                    item.HasPoster = true;
                    item.HasCustomPoster = true;
                }
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT mp.item_id, p.id, p.name, p.kind
                FROM media_people mp
                JOIN people p ON p.id = mp.person_id
                WHERE ($id IS NULL OR mp.item_id = $id)
                ORDER BY p.kind, p.name COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("$id", (object?)itemId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (byId.TryGetValue(reader.GetString(0), out var item))
                {
                    item.People.Add(new PersonTag(reader.GetString(1), reader.GetString(2), reader.GetString(3)));
                }
            }
        }
        SeriesClassification.Apply(connection, items, itemId);
    }

    public LibraryItemDto? GetLibraryItem(string itemId) => GetLibraryItemsById(itemId);

    public void Upsert(MetadataRecord metadata)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO media_metadata (
                item_id, title, year, media_kind, show_title, season, episode,
                overview, genres, source, source_id, poster_file, match_status, updated_utc)
            VALUES (
                $itemId, $title, $year, $mediaKind, $showTitle, $season, $episode,
                $overview, $genres, $source, $sourceId, $posterFile, $matchStatus, $updatedUtc)
            ON CONFLICT(item_id) DO UPDATE SET
                title = excluded.title,
                year = excluded.year,
                media_kind = excluded.media_kind,
                show_title = excluded.show_title,
                season = excluded.season,
                episode = excluded.episode,
                overview = excluded.overview,
                genres = excluded.genres,
                source = excluded.source,
                source_id = excluded.source_id,
                poster_file = COALESCE(excluded.poster_file, media_metadata.poster_file),
                match_status = excluded.match_status,
                updated_utc = excluded.updated_utc
            WHERE media_metadata.match_status <> 'locked';
            """;
        command.Parameters.AddWithValue("$itemId", metadata.ItemId);
        command.Parameters.AddWithValue("$title", metadata.Title);
        command.Parameters.AddWithValue("$year", (object?)metadata.Year ?? DBNull.Value);
        command.Parameters.AddWithValue("$mediaKind", metadata.MediaKind);
        command.Parameters.AddWithValue("$showTitle", (object?)metadata.ShowTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$season", (object?)metadata.Season ?? DBNull.Value);
        command.Parameters.AddWithValue("$episode", (object?)metadata.Episode ?? DBNull.Value);
        command.Parameters.AddWithValue("$overview", (object?)metadata.Overview ?? DBNull.Value);
        command.Parameters.AddWithValue("$genres", (object?)metadata.Genres ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", (object?)metadata.Source ?? DBNull.Value);
        command.Parameters.AddWithValue("$sourceId", (object?)metadata.SourceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$posterFile", (object?)metadata.PosterFile ?? DBNull.Value);
        command.Parameters.AddWithValue("$matchStatus", metadata.MatchStatus);
        command.Parameters.AddWithValue("$updatedUtc", metadata.UpdatedUtc.ToString("O"));
        command.ExecuteNonQuery();

        using var preserve = connection.CreateCommand();
        preserve.CommandText = """
            UPDATE media_metadata SET
                genres = (SELECT genres FROM movie_enrichment WHERE item_id = $id),
                poster_file = COALESCE((SELECT poster_file FROM movie_enrichment WHERE item_id = $id), poster_file)
            WHERE item_id = $id AND match_status <> 'locked'
              AND EXISTS (SELECT 1 FROM movie_enrichment WHERE item_id = $id);
            """;
        preserve.Parameters.AddWithValue("$id", metadata.ItemId);
        preserve.ExecuteNonQuery();
    }

    public string PosterPath(string itemId) => Path.Combine(ArtworkDirectory, itemId + ".jpg");

    private LibraryItemDto? GetLibraryItemsById(string itemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT i.id, i.library_id, i.relative_path, i.file_name, i.size_bytes, i.last_write_utc,
                   i.container, i.duration_seconds, i.video_codec, i.width, i.height, i.audio_codec,
                   i.interlaced, i.probe_error, i.missing,
                   m.title, m.year, m.media_kind, m.show_title, m.season, m.episode,
                   m.overview, m.genres, m.source, m.poster_file, m.match_status
            FROM media_items i
            LEFT JOIN media_metadata m ON m.item_id = i.id
            WHERE i.id = $id;
            """;
        command.Parameters.AddWithValue("$id", itemId);
        LibraryItemDto? item;
        using (var reader = command.ExecuteReader())
        {
            item = reader.Read() ? ReadItem(reader) : null;
        }

        if (item is not null)
        {
            ApplyEdits(connection, [item], itemId);
        }

        return item;
    }

    public string? GetCustomPoster(string itemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT poster_file FROM media_edits WHERE item_id = $id;";
        command.Parameters.AddWithValue("$id", itemId);
        return command.ExecuteScalar() as string;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static MetadataRecord Read(SqliteDataReader reader) => new()
    {
        ItemId = reader.GetString(0),
        Title = reader.GetString(1),
        Year = reader.IsDBNull(2) ? null : reader.GetInt32(2),
        MediaKind = reader.GetString(3),
        ShowTitle = reader.IsDBNull(4) ? null : reader.GetString(4),
        Season = reader.IsDBNull(5) ? null : reader.GetInt32(5),
        Episode = reader.IsDBNull(6) ? null : reader.GetInt32(6),
        Overview = reader.IsDBNull(7) ? null : reader.GetString(7),
        Genres = reader.IsDBNull(8) ? null : reader.GetString(8),
        Source = reader.IsDBNull(9) ? null : reader.GetString(9),
        SourceId = reader.IsDBNull(10) ? null : reader.GetString(10),
        PosterFile = reader.IsDBNull(11) ? null : reader.GetString(11),
        MatchStatus = reader.GetString(12),
        UpdatedUtc = DateTime.Parse(reader.GetString(13), null, System.Globalization.DateTimeStyles.RoundtripKind)
    };

    private static LibraryItemDto ReadItem(SqliteDataReader reader)
    {
        var id = reader.GetString(0);
        var posterFile = reader.IsDBNull(24) ? null : reader.GetString(24);
        return new LibraryItemDto
        {
            Id = id,
            LibraryId = reader.GetString(1),
            RelativePath = reader.GetString(2),
            FileName = reader.GetString(3),
            SizeBytes = reader.GetInt64(4),
            LastWriteUtc = DateTime.Parse(reader.GetString(5), null, System.Globalization.DateTimeStyles.RoundtripKind),
            Container = reader.IsDBNull(6) ? null : reader.GetString(6),
            DurationSeconds = reader.IsDBNull(7) ? null : reader.GetDouble(7),
            VideoCodec = reader.IsDBNull(8) ? null : reader.GetString(8),
            Width = reader.IsDBNull(9) ? null : reader.GetInt32(9),
            Height = reader.IsDBNull(10) ? null : reader.GetInt32(10),
            AudioCodec = reader.IsDBNull(11) ? null : reader.GetString(11),
            Interlaced = reader.GetInt32(12) == 1,
            ProbeError = reader.IsDBNull(13) ? null : reader.GetString(13),
            Missing = reader.GetInt32(14) == 1,
            Title = reader.IsDBNull(15) ? Path.GetFileNameWithoutExtension(reader.GetString(3)) : reader.GetString(15),
            Year = reader.IsDBNull(16) ? null : reader.GetInt32(16),
            MediaKind = reader.IsDBNull(17) ? "movie" : reader.GetString(17),
            ShowTitle = reader.IsDBNull(18) ? null : reader.GetString(18),
            Season = reader.IsDBNull(19) ? null : reader.GetInt32(19),
            Episode = reader.IsDBNull(20) ? null : reader.GetInt32(20),
            Overview = reader.IsDBNull(21) ? null : reader.GetString(21),
            Genres = reader.IsDBNull(22) ? null : reader.GetString(22),
            Source = reader.IsDBNull(23) ? null : reader.GetString(23),
            HasPoster = !string.IsNullOrWhiteSpace(posterFile),
            MatchStatus = reader.IsDBNull(25) ? "unmatched" : reader.GetString(25)
        };
    }
}

public sealed class MetadataRecord
{
    public required string ItemId { get; init; }
    public required string Title { get; init; }
    public int? Year { get; init; }
    public required string MediaKind { get; init; }
    public string? ShowTitle { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public string? Overview { get; init; }
    public string? Genres { get; init; }
    public string? Source { get; init; }
    public string? SourceId { get; init; }
    public string? PosterFile { get; init; }
    public required string MatchStatus { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

public sealed class LibraryItemDto
{
    public required string Id { get; init; }
    public required string LibraryId { get; init; }
    public required string RelativePath { get; init; }
    public required string FileName { get; init; }
    public long SizeBytes { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public string? Container { get; init; }
    public double? DurationSeconds { get; init; }
    public string? VideoCodec { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? AudioCodec { get; init; }
    public bool Interlaced { get; init; }
    public string? ProbeError { get; init; }
    public bool Missing { get; init; }
    public required string Title { get; set; }
    public int? Year { get; set; }
    public required string MediaKind { get; init; }
    public string? ShowTitle { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public string? Overview { get; set; }
    public string? Genres { get; set; }
    public string? Source { get; init; }
    public bool HasPoster { get; set; }
    public required string MatchStatus { get; init; }
    public bool Edited { get; set; }
    public bool HasCustomPoster { get; set; }
    public string? PosterVersion { get; set; }
    public List<PersonTag> People { get; init; } = [];
    public string? DateText { get; set; }
    public string? DateStart { get; set; }
    public string? DateEnd { get; set; }
    public string? DatePrecision { get; set; }
    public bool DateApproximate { get; set; }
    public string? DateOffset { get; set; }
    public string? Location { get; set; }
    public string? FilePath { get; set; }
    public int? Rating { get; set; }
    public bool IsSeries { get; set; }
    public string? SeriesName { get; set; }
}

public sealed record PersonTag(string Id, string Name, string Kind);
