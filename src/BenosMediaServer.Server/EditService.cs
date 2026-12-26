using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed record RatingInput(int? Rating);
public sealed record PersonInput(string? Id, string? Name, string? Kind);
public sealed record PersonSummary(string Id, string Name, string Kind, int VideoCount, string? CoverItemId, string? CoverVersion);

public sealed class EditValidationException(string message) : Exception(message);

public sealed class EditService
{
    private const int MaxImageBytes = 10 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly LibraryStore _library;
    private readonly MetadataStore _metadata;
    private readonly ServerOptions _options;
    private readonly ILogger<EditService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _customDirectory;

    public EditService(LibraryStore library, MetadataStore metadata, IOptions<ServerOptions> options, ILogger<EditService> logger)
    {
        _library = library;
        _metadata = metadata;
        _options = options.Value;
        _logger = logger;
        _customDirectory = Path.Combine(library.ArtworkDirectory, "custom");
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _library.DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    public List<PersonSummary> GetPeople()
    {
        using var connection = Open();
        using var command = Command(connection, null,
            """
            SELECT p.id, p.name, p.kind,
                   (SELECT COUNT(*) FROM media_people mp JOIN media_items i ON i.id = mp.item_id
                    WHERE mp.person_id = p.id AND i.missing = 0),
                   (SELECT i.id FROM media_people mp JOIN media_items i ON i.id = mp.item_id
                    WHERE mp.person_id = p.id AND i.missing = 0 ORDER BY i.file_name, i.id LIMIT 1)
            FROM people p
            ORDER BY p.name COLLATE NOCASE;
            """);
        var rows = new List<(string Id, string Name, string Kind, int Count, string? Cover)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        return rows.Select(row => new PersonSummary(row.Id, row.Name, row.Kind, row.Count, row.Cover,
            row.Cover is null ? null : _metadata.GetLibraryItem(row.Cover)?.PosterVersion)).ToList();
    }

    private static (string Name, string Kind) ValidatePerson(PersonInput input)
    {
        var name = input.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
        {
            throw new EditValidationException("Enter a name between 1 and 100 characters.");
        }
        if (input.Kind is not ("person" or "pet"))
        {
            throw new EditValidationException("Choose person or pet.");
        }
        return (name, input.Kind);
    }

    public PersonTag CreatePerson(PersonInput input)
    {
        var (name, kind) = ValidatePerson(input);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var person = FindOrCreatePerson(connection, transaction, name, kind);
        transaction.Commit();
        return person;
    }

    private static PersonTag FindOrCreatePerson(SqliteConnection connection, SqliteTransaction transaction, string name, string kind)
    {
        using (var find = Command(connection, transaction,
            "SELECT id, name, kind FROM people WHERE name = $name COLLATE NOCASE AND kind = $kind;",
            ("$name", name), ("$kind", kind)))
        using (var reader = find.ExecuteReader())
        {
            if (reader.Read())
            {
                return new PersonTag(reader.GetString(0), reader.GetString(1), reader.GetString(2));
            }
        }

        var id = Guid.NewGuid().ToString("N");
        Execute(connection, transaction, "INSERT INTO people (id, name, kind) VALUES ($id, $name, $kind);",
            ("$id", id), ("$name", name), ("$kind", kind));
        return new PersonTag(id, name, kind);
    }

    public bool UpdatePerson(string id, PersonInput input)
    {
        var (name, kind) = ValidatePerson(input);
        using var connection = Open();
        try
        {
            return Execute(connection, null, "UPDATE people SET name = $name, kind = $kind WHERE id = $id;",
                ("$id", id), ("$name", name), ("$kind", kind)) > 0;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new EditValidationException("A person or pet with that name already exists in this category.");
        }
    }

    public bool DeletePerson(string id)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "DELETE FROM media_people WHERE person_id = $id;", ("$id", id));
        var deleted = Execute(connection, transaction, "DELETE FROM people WHERE id = $id;", ("$id", id)) > 0;
        transaction.Commit();
        return deleted;
    }

    public async Task<LibraryItemDto?> SaveAsync(string id, IFormCollection form, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        string? generated = null;
        var committed = false;
        try
        {
            var item = _metadata.GetLibraryItem(id);
            var media = _library.GetItem(id);
            if (item is null || media is null)
            {
                return null;
            }

            var title = Text(form, "title", 300);
            if (title is null)
            {
                throw new EditValidationException("Enter a title for the video.");
            }
            FlexibleDate date;
            if (form.ContainsKey("date"))
            {
                var dateText = form["date"].ToString();
                if (dateText.Length > 500)
                {
                    throw new EditValidationException("The date must be 500 characters or fewer.");
                }
                date = FlexibleDateParser.Parse(dateText);
            }
            else
            {
                var legacyYear = Number(form, "year", 1, 9999);
                date = FlexibleDateParser.Parse(legacyYear?.ToString(CultureInfo.InvariantCulture));
            }
            var year = date.Year;
            var overview = Text(form, "overview", 10000);
            var genres = Text(form, "genres", 500);
            var location = Text(form, "location", 500);
            var locationOverridden = form.ContainsKey("location");
            var isEpisode = item.MediaKind == "episode";
            var showTitle = isEpisode ? Text(form, "showTitle", 300) : item.ShowTitle;
            var season = isEpisode ? Number(form, "season", 0, 9999) : item.Season;
            var episode = isEpisode ? Number(form, "episode", 0, 9999) : item.Episode;

            List<PersonInput> people;
            try
            {
                people = JsonSerializer.Deserialize<List<PersonInput>>(form["people"].ToString(), JsonOptions)
                    ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new EditValidationException("The list of people and pets is invalid.");
            }
            if (people.Count > 100 || people.Any(person => person is null))
            {
                throw new EditValidationException("A video can have up to 100 people and pets.");
            }
            foreach (var person in people)
            {
                if (string.IsNullOrWhiteSpace(person.Id))
                {
                    ValidatePerson(person);
                }
            }

            var previousPoster = _metadata.GetCustomPoster(id);
            var poster = previousPoster;
            var imageMode = form["imageMode"].ToString();
            switch (imageMode)
            {
                case "":
                case "keep":
                    break;
                case "restore":
                    poster = null;
                    break;
                case "upload":
                {
                    var file = form.Files.GetFile("image");
                    if (file is null || file.Length == 0)
                    {
                        throw new EditValidationException("Choose an image to upload.");
                    }
                    if (file.Length > MaxImageBytes)
                    {
                        throw new EditValidationException("The image must be 10 MB or smaller.");
                    }

                    Directory.CreateDirectory(_customDirectory);
                    var upload = Path.Combine(_customDirectory, Guid.NewGuid().ToString("N") + ".upload");
                    try
                    {
                        await using (var stream = File.Create(upload))
                        {
                            await file.CopyToAsync(stream, cancellationToken);
                        }

                        var header = new byte[12];
                        int read;
                        await using (var stream = File.OpenRead(upload))
                        {
                            read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
                        }

                        string? format = null;
                        if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
                            format = "jpeg_pipe";
                        else if (read >= 8 && header.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                            format = "png_pipe";
                        else if (read >= 12 && System.Text.Encoding.ASCII.GetString(header, 0, 4) == "RIFF"
                                 && System.Text.Encoding.ASCII.GetString(header, 8, 4) == "WEBP")
                            format = "webp_pipe";

                        if (format is null)
                        {
                            throw new EditValidationException("Choose a JPEG, PNG, or WebP image.");
                        }

                        generated = NewImagePath();
                        await RenderImageAsync(["-f", format, "-i", upload], generated, cancellationToken);
                        poster = generated;
                    }
                    finally
                    {
                        TryDelete(upload);
                    }
                    break;
                }
                case "frame":
                {
                    if (!double.TryParse(form["frameTime"].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var time)
                        || !double.IsFinite(time) || time < 0
                        || (item.DurationSeconds is double duration && time > duration))
                    {
                        throw new EditValidationException("Choose a valid time within the video.");
                    }
                    if (item.DurationSeconds is double length && length > 0)
                    {
                        time = Math.Min(time, Math.Max(0, length - 0.5));
                    }

                    var library = _library.GetLibrary(media.LibraryId);
                    var path = library is null ? null : MediaPathResolver.ResolveExistingFile(library, media);
                    if (path is null)
                    {
                        throw new EditValidationException("The video file is unavailable, so a frame cannot be captured.");
                    }

                    generated = NewImagePath();
                    await RenderImageAsync(
                        ["-ss", time.ToString("0.###", CultureInfo.InvariantCulture), "-i", path],
                        generated, cancellationToken);
                    poster = generated;
                    break;
                }
                default:
                    throw new EditValidationException("The selected image option is invalid.");
            }

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction())
            {
                Execute(connection, transaction,
                    """
                    INSERT INTO media_edits (item_id, title, year, overview, genres, show_title, season, episode, poster_file, updated_utc,
                                             date_text, date_start, date_end, date_precision, date_approximate, date_offset)
                    VALUES ($id, $title, $year, $overview, $genres, $show, $season, $episode, $poster, $updated,
                            $dateText, $dateStart, $dateEnd, $datePrecision, $dateApproximate, $dateOffset)
                    ON CONFLICT(item_id) DO UPDATE SET
                        title = excluded.title, year = excluded.year, overview = excluded.overview,
                        genres = excluded.genres, show_title = excluded.show_title, season = excluded.season,
                        episode = excluded.episode, poster_file = excluded.poster_file, updated_utc = excluded.updated_utc,
                        date_text = excluded.date_text, date_start = excluded.date_start, date_end = excluded.date_end,
                        date_precision = excluded.date_precision, date_approximate = excluded.date_approximate,
                        date_offset = excluded.date_offset;
                    """,
                    ("$id", id), ("$title", title), ("$year", year),
                    ("$dateText", date.Text), ("$dateStart", date.Start), ("$dateEnd", date.End),
                    ("$datePrecision", date.Precision), ("$dateApproximate", date.Approximate ? 1 : 0),
                    ("$dateOffset", date.Offset), ("$overview", overview),
                    ("$genres", genres), ("$show", showTitle), ("$season", season), ("$episode", episode),
                    ("$poster", poster), ("$updated", DateTime.UtcNow.ToString("O")));

                if (locationOverridden)
                {
                    Execute(connection, transaction,
                        "UPDATE media_edits SET location = $location, location_overridden = 1 WHERE item_id = $id;",
                        ("$id", id), ("$location", location));
                }

                Execute(connection, transaction, "DELETE FROM media_people WHERE item_id = $id;", ("$id", id));
                foreach (var person in people)
                {
                    string personId;
                    if (!string.IsNullOrWhiteSpace(person.Id))
                    {
                        using var exists = Command(connection, transaction, "SELECT COUNT(*) FROM people WHERE id = $id;", ("$id", person.Id));
                        if (Convert.ToInt32(exists.ExecuteScalar()) == 0)
                        {
                            throw new EditValidationException("One of the selected people or pets no longer exists. Reopen the editor and try again.");
                        }
                        personId = person.Id;
                    }
                    else
                    {
                        var (name, kind) = ValidatePerson(person);
                        personId = FindOrCreatePerson(connection, transaction, name, kind).Id;
                    }

                    Execute(connection, transaction,
                        "INSERT OR IGNORE INTO media_people (item_id, person_id) VALUES ($item, $person);",
                        ("$item", id), ("$person", personId));
                }

                transaction.Commit();
                committed = true;
            }

            if (previousPoster is not null && previousPoster != poster)
            {
                DeleteCustomImage(previousPoster);
            }

            var saved = _metadata.GetLibraryItem(id);
            var savedLibrary = _library.GetLibrary(media.LibraryId);
            if (saved is not null && savedLibrary is not null)
            {
                saved.FilePath = Path.Combine(savedLibrary.Path, media.RelativePath);
            }
            return saved;
        }
        finally
        {
            if (!committed && generated is not null)
            {
                TryDelete(generated);
            }
            _gate.Release();
        }
    }

    private string NewImagePath()
    {
        Directory.CreateDirectory(_customDirectory);
        return Path.Combine(_customDirectory, Guid.NewGuid().ToString("N") + ".jpg");
    }

    private async Task RenderImageAsync(string[] input, string output, CancellationToken cancellationToken)
    {
        var ffmpeg = ToolPath.Resolve("ffmpeg", "ffmpeg.exe", "ffmpeg");
        var ffprobe = ToolPath.ResolveFfprobe(_options.FfprobePath);
        if (Path.IsPathRooted(ffprobe))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(ffprobe)!, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(sibling))
            {
                ffmpeg = sibling;
            }
        }

        var info = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        string[] args =
        [
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            .. input,
            "-map", "0:v:0", "-frames:v", "1",
            "-vf", "scale=w='min(1280,iw)':h='min(1280,ih)':force_original_aspect_ratio=decrease,setsar=1",
            "-q:v", "3", "-f", "image2", output
        ];
        // Restrict every input to local files.
        var restricted = new List<string>(args);
        restricted.InsertRange(restricted.IndexOf("-i"), ["-protocol_whitelist", "file", "-format_whitelist", LocalSecurity.MediaFormats]);
        foreach (var arg in restricted)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = info };
        process.Start();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }
            await process.WaitForExitAsync(CancellationToken.None);
            await errors;
            cancellationToken.ThrowIfCancellationRequested();
            throw new EditValidationException("Creating the image took too long. Try another image or video frame.");
        }

        var error = await errors;
        if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
        {
            _logger.LogWarning("Unable to create edited image: {Error}", error);
            throw new EditValidationException("The image could not be read or captured. Try another image or video frame.");
        }
    }

    private static string? Text(IFormCollection form, string name, int max)
    {
        var value = form[name].ToString().Trim();
        if (value.Length > max)
        {
            throw new EditValidationException($"{name} must be {max} characters or fewer.");
        }
        return value.Length == 0 ? null : value;
    }

    private static int? Number(IFormCollection form, string name, int min, int max)
    {
        var value = form[name].ToString().Trim();
        if (value.Length == 0)
        {
            return null;
        }
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
        {
            throw new EditValidationException($"{name} must be a whole number between {min} and {max}.");
        }
        return number;
    }

    private void DeleteCustomImage(string path)
    {
        var full = Path.GetFullPath(path);
        if (string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(_customDirectory), StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(full);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to remove unused image {Path}", path);
        }
    }
}

public static class EditEndpoints
{
    public static void MapEditEndpoints(this WebApplication app)
    {
        app.MapGet("/api/people", (EditService edits) => Results.Ok(edits.GetPeople()));
        app.MapGet("/api/metadata/date", (string? value) =>
            value is { Length: > 500 }
                ? Results.BadRequest(new { error = "The date must be 500 characters or fewer." })
                : Results.Ok(FlexibleDateParser.Parse(value)));

        var writes = app.MapGroup("/api");
        writes.AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            if (request.Headers["X-Benos-Request"] != "1")
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            try
            {
                return await next(context);
            }
            catch (EditValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest(new { error = "The uploaded data is invalid or too large." });
            }
        });

        writes.MapPut("/library/items/{id}/rating", (string id, RatingInput input, LibraryStore library) =>
        {
            if (library.GetItem(id) is null)
                return Results.NotFound();
            if (input.Rating is < 1 or > 5)
                throw new EditValidationException("Choose a rating from 1 to 5 stars.");

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = library.DatabasePath,
                Pooling = false
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = input.Rating is null
                ? "DELETE FROM media_ratings WHERE item_id = $id;"
                : """
                  INSERT INTO media_ratings (item_id, rating) VALUES ($id, $rating)
                  ON CONFLICT(item_id) DO UPDATE SET rating = excluded.rating;
                  """;
            command.Parameters.AddWithValue("$id", id);
            if (input.Rating is int rating)
                command.Parameters.AddWithValue("$rating", rating);
            command.ExecuteNonQuery();
            return Results.Ok(new { rating = input.Rating });
        });

        writes.MapPost("/people", (PersonInput input, EditService edits) => Results.Ok(edits.CreatePerson(input)));
        writes.MapPut("/people/{id}", (string id, PersonInput input, EditService edits) =>
            edits.UpdatePerson(id, input) ? Results.NoContent() : Results.NotFound());
        writes.MapDelete("/people/{id}", (string id, EditService edits) =>
            edits.DeletePerson(id) ? Results.NoContent() : Results.NotFound());

        writes.MapPost("/library/items/{id}/edit", async (string id, HttpRequest request, EditService edits, CancellationToken cancellationToken) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "Expected a form containing the video details." });
            }
            var form = await request.ReadFormAsync(cancellationToken);
            var item = await edits.SaveAsync(id, form, cancellationToken);
            return item is null ? Results.NotFound() : Results.Ok(item);
        }).WithMetadata(new RequestSizeLimitAttribute(12 * 1024 * 1024));
    }
}
