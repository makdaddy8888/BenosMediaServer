using Microsoft.Data.Sqlite;

namespace BenosMediaServer.Server;

public sealed record RemovalInput(string? Mode);
public sealed record RemovedVideo(string Id, string Title, string FileName, string FilePath, string LibraryName,
    long SizeBytes, string Mode, string RemovedUtc);

public sealed class RemovalService(LibraryStore library, PlaybackService playback, ILogger<RemovalService> logger)
{
    public const string TrashFolder = ".BenosMediaServer-Trash";
    private readonly object _gate = new();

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

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string? GetMode(SqliteConnection connection, SqliteTransaction? transaction, string id)
    {
        using var command = Command(connection, transaction, "SELECT mode FROM media_removed WHERE item_id = $id;", ("$id", id));
        return command.ExecuteScalar() as string;
    }

    private static void UpdateCount(SqliteConnection connection, SqliteTransaction transaction, string libraryId, int delta)
    {
        using var command = Command(connection, transaction,
            "UPDATE libraries SET item_count = MAX(0, item_count + $delta) WHERE id = $library;",
            ("$delta", delta), ("$library", libraryId));
        command.ExecuteNonQuery();
    }

    private static string Resolve(LibraryRecord lib, string relative)
    {
        if (string.IsNullOrWhiteSpace(lib.Path) || string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidOperationException("The video file path is invalid.");
        var root = Path.GetFullPath(lib.Path);
        var path = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The video file is outside its library folder.");
        return path;
    }

    private static string TrashDirectory(LibraryRecord lib, MediaItemRecord item)
    {
        if (item.Id.Length == 0 || item.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new InvalidOperationException("The video identifier is invalid.");
        return Resolve(lib, Path.Combine(TrashFolder, item.Id));
    }

    private static string TrashPath(LibraryRecord lib, MediaItemRecord item) =>
        Path.Combine(TrashDirectory(lib, item), Path.GetFileName(item.RelativePath));

    private static void CheckLinks(LibraryRecord lib, string path)
    {
        var root = Path.GetFullPath(lib.Path);
        var current = root;
        foreach (var part in Path.GetRelativePath(root, path).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
                throw new InvalidOperationException("This video is stored through a linked folder or file. Manage it directly in File Explorer.");
        }
    }

    public async Task<IResult> RemoveAsync(string id, string? mode, bool fromRemovedList = false)
    {
        if (mode is not ("hide" or "trash" or "permanent") || (fromRemovedList && mode == "hide"))
            return Results.BadRequest(new { error = "Choose whether to remove the video from the list or delete the file." });

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                lock (_gate)
                    return Remove(id, mode, fromRemovedList);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 6)
                {
                    await Task.Delay(300);
                    continue;
                }
                logger.LogWarning(ex, "Could not remove video {ItemId}", id);
                return Results.Conflict(new { error = $"Could not delete the video file. {ex.Message}" });
            }
            catch (SqliteException ex)
            {
                logger.LogError(ex, "Database error while removing video {ItemId}", id);
                return Results.Conflict(new { error = "The library database could not save this change. Check Removed videos before trying again." });
            }
        }
    }

    private IResult Remove(string id, string mode, bool fromRemovedList)
    {
        var item = library.GetItem(id);
        var lib = item is null ? null : library.GetLibrary(item.LibraryId);
        if (item is null || lib is null)
            return Results.NotFound();

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var previous = GetMode(connection, transaction, id);
        if (fromRemovedList)
        {
            if (previous is not ("hidden" or "trash"))
                return Results.Conflict(new { error = "This removed video cannot be deleted again." });
        }
        else if (previous is not null)
        {
            return Results.Conflict(new { error = "This video has already been removed." });
        }

        string? source = null;
        string? trash = null;
        if (mode != "hide")
        {
            var original = Resolve(lib, item.RelativePath);
            if (!MediaFileScanner.Extensions.Contains(Path.GetExtension(original)))
                throw new InvalidOperationException("This file is not a supported video file.");
            if (!Directory.Exists(lib.Path))
                throw new InvalidOperationException("The library drive is unavailable. The video was not deleted.");

            trash = TrashPath(lib, item);
            source = previous == "trash" ? trash : original;
            CheckLinks(lib, source);
            CheckLinks(lib, trash);
            if (!File.Exists(source))
                throw new InvalidOperationException("The video file could not be found. You can remove the video from the list without deleting a file.");

            var info = new FileInfo(source);
            if (previous != "trash" &&
                (info.Length != item.SizeBytes || info.LastWriteTimeUtc != item.LastWriteUtc))
                throw new InvalidOperationException("The file has changed since the library was scanned. Update the library before deleting it.");
            if (mode == "trash" && (File.Exists(trash) || Directory.Exists(trash)))
                throw new InvalidOperationException("A file with this name already exists in the media server trash.");
        }

        var storedMode = mode switch
        {
            "hide" => "hidden",
            "trash" => "trash",
            _ => "purged"
        };

        using (var save = Command(connection, transaction, """
            INSERT INTO media_removed (item_id, mode, removed_utc) VALUES ($id, $mode, $time)
            ON CONFLICT(item_id) DO UPDATE SET mode = excluded.mode, removed_utc = excluded.removed_utc;
            SELECT missing FROM media_items WHERE id = $id;
            """, ("$id", id), ("$mode", storedMode), ("$time", DateTime.UtcNow.ToString("O"))))
        {
            var missing = Convert.ToInt32(save.ExecuteScalar());
            if (missing == 0)
                UpdateCount(connection, transaction, item.LibraryId, -1);
        }
        using (var hide = Command(connection, transaction, "UPDATE media_items SET missing = 1 WHERE id = $id;", ("$id", id)))
            hide.ExecuteNonQuery();

        var moved = false;
        try
        {
            if (mode == "trash")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(trash!)!);
                File.Move(source!, trash!, overwrite: false);
                moved = true;
            }
            else if (mode == "permanent")
            {
                File.Delete(source!);
            }
            transaction.Commit();
        }
        catch
        {
            if (moved)
            {
                try
                {
                    File.Move(trash!, source!, overwrite: false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not return video {ItemId} from trash", id);
                }
            }
            throw;
        }

        if (mode == "permanent")
        {
            playback.DeleteCachedCopies(item, lib);
            if (previous == "trash")
                CleanTrashDirectory(lib, item);
        }
        return Results.Ok(new { removed = true, mode });
    }

    public List<RemovedVideo> List()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT i.id, COALESCE(e.title, m.title), i.file_name, l.path, i.relative_path,
                   l.name, i.size_bytes, r.mode, r.removed_utc
            FROM media_removed r
            JOIN media_items i ON i.id = r.item_id
            JOIN libraries l ON l.id = i.library_id
            LEFT JOIN media_metadata m ON m.item_id = i.id
            LEFT JOIN media_edits e ON e.item_id = i.id
            ORDER BY r.removed_utc DESC;
            """);
        using var reader = command.ExecuteReader();
        var result = new List<RemovedVideo>();
        while (reader.Read())
            result.Add(new RemovedVideo(reader.GetString(0),
                reader.IsDBNull(1) ? FilenameParser.CleanTitle(Path.GetFileNameWithoutExtension(reader.GetString(2))) : reader.GetString(1),
                reader.GetString(2),
                Path.Combine(reader.GetString(3), reader.GetString(4)), reader.GetString(5),
                reader.GetInt64(6), reader.GetString(7), reader.GetString(8)));
        return result;
    }

    public IResult Restore(string id)
    {
        lock (_gate)
        {
            var item = library.GetItem(id);
            var lib = item is null ? null : library.GetLibrary(item.LibraryId);
            if (item is null || lib is null)
                return Results.NotFound();

            var moved = false;
            string? original = null;
            string? trash = null;
            try
            {
                using var connection = Open();
                using var transaction = connection.BeginTransaction();
                var mode = GetMode(connection, transaction, id);
                if (mode is null)
                    return Results.NotFound();

                original = Resolve(lib, item.RelativePath);
                trash = TrashPath(lib, item);
                if (!Directory.Exists(lib.Path))
                    throw new InvalidOperationException("The library drive is unavailable.");
                CheckLinks(lib, original);
                CheckLinks(lib, trash);

                var fromTrash = mode == "trash" && File.Exists(trash);
                if (fromTrash && (File.Exists(original) || Directory.Exists(original)))
                    throw new InvalidOperationException("Another file now exists in the original location. Move that file before restoring this video.");
                if (!fromTrash && !File.Exists(original))
                    throw new InvalidOperationException("The video file is not in its original location, so it cannot be restored.");

                using (var command = Command(connection, transaction, "DELETE FROM media_removed WHERE item_id = $id;", ("$id", id)))
                    command.ExecuteNonQuery();
                using (var command = Command(connection, transaction, "SELECT missing FROM media_items WHERE id = $id;", ("$id", id)))
                {
                    if (Convert.ToInt32(command.ExecuteScalar()) == 1)
                        UpdateCount(connection, transaction, item.LibraryId, 1);
                }
                using (var command = Command(connection, transaction, "UPDATE media_items SET missing = 0 WHERE id = $id;", ("$id", id)))
                    command.ExecuteNonQuery();

                if (fromTrash)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                    File.Move(trash, original, overwrite: false);
                    moved = true;
                }
                transaction.Commit();
                if (fromTrash)
                    CleanTrashDirectory(lib, item);
                return Results.Ok(new { restored = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
            {
                if (moved)
                {
                    try
                    {
                        File.Move(original!, trash!, overwrite: false);
                    }
                    catch (Exception rollback)
                    {
                        logger.LogError(rollback, "Could not return video {ItemId} to trash", id);
                    }
                }
                logger.LogWarning(ex, "Could not restore video {ItemId}", id);
                return Results.Conflict(new { error = ex is SqliteException ? "The library database could not restore this video." : ex.Message });
            }
        }
    }

    private void CleanTrashDirectory(LibraryRecord lib, MediaItemRecord item)
    {
        try
        {
            var directory = TrashDirectory(lib, item);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
            var parent = Path.GetDirectoryName(directory)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove empty trash folder");
        }
    }
}

public static class RemovalEndpoints
{
    public static void MapRemovalEndpoints(this WebApplication app)
    {
        app.MapGet("/api/removed", (RemovalService removal) => Results.Ok(removal.List()));
        app.MapPost("/api/library/items/{id}/remove", async (string id, RemovalInput input,
            HttpContext context, RemovalService removal) =>
        {
            if (context.Request.Headers["X-Benos-Request"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await removal.RemoveAsync(id, input.Mode);
        });
        app.MapPost("/api/removed/{id}/delete", async (string id, RemovalInput input,
            HttpContext context, RemovalService removal) =>
        {
            if (context.Request.Headers["X-Benos-Request"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await removal.RemoveAsync(id, input.Mode, fromRemovedList: true);
        });
        app.MapPost("/api/removed/{id}/restore", (string id, HttpContext context, RemovalService removal) =>
        {
            if (context.Request.Headers["X-Benos-Request"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return removal.Restore(id);
        });
    }
}
