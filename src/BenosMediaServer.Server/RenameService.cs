using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class RenameException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed record RenameFile(string From, string To);

public sealed record RenamePreview(
    string CurrentFileName,
    string NewFileName,
    string Title,
    int? Year,
    List<RenameFile> Files,
    string? Error,
    string? Note,
    bool TitleDiffers,
    string DisplayTitle);

public sealed record RenameInput(
    string? CurrentFileName,
    string? NewFileName,
    List<RenameFile>? Files,
    bool UpdateTitle = false);

public sealed record UndoRenameInput(long HistoryId);

public sealed class RenameService
{
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp" };

    private readonly LibraryStore _library;
    private readonly MetadataStore _metadata;
    private readonly MovieDetailsService _details;
    private readonly LibraryScanService _scanner;
    private readonly PlaybackService _playback;
    private readonly ServerOptions _options;
    private readonly ILogger<RenameService> _logger;

    public RenameService(LibraryStore library, MetadataStore metadata, MovieDetailsService details,
        LibraryScanService scanner, PlaybackService playback, IOptions<ServerOptions> options,
        ILogger<RenameService> logger)
    {
        _library = library;
        _metadata = metadata;
        _details = details;
        _scanner = scanner;
        _playback = playback;
        _options = options.Value;
        _logger = logger;
        using var c = Open();
        Execute(c, null, """
            CREATE TABLE IF NOT EXISTS media_renames (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                item_id TEXT NOT NULL,
                files_json TEXT NOT NULL,
                titles_json TEXT,
                renamed_utc TEXT NOT NULL
            );
            """);
    }

    private sealed record Context(MediaItemRecord Item, LibraryRecord Library, string Source, string Directory);
    private sealed record TitleChange(
        string? PreviousMetadataTitle, int? PreviousMetadataYear, string? PreviousMetadataStatus,
        string? PreviousEditTitle, string NewTitle, int? NewYear);
    private sealed record History(long Id, List<RenameFile> Files, TitleChange? Titles);

    public object State(string id)
    {
        RenamePreview? preview = null;
        string? error = null;
        var details = _details.Get(id);
        if (details is not null)
        {
            try { preview = BuildPreview(id); }
            catch (Exception ex) when (ex is RenameException or IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
            }
        }
        using var c = Open();
        var history = ReadHistory(c, null, id);
        return new
        {
            available = details is not null,
            preview,
            error,
            undo = history is null ? null : new
            {
                historyId = history.Id,
                currentFileName = history.Files[0].To,
                previousFileName = history.Files[0].From,
                files = history.Files.Select(f => new RenameFile(f.To, f.From)).ToList()
            }
        };
    }

    private Context GetContext(string id)
    {
        var item = _library.GetItem(id) ?? throw new RenameException(404, "Video not found.");
        var library = _library.GetLibrary(item.LibraryId) ?? throw new RenameException(404, "Library not found.");
        var display = _metadata.GetLibraryItem(id);
        if (item.Missing || display is null)
            throw new RenameException(409, "This video is missing or has been removed from the library.");
        if (library.Kind != "movies" || display.MediaKind == "homevideo" || display.IsSeries)
            throw new RenameException(400, "Renaming to an online title is available only for movies.");

        var configured = _options.Libraries.FirstOrDefault(l => l.Id == library.Id);
        if (configured is null || !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured.Path)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(library.Path)),
                StringComparison.OrdinalIgnoreCase))
            throw new RenameException(409, "The library folder has changed. Update the library before renaming this file.");

        var source = Resolve(library, item.RelativePath);
        if (!File.Exists(source))
            throw new RenameException(409, "The video file could not be found.");
        CheckLinks(library, source);
        var info = new FileInfo(source);
        if (info.Length != item.SizeBytes || info.LastWriteTimeUtc != item.LastWriteUtc)
            throw new RenameException(409, "The file has changed since the library was scanned. Update the library before renaming it.");
        return new Context(item, library, source, Path.GetDirectoryName(source)!);
    }

    internal static string BuildBaseName(string title, int? year, string oldFileName)
    {
        var clean = Regex.Replace(title.Trim(), @"\s*:\s+", " - ");
        clean = clean.Replace(':', '-').Replace('/', '-').Replace('\\', '-');
        clean = new string(clean.Where(ch => !char.IsControl(ch) && !"<>\"|?*".Contains(ch)).ToArray());
        clean = Regex.Replace(clean, @"\s+", " ").Trim().TrimEnd('.', ' ');
        if (clean.Length == 0 || clean.All(ch => ch == '.'))
            throw new RenameException(400, "The selected title cannot be used as a filename.");

        if (clean.Length > 160)
        {
            var length = char.IsHighSurrogate(clean[159]) ? 159 : 160;
            clean = clean[..length].TrimEnd('.', ' ');
        }

        if (year is int y && !clean.EndsWith($"({y})", StringComparison.Ordinal))
            clean += $" ({y})";

        var part = Regex.Match(Path.GetFileNameWithoutExtension(oldFileName),
            @"(?:^|[\s._-])((?:CD|Disc|Disk)[\s._-]*\d+)$", RegexOptions.IgnoreCase);
        if (part.Success)
        {
            var suffix = part.Groups[1].Value;
            if (!clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                clean += " " + suffix;
        }

        var first = clean.Split('.')[0].Trim();
        if (Regex.IsMatch(first, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase))
            clean = "_" + clean;
        return clean;
    }

    private static string? SidecarSuffix(string name, string videoBase, string videoName)
    {
        var extension = Path.GetExtension(name);
        if (MediaFileScanner.Extensions.Contains(extension))
            return null;

        if (SubtitleExtensions.Contains(extension))
        {
            if (name.Equals(videoBase + extension, StringComparison.OrdinalIgnoreCase))
                return name[videoBase.Length..];
            if (name.StartsWith(videoBase + ".", StringComparison.OrdinalIgnoreCase))
            {
                var middle = name[(videoBase.Length + 1)..^extension.Length];
                if (middle.Equals(Path.GetExtension(videoName).TrimStart('.'), StringComparison.OrdinalIgnoreCase))
                    return name[videoBase.Length..];
                var parts = middle.Split('.');
                if (parts.All(p => Regex.IsMatch(p,
                        @"^(?:[a-z]{2,3}(?:[-_][a-z]{2,4})?|english|french|german|spanish|italian|japanese|korean|chinese|dutch|portuguese|russian|arabic|hindi|forced|sdh|cc|hi|default|full|\d+)$",
                        RegexOptions.IgnoreCase)))
                    return name[videoBase.Length..];
            }
            if (name.StartsWith(videoBase + "_", StringComparison.OrdinalIgnoreCase))
            {
                var middle = name[(videoBase.Length + 1)..^extension.Length];
                if (Regex.IsMatch(middle, @"^(?:[a-z]{2,3}|english|forced|sdh)$", RegexOptions.IgnoreCase))
                    return name[videoBase.Length..];
            }
            return null;
        }

        if (extension.Equals(".nfo", StringComparison.OrdinalIgnoreCase) &&
            name.Equals(videoBase + extension, StringComparison.OrdinalIgnoreCase))
            return name[videoBase.Length..];

        if (ImageExtensions.Contains(extension))
        {
            foreach (var tag in new[] { "", "-poster", "-fanart", "-thumb", "-backdrop", "-banner", "-landscape",
                         "-clearlogo", "-logo", ".poster", ".thumb" })
            {
                if (name.Equals(videoBase + tag + extension, StringComparison.OrdinalIgnoreCase))
                    return name[videoBase.Length..];
            }
        }
        return null;
    }

    public RenamePreview BuildPreview(string id)
    {
        var context = GetContext(id);
        var details = _details.Get(id)
            ?? throw new RenameException(400, "Search online and choose the correct movie before renaming this file.");
        var item = context.Item;
        var current = Path.GetFileName(context.Source);
        var oldBase = Path.GetFileNameWithoutExtension(current);
        var newBase = BuildBaseName(details.Title, details.Year, current);
        var newName = newBase + Path.GetExtension(current);
        var display = _metadata.GetLibraryItem(id)!;

        var files = new List<RenameFile> { new(current, newName) };
        string? note = null;
        if (!string.Equals(current, newName, StringComparison.Ordinal))
        {
            var directoryFiles = Directory.GetFiles(context.Directory);
            var otherVideos = directoryFiles
                .Where(f => MediaFileScanner.Extensions.Contains(Path.GetExtension(f)) &&
                            !string.Equals(f, context.Source, StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName).Select(f => f!).ToList();

            foreach (var path in directoryFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(path);
                var suffix = SidecarSuffix(name, oldBase, current);
                if (suffix is null) continue;

                var belongsToOther = false;
                foreach (var other in otherVideos)
                {
                    var otherBase = Path.GetFileNameWithoutExtension(other);
                    var otherSuffix = SidecarSuffix(name, otherBase, other);
                    if (otherSuffix is null) continue;
                    if (otherBase.Length > oldBase.Length)
                    {
                        belongsToOther = true;
                        break;
                    }
                    if (otherBase.Equals(oldBase, StringComparison.OrdinalIgnoreCase))
                    {
                        var ownFull = name.StartsWith(current + ".", StringComparison.OrdinalIgnoreCase);
                        var otherFull = name.StartsWith(other + ".", StringComparison.OrdinalIgnoreCase);
                        if (otherFull || !ownFull)
                        {
                            belongsToOther = true;
                            if (!otherFull)
                                note = "Some subtitle or artwork files were left unchanged because another video in this folder has the same name.";
                            break;
                        }
                    }
                }
                if (!belongsToOther)
                    files.Add(new RenameFile(name, newBase + suffix));
            }
        }
        else
        {
            files.Clear();
        }

        string? error = null;
        try
        {
            using var c = Open();
            ValidateMoves(c, null, context, files);
        }
        catch (RenameException ex)
        {
            error = ex.Message;
        }

        return new RenamePreview(current, newName, details.Title, details.Year, files, error, note,
            !string.Equals(display.Title, details.Title, StringComparison.Ordinal), display.Title);
    }

    private static string Resolve(LibraryRecord library, string relative)
    {
        if (string.IsNullOrWhiteSpace(library.Path) || string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new RenameException(400, "The video file path is invalid.");
        var root = Path.GetFullPath(library.Path);
        var path = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new RenameException(400, "The video file is outside its library folder.");
        return path;
    }

    private static void CheckLinks(LibraryRecord library, string path)
    {
        var root = Path.GetFullPath(library.Path);
        var current = root;
        foreach (var part in Path.GetRelativePath(root, path).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new RenameException(409, "This video or a related file is stored through a link. Rename it directly in File Explorer.");
        }
    }

    private static void ValidateMoves(SqliteConnection c, SqliteTransaction? t, Context context, List<RenameFile> files)
    {
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            foreach (var name in new[] { file.From, file.To })
            {
                if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name || name.Length > 255)
                    throw new RenameException(400, "The proposed filename is invalid or too long.");
            }
            var source = Path.Combine(context.Directory, file.From);
            var destination = Path.Combine(context.Directory, file.To);
            if (!File.Exists(source))
                throw new RenameException(409, $"The file \"{file.From}\" could not be found.");
            CheckLinks(context.Library, source);
            CheckLinks(context.Library, destination);

            var caseOnly = string.Equals(source, destination, StringComparison.OrdinalIgnoreCase);
            if (!destinations.Add(destination) ||
                (!caseOnly && (File.Exists(destination) || Directory.Exists(destination))))
                throw new RenameException(409, $"A file or folder named \"{file.To}\" already exists in this folder. No files were renamed.");

            if (i == 0)
            {
                var relative = Path.GetRelativePath(context.Library.Path, destination);
                using var command = Command(c, t,
                    "SELECT COUNT(*) FROM media_items WHERE library_id = $library AND id <> $id AND relative_path = $path COLLATE NOCASE",
                    ("$library", context.Item.LibraryId), ("$id", context.Item.Id), ("$path", relative));
                if (Convert.ToInt32(command.ExecuteScalar()) > 0)
                    throw new RenameException(409, $"Another library entry already uses the filename \"{file.To}\". Check Removed videos or choose a different title.");
            }
        }
    }

    public async Task<object> RenameAsync(string id, RenameInput input, CancellationToken ct)
    {
        return await RunWithRetryAsync(() =>
        {
            var context = GetContext(id);
            var preview = BuildPreview(id);
            if (preview.Error is not null)
                throw new RenameException(409, preview.Error);
            if (!string.Equals(input.CurrentFileName, preview.CurrentFileName, StringComparison.Ordinal) ||
                !string.Equals(input.NewFileName, preview.NewFileName, StringComparison.Ordinal) ||
                input.Files is null || !input.Files.SequenceEqual(preview.Files))
                throw new RenameException(409, "The file or its details have changed. Review the proposed filename again.");
            if (preview.Files.Count == 0)
                throw new RenameException(409, "The file already has this name.");

            Perform(context, preview.Files, preview, input.UpdateTitle, null);
            return Result(id, $"File renamed to {preview.NewFileName}.");
        }, ct);
    }

    public async Task<object> UndoAsync(string id, UndoRenameInput input, CancellationToken ct)
    {
        return await RunWithRetryAsync(() =>
        {
            var context = GetContext(id);
            using var c = Open();
            var history = ReadHistory(c, null, id);
            if (history is null || history.Id != input.HistoryId)
                throw new RenameException(409, "This rename can no longer be undone.");
            if (!string.Equals(Path.GetFileName(context.Source), history.Files[0].To, StringComparison.Ordinal))
                throw new RenameException(409, "The filename has changed since this rename.");
            var reverse = history.Files.Select(f => new RenameFile(f.To, f.From)).ToList();
            Perform(context, reverse, null, false, history);
            return Result(id, $"Original filename restored: {reverse[0].To}.");
        }, ct);
    }

    private async Task<object> RunWithRetryAsync(Func<object> action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await _scanner.RunExclusiveAsync(action, ct);
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(300, ct);
            }
        }
    }

    private object Result(string id, string message)
    {
        var item = _metadata.GetLibraryItem(id)!;
        var library = _library.GetLibrary(item.LibraryId);
        if (library is not null)
            item.FilePath = Path.Combine(library.Path, item.RelativePath);
        return new { item, message };
    }

    private void Perform(Context context, List<RenameFile> files, RenamePreview? preview, bool updateTitle, History? undo)
    {
        using var c = Open();
        using var t = c.BeginTransaction();
        var id = context.Item.Id;

        using (var check = Command(c, t, """
            SELECT COUNT(*) FROM media_items i
            WHERE i.id = $id AND i.relative_path = $path AND i.missing = 0
              AND NOT EXISTS (SELECT 1 FROM media_removed r WHERE r.item_id = i.id)
            """, ("$id", id), ("$path", context.Item.RelativePath)))
        {
            if (Convert.ToInt32(check.ExecuteScalar()) != 1)
                throw new RenameException(409, "The library entry has changed. Reopen the movie and try again.");
        }

        ValidateMoves(c, t, context, files);

        if (preview is not null)
        {
            using var selected = Command(c, t, "SELECT details_json FROM movie_details WHERE item_id = $id", ("$id", id));
            var json = selected.ExecuteScalar() as string;
            var details = json is null ? null : JsonSerializer.Deserialize<MovieDetails>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (details is null || details.Title != preview.Title || details.Year != preview.Year)
                throw new RenameException(409, "The selected movie has changed. Review the proposed filename again.");
        }

        var destination = Path.Combine(context.Directory, files[0].To);
        var relative = Path.GetRelativePath(context.Library.Path, destination);
        Execute(c, t, "UPDATE media_items SET relative_path = $path, file_name = $name WHERE id = $id",
            ("$path", relative), ("$name", files[0].To), ("$id", id));

        foreach (var file in files.Skip(1))
        {
            var from = Path.Combine(context.Directory, file.From);
            var to = Path.Combine(context.Directory, file.To);
            foreach (var table in new[] { "media_metadata", "media_edits", "movie_enrichment", "movie_details" })
                Execute(c, t, $"UPDATE {table} SET poster_file = $to WHERE item_id = $id AND poster_file = $from COLLATE NOCASE",
                    ("$to", to), ("$from", from), ("$id", id));
        }

        if (undo is null)
        {
            if (SeriesClassification.LooksLikeEpisode(files[0].To))
                Execute(c, t, """
                    INSERT INTO media_sections (item_id, section, series_name) VALUES ($id, 'movies', NULL)
                    ON CONFLICT(item_id) DO NOTHING
                    """, ("$id", id));

            TitleChange? titles = null;
            if (updateTitle && preview is not null)
            {
                string? previousTitle = null, previousStatus = null, previousEdit = null;
                int? previousYear = null;
                using (var read = Command(c, t, """
                    SELECT m.title, m.year, m.match_status, e.title
                    FROM media_metadata m LEFT JOIN media_edits e ON e.item_id = m.item_id
                    WHERE m.item_id = $id
                    """, ("$id", id)))
                using (var reader = read.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        previousTitle = reader.GetString(0);
                        previousYear = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                        previousStatus = reader.GetString(2);
                        previousEdit = reader.IsDBNull(3) ? null : reader.GetString(3);
                    }
                }
                if (previousStatus == "locked")
                    throw new RenameException(409, "This movie's metadata is locked. Clear the option to update the library title to rename only the file.");

                titles = new TitleChange(previousTitle, previousYear, previousStatus, previousEdit, preview.Title, preview.Year);
                Execute(c, t, """
                    UPDATE media_metadata SET title = $title, year = COALESCE($year, year), match_status = 'matched'
                    WHERE item_id = $id;
                    UPDATE media_edits SET title = $title WHERE item_id = $id;
                    """, ("$title", preview.Title), ("$year", preview.Year), ("$id", id));
            }

            Execute(c, t, """
                INSERT INTO media_renames (item_id, files_json, titles_json, renamed_utc)
                VALUES ($id, $files, $titles, $time)
                """, ("$id", id), ("$files", JsonSerializer.Serialize(files)),
                ("$titles", titles is null ? null : JsonSerializer.Serialize(titles)),
                ("$time", DateTime.UtcNow.ToString("O")));
        }
        else
        {
            if (undo.Titles is { } titles)
            {
                Execute(c, t, """
                    UPDATE media_metadata SET title = $previous,
                        year = CASE WHEN $newYear IS NOT NULL AND year = $newYear THEN $previousYear ELSE year END,
                        match_status = $status
                    WHERE item_id = $id AND title = $new AND match_status <> 'locked' AND $previous IS NOT NULL;
                    UPDATE media_edits SET title = $edit
                    WHERE item_id = $id AND title = $new AND $edit IS NOT NULL;
                    """,
                    ("$previous", titles.PreviousMetadataTitle), ("$newYear", titles.NewYear),
                    ("$previousYear", titles.PreviousMetadataYear), ("$status", titles.PreviousMetadataStatus),
                    ("$new", titles.NewTitle), ("$edit", titles.PreviousEditTitle), ("$id", id));
            }
            Execute(c, t, "DELETE FROM media_renames WHERE id = $history", ("$history", undo.Id));
        }

        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var file in files)
            {
                var from = Path.Combine(context.Directory, file.From);
                var to = Path.Combine(context.Directory, file.To);
                Move(from, to);
                moved.Add((from, to));
            }
            t.Commit();
        }
        catch
        {
            for (var i = moved.Count - 1; i >= 0; i--)
            {
                try { Move(moved[i].To, moved[i].From); }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not restore {File} after a failed rename", moved[i].From);
                }
            }
            throw;
        }

        _playback.MoveCachedCopy(context.Item, context.Source, destination);
    }

    private static void Move(string from, string to)
    {
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(from, to, overwrite: false);
            return;
        }

        var temporary = Path.Combine(Path.GetDirectoryName(from)!, $".{Guid.NewGuid():N}.rename");
        File.Move(from, temporary, overwrite: false);
        try
        {
            File.Move(temporary, to, overwrite: false);
        }
        catch
        {
            File.Move(temporary, from, overwrite: false);
            throw;
        }
    }

    private static History? ReadHistory(SqliteConnection c, SqliteTransaction? t, string id)
    {
        using var command = Command(c, t,
            "SELECT id, files_json, titles_json FROM media_renames WHERE item_id = $id ORDER BY id DESC LIMIT 1",
            ("$id", id));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new History(reader.GetInt64(0),
            JsonSerializer.Deserialize<List<RenameFile>>(reader.GetString(1))!,
            reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<TitleChange>(reader.GetString(2)));
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _library.DatabasePath,
            Pooling = false
        }.ToString());
        c.Open();
        return c;
    }

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction? t, string sql,
        params (string Name, object? Value)[] values)
    {
        var command = c.CreateCommand();
        command.Transaction = t;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection c, SqliteTransaction? t, string sql,
        params (string Name, object? Value)[] values)
    {
        using var command = Command(c, t, sql, values);
        command.ExecuteNonQuery();
    }
}

public static class RenameEndpoints
{
    public static void MapRenameEndpoints(this WebApplication app)
    {
        app.MapGet("/api/library/items/{id}/rename", (string id, RenameService service) =>
            Handle(() => Task.FromResult(service.State(id))));

        app.MapPost("/api/library/items/{id}/rename",
            (string id, RenameInput input, HttpContext context, RenameService service) =>
                context.Request.Headers["X-Benos-Request"] != "1"
                    ? Task.FromResult<IResult>(Results.StatusCode(StatusCodes.Status403Forbidden))
                    : Handle(() => service.RenameAsync(id, input, context.RequestAborted)));

        app.MapPost("/api/library/items/{id}/rename/undo",
            (string id, UndoRenameInput input, HttpContext context, RenameService service) =>
                context.Request.Headers["X-Benos-Request"] != "1"
                    ? Task.FromResult<IResult>(Results.StatusCode(StatusCodes.Status403Forbidden))
                    : Handle(() => service.UndoAsync(id, input, context.RequestAborted)));
    }

    private static async Task<IResult> Handle(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (RenameException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Json(new { error = $"Could not rename the file. It may be playing or open in another program. {ex.Message}" },
                statusCode: 409);
        }
        catch (SqliteException)
        {
            return Results.Json(new { error = "The library database could not save the filename change." }, statusCode: 409);
        }
    }
}
