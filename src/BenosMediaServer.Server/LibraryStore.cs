using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class LibraryStore
{
    private readonly string _connectionString;

    public LibraryStore(IOptions<ServerOptions> options, IHostEnvironment environment)
    {
        var dataDirectory = Path.IsPathRooted(options.Value.DataDirectory)
            ? options.Value.DataDirectory
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, options.Value.DataDirectory));
        LocalSecurity.SecureDirectory(dataDirectory);
        DataDirectory = dataDirectory;
        ToolPath.SetManagedDirectory(Path.Combine(dataDirectory, "tools", "ffmpeg"));
        ArtworkDirectory = Path.Combine(dataDirectory, "artwork");
        Directory.CreateDirectory(ArtworkDirectory);
        DatabasePath = Path.Combine(dataDirectory, "library.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false
        }.ToString();
        EnsureSchema();
    }

    public string DataDirectory { get; }
    public string ArtworkDirectory { get; }
    public string DatabasePath { get; }

    public IReadOnlyList<LibraryRecord> GetLibraries()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, kind, path, available, last_scan_utc, item_count
            FROM libraries
            ORDER BY name;
            """;
        using var reader = command.ExecuteReader();
        var results = new List<LibraryRecord>();
        while (reader.Read())
        {
            results.Add(ReadLibrary(reader));
        }

        return results;
    }

    public IReadOnlyList<MediaItemRecord> GetItems(string? libraryId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, library_id, relative_path, file_name, size_bytes, last_write_utc,
                   container, duration_seconds, video_codec, width, height, audio_codec,
                   interlaced, probe_error, missing
            FROM media_items
            WHERE ($libraryId IS NULL OR library_id = $libraryId)
            ORDER BY file_name;
            """;
        command.Parameters.AddWithValue("$libraryId", (object?)libraryId ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var results = new List<MediaItemRecord>();
        while (reader.Read())
        {
            results.Add(ReadItem(reader));
        }

        return results;
    }

    public LibraryRecord? GetLibrary(string libraryId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, kind, path, available, last_scan_utc, item_count
            FROM libraries
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", libraryId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadLibrary(reader) : null;
    }

    public MediaItemRecord? GetItem(string itemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, library_id, relative_path, file_name, size_bytes, last_write_utc,
                   container, duration_seconds, video_codec, width, height, audio_codec,
                   interlaced, probe_error, missing
            FROM media_items
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", itemId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : null;
    }

    public MediaItemRecord? FindItem(string libraryId, string relativePath)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, library_id, relative_path, file_name, size_bytes, last_write_utc,
                   container, duration_seconds, video_codec, width, height, audio_codec,
                   interlaced, probe_error, missing
            FROM media_items
            WHERE library_id = $libraryId AND relative_path = $relativePath;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$relativePath", relativePath);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : null;
    }

    public void UpsertLibrary(LibraryRecord library)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO libraries (id, name, kind, path, available, last_scan_utc, item_count)
            VALUES ($id, $name, $kind, $path, $available, $lastScanUtc, $itemCount)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                kind = excluded.kind,
                path = excluded.path,
                available = excluded.available,
                last_scan_utc = excluded.last_scan_utc,
                item_count = excluded.item_count;
            """;
        command.Parameters.AddWithValue("$id", library.Id);
        command.Parameters.AddWithValue("$name", library.Name);
        command.Parameters.AddWithValue("$kind", library.Kind);
        command.Parameters.AddWithValue("$path", library.Path);
        command.Parameters.AddWithValue("$available", library.Available ? 1 : 0);
        command.Parameters.AddWithValue("$lastScanUtc", (object?)library.LastScanUtc?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$itemCount", library.ItemCount);
        command.ExecuteNonQuery();
    }

    public void UpsertItem(MediaItemRecord item)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO media_items (
                id, library_id, relative_path, file_name, size_bytes, last_write_utc,
                container, duration_seconds, video_codec, width, height, audio_codec,
                interlaced, probe_error, missing)
            VALUES (
                $id, $libraryId, $relativePath, $fileName, $sizeBytes, $lastWriteUtc,
                $container, $durationSeconds, $videoCodec, $width, $height, $audioCodec,
                $interlaced, $probeError, $missing)
            ON CONFLICT(library_id, relative_path) DO UPDATE SET
                file_name = excluded.file_name,
                size_bytes = excluded.size_bytes,
                last_write_utc = excluded.last_write_utc,
                container = excluded.container,
                duration_seconds = excluded.duration_seconds,
                video_codec = excluded.video_codec,
                width = excluded.width,
                height = excluded.height,
                audio_codec = excluded.audio_codec,
                interlaced = excluded.interlaced,
                probe_error = excluded.probe_error,
                missing = excluded.missing;
            """;
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$libraryId", item.LibraryId);
        command.Parameters.AddWithValue("$relativePath", item.RelativePath);
        command.Parameters.AddWithValue("$fileName", item.FileName);
        command.Parameters.AddWithValue("$sizeBytes", item.SizeBytes);
        command.Parameters.AddWithValue("$lastWriteUtc", item.LastWriteUtc.ToString("O"));
        command.Parameters.AddWithValue("$container", (object?)item.Container ?? DBNull.Value);
        command.Parameters.AddWithValue("$durationSeconds", (object?)item.DurationSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$videoCodec", (object?)item.VideoCodec ?? DBNull.Value);
        command.Parameters.AddWithValue("$width", (object?)item.Width ?? DBNull.Value);
        command.Parameters.AddWithValue("$height", (object?)item.Height ?? DBNull.Value);
        command.Parameters.AddWithValue("$audioCodec", (object?)item.AudioCodec ?? DBNull.Value);
        command.Parameters.AddWithValue("$interlaced", item.Interlaced ? 1 : 0);
        command.Parameters.AddWithValue("$probeError", (object?)item.ProbeError ?? DBNull.Value);
        command.Parameters.AddWithValue("$missing", item.Missing ? 1 : 0);
        command.ExecuteNonQuery();
    }

    public void MarkMissingItems(string libraryId, IReadOnlyCollection<string> presentRelativePaths)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var reset = connection.CreateCommand())
        {
            reset.Transaction = transaction;
            reset.CommandText = "UPDATE media_items SET missing = 0 WHERE library_id = $libraryId;";
            reset.Parameters.AddWithValue("$libraryId", libraryId);
            reset.ExecuteNonQuery();
        }

        var existingPaths = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.Transaction = transaction;
            list.CommandText = "SELECT relative_path FROM media_items WHERE library_id = $libraryId;";
            list.Parameters.AddWithValue("$libraryId", libraryId);
            using var reader = list.ExecuteReader();
            while (reader.Read())
            {
                existingPaths.Add(reader.GetString(0));
            }
        }

        foreach (var relativePath in existingPaths)
        {
            if (presentRelativePaths.Contains(relativePath, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText =
                """
                UPDATE media_items
                SET missing = 1
                WHERE library_id = $libraryId AND relative_path = $relativePath;
                """;
            mark.Parameters.AddWithValue("$libraryId", libraryId);
            mark.Parameters.AddWithValue("$relativePath", relativePath);
            mark.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public HashSet<string> GetRemovedItemIds(string libraryId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.item_id FROM media_removed r
            JOIN media_items i ON i.id = r.item_id
            WHERE i.library_id = $libraryId;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        using var reader = command.ExecuteReader();
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }

    private void EnsureSchema()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS schema_info (
                version INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS libraries (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                kind TEXT NOT NULL,
                path TEXT NOT NULL,
                available INTEGER NOT NULL,
                last_scan_utc TEXT,
                item_count INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS media_items (
                id TEXT PRIMARY KEY,
                library_id TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                file_name TEXT NOT NULL,
                size_bytes INTEGER NOT NULL,
                last_write_utc TEXT NOT NULL,
                container TEXT,
                duration_seconds REAL,
                video_codec TEXT,
                width INTEGER,
                height INTEGER,
                audio_codec TEXT,
                interlaced INTEGER NOT NULL DEFAULT 0,
                probe_error TEXT,
                missing INTEGER NOT NULL DEFAULT 0,
                UNIQUE(library_id, relative_path)
            );
            """;
        command.ExecuteNonQuery();

        using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "SELECT COUNT(*) FROM schema_info;";
        var count = Convert.ToInt32(versionCommand.ExecuteScalar());
        if (count == 0)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO schema_info (version) VALUES (1);";
            insert.ExecuteNonQuery();
        }

        MigrateToVersion2(connection);
        using var edits = connection.CreateCommand();
        edits.CommandText =
            """
            BEGIN;
            CREATE TABLE IF NOT EXISTS media_edits (
                item_id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                year INTEGER,
                overview TEXT,
                genres TEXT,
                show_title TEXT,
                season INTEGER,
                episode INTEGER,
                poster_file TEXT,
                updated_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS people (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL COLLATE NOCASE,
                kind TEXT NOT NULL CHECK (kind IN ('person', 'pet')),
                UNIQUE (name, kind)
            );
            CREATE TABLE IF NOT EXISTS media_people (
                item_id TEXT NOT NULL,
                person_id TEXT NOT NULL,
                PRIMARY KEY (item_id, person_id)
            );
            CREATE INDEX IF NOT EXISTS ix_media_people_person ON media_people(person_id);
            UPDATE schema_info SET version = 3 WHERE version < 3;
            COMMIT;
            """;
        edits.ExecuteNonQuery();
        MigrateToVersion4(connection);
        using var locations = connection.CreateCommand();
        using var locationTransaction = connection.BeginTransaction();
        locations.Transaction = locationTransaction;
        locations.CommandText = "SELECT version FROM schema_info LIMIT 1;";
        if (Convert.ToInt32(locations.ExecuteScalar()) < 5)
        {
            locations.CommandText =
                """
                ALTER TABLE media_edits ADD COLUMN location TEXT;
                ALTER TABLE media_edits ADD COLUMN location_overridden INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE IF NOT EXISTS media_locations (
                    item_id TEXT PRIMARY KEY,
                    location TEXT,
                    size_bytes INTEGER NOT NULL,
                    last_write_utc TEXT NOT NULL
                );
                UPDATE schema_info SET version = 5;
                """;
            locations.ExecuteNonQuery();
        }
        locationTransaction.Commit();

        using var movies = connection.CreateCommand();
        movies.CommandText = """
            CREATE TABLE IF NOT EXISTS media_removed (
                item_id TEXT PRIMARY KEY,
                mode TEXT NOT NULL CHECK (mode IN ('hidden', 'trash', 'purged')),
                removed_utc TEXT NOT NULL
            );
            CREATE TRIGGER IF NOT EXISTS keep_removed_media_hidden
            AFTER UPDATE OF missing ON media_items
            WHEN NEW.missing = 0 AND EXISTS (SELECT 1 FROM media_removed WHERE item_id = NEW.id)
            BEGIN
                UPDATE media_items SET missing = 1 WHERE id = NEW.id;
            END;
            CREATE TABLE IF NOT EXISTS media_sections (
                item_id TEXT PRIMARY KEY,
                section TEXT NOT NULL CHECK (section IN ('movies', 'series')),
                series_name TEXT
            );
            CREATE TABLE IF NOT EXISTS media_ratings (
                item_id TEXT PRIMARY KEY,
                rating INTEGER NOT NULL CHECK (rating BETWEEN 1 AND 5)
            );
            CREATE TABLE IF NOT EXISTS media_progress (
                item_id TEXT PRIMARY KEY,
                position REAL NOT NULL,
                duration REAL NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS movie_enrichment (
                item_id TEXT PRIMARY KEY,
                genres TEXT,
                poster_file TEXT,
                completed INTEGER NOT NULL DEFAULT 0,
                updated_utc TEXT NOT NULL
            );
            """;
        movies.ExecuteNonQuery();
    }

    private static void MigrateToVersion4(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var versionCommand = connection.CreateCommand();
        versionCommand.Transaction = transaction;
        versionCommand.CommandText = "SELECT version FROM schema_info LIMIT 1;";
        if (Convert.ToInt32(versionCommand.ExecuteScalar()) >= 4)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            ALTER TABLE media_edits ADD COLUMN date_text TEXT;
            ALTER TABLE media_edits ADD COLUMN date_start TEXT;
            ALTER TABLE media_edits ADD COLUMN date_end TEXT;
            ALTER TABLE media_edits ADD COLUMN date_precision TEXT;
            ALTER TABLE media_edits ADD COLUMN date_approximate INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE media_edits ADD COLUMN date_offset TEXT;
            CREATE INDEX IF NOT EXISTS ix_media_edits_date_start ON media_edits(date_start);
            """;
        command.ExecuteNonQuery();

        var existing = new List<(string Id, int Year)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT item_id, year FROM media_edits WHERE year IS NOT NULL;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                existing.Add((reader.GetString(0), reader.GetInt32(1)));
            }
        }

        foreach (var (id, year) in existing)
        {
            var date = FlexibleDateParser.Parse(year.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE media_edits
                SET date_text = $text, date_start = $start, date_end = $end, date_precision = $precision
                WHERE item_id = $id;
                """;
            update.Parameters.AddWithValue("$text", year.ToString(System.Globalization.CultureInfo.InvariantCulture));
            update.Parameters.AddWithValue("$start", (object?)date.Start ?? DBNull.Value);
            update.Parameters.AddWithValue("$end", (object?)date.End ?? DBNull.Value);
            update.Parameters.AddWithValue("$precision", date.Precision);
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }

        command.CommandText = "UPDATE schema_info SET version = 4;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateToVersion2(SqliteConnection connection)
    {
        using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "SELECT version FROM schema_info LIMIT 1;";
        var version = Convert.ToInt32(versionCommand.ExecuteScalar());
        if (version >= 2)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS media_metadata (
                item_id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                year INTEGER,
                media_kind TEXT NOT NULL,
                show_title TEXT,
                season INTEGER,
                episode INTEGER,
                overview TEXT,
                genres TEXT,
                source TEXT,
                source_id TEXT,
                poster_file TEXT,
                match_status TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            UPDATE schema_info SET version = 2;
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static LibraryRecord ReadLibrary(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Name = reader.GetString(1),
        Kind = reader.GetString(2),
        Path = reader.GetString(3),
        Available = reader.GetInt32(4) == 1,
        LastScanUtc = reader.IsDBNull(5) ? null : DateTime.Parse(reader.GetString(5), null, System.Globalization.DateTimeStyles.RoundtripKind),
        ItemCount = reader.GetInt32(6)
    };

    private static MediaItemRecord ReadItem(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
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
        Missing = reader.GetInt32(14) == 1
    };
}

public sealed class LibraryRecord
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public required string Path { get; init; }
    public bool Available { get; init; }
    public DateTime? LastScanUtc { get; init; }
    public int ItemCount { get; set; }
    public int SeriesCount { get; set; }
}

public sealed class MediaItemRecord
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
}
