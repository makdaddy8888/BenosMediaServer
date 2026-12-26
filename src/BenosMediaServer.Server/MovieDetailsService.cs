using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed record MovieCandidate(string Key, string Provider, string ProviderId, string Title,
    int? Year, string? Description, string? Overview, string? PosterUrl, string? WikidataId);

public sealed record MovieDetails(
    string Title, int? Year, string? Overview, string? Genres,
    List<string> Directors, List<string> Actors, List<string> Writers,
    List<string> Producers, List<string> Composers, List<string> Countries,
    List<string> Languages, string? ReleaseDate, int? RuntimeMinutes,
    string Source, string? UpdatedUtc = null);

public sealed record ApplyMovieDetails(string Key, bool ReplaceEdits = false);

public sealed class MovieDetailsException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class MovieDetailsService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly LibraryStore _library;
    private readonly MetadataStore _metadata;
    private readonly ServerOptions _options;
    private readonly ILogger<MovieDetailsService> _logger;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, (string ItemId, MovieCandidate Candidate, DateTime Expires)> _candidates = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MovieDetailsService(LibraryStore library, MetadataStore metadata, IOptions<ServerOptions> options,
        ILogger<MovieDetailsService> logger)
    {
        _library = library;
        _metadata = metadata;
        _options = options.Value;
        _logger = logger;
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 10 * 1024 * 1024
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "BenosMediaServer/0.2 (https://github.com/makdaddy8888/BenosMediaServer; local household media server)");

        using var connection = Open();
        Execute(connection, null, """
            CREATE TABLE IF NOT EXISTS movie_details (
                item_id TEXT PRIMARY KEY,
                details_json TEXT NOT NULL,
                overview TEXT,
                genres TEXT,
                poster_file TEXT,
                year INTEGER,
                updated_utc TEXT NOT NULL
            );
            CREATE TRIGGER IF NOT EXISTS preserve_selected_movie_details
            AFTER UPDATE ON media_metadata
            WHEN EXISTS (
                SELECT 1 FROM movie_details d WHERE d.item_id = NEW.item_id AND (
                    (d.overview IS NOT NULL AND NEW.overview IS NOT d.overview) OR
                    (d.genres IS NOT NULL AND NEW.genres IS NOT d.genres) OR
                    (d.poster_file IS NOT NULL AND NEW.poster_file IS NOT d.poster_file) OR
                    (NEW.year IS NULL AND d.year IS NOT NULL))
            )
            BEGIN
                UPDATE media_metadata SET
                    overview = COALESCE((SELECT overview FROM movie_details WHERE item_id = NEW.item_id), overview),
                    genres = COALESCE((SELECT genres FROM movie_details WHERE item_id = NEW.item_id), genres),
                    poster_file = COALESCE((SELECT poster_file FROM movie_details WHERE item_id = NEW.item_id), poster_file),
                    year = COALESCE(year, (SELECT year FROM movie_details WHERE item_id = NEW.item_id))
                WHERE item_id = NEW.item_id;
            END;
            """);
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

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction? t, string sql,
        params (string, object?)[] values)
    {
        var command = c.CreateCommand();
        command.Transaction = t;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection c, SqliteTransaction? t, string sql, params (string, object?)[] values)
    {
        using var command = Command(c, t, sql, values);
        command.ExecuteNonQuery();
    }

    private LibraryItemDto RequireMovie(string id)
    {
        var item = _metadata.GetLibraryItem(id) ?? throw new MovieDetailsException(404, "Video not found.");
        var library = _library.GetLibrary(item.LibraryId);
        if (library?.Kind != "movies" || item.MediaKind == "homevideo" || item.IsSeries)
            throw new MovieDetailsException(400, "Online movie details are available only for movies.");
        return item;
    }

    public MovieDetails? Get(string id)
    {
        using var c = Open();
        using var command = Command(c, null, "SELECT details_json FROM movie_details WHERE item_id = $id;", ("$id", id));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<MovieDetails>(json, Json) : null;
    }

    public async Task<List<MovieCandidate>> SearchAsync(string id, string? title, int? year, CancellationToken ct)
    {
        var item = RequireMovie(id);
        title = (title ?? item.Title).Trim();
        if (title.Length is 0 or > 300)
            throw new MovieDetailsException(400, "Enter a movie title of up to 300 characters.");
        if (year is < 1888 or > 2100)
            throw new MovieDetailsException(400, "Enter a valid release year.");
        title = Regex.Replace(title, @"\s+(?:CD|DVD|Disc|Disk)\s*\d+$", "", RegexOptions.IgnoreCase).Trim();

        var results = new List<MovieCandidate>();
        if (!string.IsNullOrWhiteSpace(_options.TmdbApiKey))
        {
            try
            {
                using var doc = await TmdbAsync("search/movie",
                    $"query={Uri.EscapeDataString(title)}" + (year is null ? "" : $"&year={year}"), ct);
                foreach (var movie in Array(doc.RootElement, "results").Take(10))
                {
                    var date = Str(movie, "release_date");
                    int? movieYear = date is { Length: >= 4 } && int.TryParse(date[..4], out var y) ? y : null;
                    var poster = Str(movie, "poster_path");
                    results.Add(new MovieCandidate(Guid.NewGuid().ToString("N"), "tmdb",
                        Prop(movie, "id").ToString(), Str(movie, "title") ?? title, movieYear,
                        Str(movie, "overview"), Str(movie, "overview"),
                        string.IsNullOrEmpty(poster) ? null : "https://image.tmdb.org/t/p/w500" + poster, null));
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                       ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                _logger.LogWarning("TMDB movie search failed; using Wikipedia.");
            }
        }

        if (results.Count == 0)
        {
            results = await SearchWikipediaAsync(title, year, ct);
            if (results.Count == 0 && year is not null)
                results = await SearchWikipediaAsync(title, null, ct);
        }

        string Normalize(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
        results = results
            .OrderByDescending(r => Normalize(r.Title) == Normalize(title))
            .ThenByDescending(r => year is not null && r.Year == year)
            .ToList();

        foreach (var pair in _candidates)
            if (pair.Value.Expires < DateTime.UtcNow)
                _candidates.TryRemove(pair.Key, out _);
        foreach (var result in results)
            _candidates[result.Key] = (id, result, DateTime.UtcNow.AddMinutes(30));
        return results;
    }

    private async Task<List<MovieCandidate>> SearchWikipediaAsync(string title, int? year, CancellationToken ct)
    {
        var search = year is null ? $"{title} film" : $"{title} {year} film";
        using var doc = await WikiAsync("https://en.wikipedia.org/w/api.php", new()
        {
            ["action"] = "query",
            ["generator"] = "search",
            ["gsrsearch"] = search,
            ["gsrnamespace"] = "0",
            ["gsrlimit"] = "10",
            ["prop"] = "pageimages|pageprops|extracts",
            ["ppprop"] = "wikibase_item|wikibase-shortdesc|disambiguation",
            ["pilicense"] = "any",
            ["pithumbsize"] = "500",
            ["exintro"] = "1",
            ["explaintext"] = "1",
            ["exlimit"] = "max",
            ["redirects"] = "1"
        }, ct);

        var pages = Prop(Prop(doc.RootElement, "query"), "pages");
        var result = new List<MovieCandidate>();
        if (pages.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var page in pages.EnumerateObject().Select(p => p.Value)
                     .OrderBy(p => Prop(p, "index").ValueKind == JsonValueKind.Number ? Prop(p, "index").GetInt32() : 0))
        {
            var props = Prop(page, "pageprops");
            var description = Str(props, "wikibase-shortdesc") ?? "";
            var extract = Str(page, "extract") ?? "";
            if (props.ValueKind == JsonValueKind.Object && props.TryGetProperty("disambiguation", out _))
                continue;
            var first = Regex.Split(extract, @"(?<=[.!?])\s+")[0];
            var classification = description.Length > 0 ? description : first;
            if (!Regex.IsMatch(classification, @"\b(film|movie|animated feature|miniseries)\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(classification, @"\b(soundtrack|album|film series|series of films|franchise|filmmaker|film director|film studio|film festival)\b", RegexOptions.IgnoreCase))
                continue;

            var pageTitle = Str(page, "title");
            if (pageTitle is null ||
                Regex.IsMatch(pageTitle, @"^(?:\d{4} in film|List of )", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(description, @"\bWikimedia list\b", RegexOptions.IgnoreCase))
                continue;
            var yearMatch = Regex.Match(description, @"\b(?:18|19|20)\d{2}\b");
            if (!yearMatch.Success)
                yearMatch = Regex.Match(first, @"\b(?:18|19|20)\d{2}\b");
            int? movieYear = yearMatch.Success ? int.Parse(yearMatch.Value) : null;
            var display = Regex.Replace(pageTitle, @"\s*\((?:\d{4}\s+)?(?:[^()]*\s)?(?:film|movie)\)$", "", RegexOptions.IgnoreCase);
            display = Regex.Replace(display, @"\s*\((?:film|movie)\)$", "", RegexOptions.IgnoreCase);
            var paragraphs = extract.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            result.Add(new MovieCandidate(Guid.NewGuid().ToString("N"), "wikipedia", pageTitle, display, movieYear,
                description, paragraphs.Length > 0 ? string.Join("\n\n", paragraphs.Take(2)) : null,
                Str(Prop(page, "thumbnail"), "source"), Str(props, "wikibase_item")));
        }
        return result;
    }

    public async Task<object> ApplyAsync(string id, ApplyMovieDetails input, CancellationToken ct)
    {
        var item = RequireMovie(id);
        if (string.IsNullOrEmpty(input.Key) || !_candidates.TryGetValue(input.Key, out var saved) ||
            saved.ItemId != id || saved.Expires < DateTime.UtcNow)
            throw new MovieDetailsException(400, "This search has expired. Search for the movie again.");

        await _gate.WaitAsync(ct);
        string? poster = null;
        var committed = false;
        try
        {
            var candidate = saved.Candidate;
            MovieDetails details;
            if (candidate.Provider == "tmdb")
            {
                details = await GetTmdbDetailsAsync(candidate, ct);
            }
            else
            {
                details = await GetWikipediaDetailsAsync(candidate, ct);
            }

            string? posterWarning = null;
            if (!string.IsNullOrWhiteSpace(candidate.PosterUrl))
            {
                try
                {
                    var bytes = await DownloadImageAsync(candidate.PosterUrl, ct);
                    var directory = Path.Combine(_library.ArtworkDirectory, "selected");
                    Directory.CreateDirectory(directory);
                    poster = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".jpg");
                    await File.WriteAllBytesAsync(poster, bytes, ct);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException ||
                                           ex is TaskCanceledException && !ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Could not download the selected movie poster for {ItemId}.", id);
                    if (poster is not null)
                        File.Delete(poster);
                    poster = null;
                    posterWarning = "The cover could not be downloaded, so the previous cover was kept.";
                }
            }
            else
            {
                posterWarning = "No cover was found for this movie, so the previous cover was kept.";
            }

            ct.ThrowIfCancellationRequested();
            item = RequireMovie(id);
            var now = DateTime.UtcNow.ToString("O");
            details = details with { UpdatedUtc = now };
            string? previousPoster = null;
            string? previousCustom = null;
            var keptCustom = false;

            using (var c = Open())
            using (var t = c.BeginTransaction())
            {
                using (var previous = Command(c, t, "SELECT poster_file FROM movie_details WHERE item_id = $id;", ("$id", id)))
                    previousPoster = previous.ExecuteScalar() as string;
                using (var custom = Command(c, t, "SELECT poster_file FROM media_edits WHERE item_id = $id;", ("$id", id)))
                    previousCustom = custom.ExecuteScalar() as string;

                // If the same movie is refreshed and its new cover is unavailable, retain the saved cover.
                var storedPoster = poster;
                if (storedPoster is null)
                {
                    var old = Get(id);
                    if (old is not null && old.Title == details.Title && old.Year == details.Year)
                        storedPoster = previousPoster;
                }

                Execute(c, t, """
                    INSERT INTO media_metadata (item_id, title, year, media_kind, overview, genres, source, source_id,
                                                poster_file, match_status, updated_utc)
                    VALUES ($id, $title, $year, 'movie', $overview, $genres, $source, $sourceId, $poster, 'matched', $now)
                    ON CONFLICT(item_id) DO NOTHING;
                    """,
                    ("$id", id), ("$title", details.Title), ("$year", details.Year),
                    ("$overview", details.Overview), ("$genres", details.Genres),
                    ("$source", candidate.Provider), ("$sourceId", candidate.ProviderId),
                    ("$poster", storedPoster), ("$now", now));

                Execute(c, t, """
                    INSERT INTO movie_details (item_id, details_json, overview, genres, poster_file, year, updated_utc)
                    VALUES ($id, $json, $overview, $genres, $poster, $year, $now)
                    ON CONFLICT(item_id) DO UPDATE SET
                        details_json = excluded.details_json, overview = excluded.overview, genres = excluded.genres,
                        poster_file = excluded.poster_file, year = excluded.year, updated_utc = excluded.updated_utc;
                    """,
                    ("$id", id), ("$json", JsonSerializer.Serialize(details, Json)),
                    ("$overview", details.Overview), ("$genres", details.Genres),
                    ("$poster", storedPoster), ("$year", details.Year), ("$now", now));

                Execute(c, t, """
                    UPDATE media_metadata SET
                        overview = COALESCE($overview, overview),
                        genres = COALESCE($genres, genres),
                        poster_file = COALESCE($poster, poster_file),
                        year = COALESCE(year, $year),
                        updated_utc = $now
                    WHERE item_id = $id;
                    """,
                    ("$id", id), ("$overview", details.Overview), ("$genres", details.Genres),
                    ("$poster", storedPoster), ("$year", details.Year), ("$now", now));

                Execute(c, t, """
                    INSERT INTO movie_enrichment (item_id, genres, poster_file, completed, updated_utc)
                    SELECT item_id, genres, poster_file, 1, $now FROM media_metadata WHERE item_id = $id
                    ON CONFLICT(item_id) DO UPDATE SET
                        genres = excluded.genres, poster_file = excluded.poster_file,
                        completed = 1, updated_utc = excluded.updated_utc;
                    """, ("$id", id), ("$now", now));

                Execute(c, t, """
                    UPDATE media_edits SET
                        overview = CASE WHEN $replace = 1 OR overview IS NULL OR trim(overview) = ''
                                        THEN COALESCE($overview, overview) ELSE overview END,
                        genres = CASE WHEN $replace = 1 OR genres IS NULL OR trim(genres) = ''
                                      THEN COALESCE($genres, genres) ELSE genres END,
                        poster_file = CASE WHEN $replace = 1 AND $poster IS NOT NULL THEN NULL ELSE poster_file END,
                        updated_utc = $now
                    WHERE item_id = $id;
                    """,
                    ("$id", id), ("$replace", input.ReplaceEdits ? 1 : 0),
                    ("$overview", details.Overview), ("$genres", details.Genres), ("$poster", poster), ("$now", now));

                keptCustom = !string.IsNullOrEmpty(previousCustom) && !(input.ReplaceEdits && poster is not null);
                t.Commit();
                committed = true;

                if (previousPoster is not null && previousPoster != storedPoster)
                    TryDeleteSelected(previousPoster);
            }

            var updated = _metadata.GetLibraryItem(id)!;
            var media = _library.GetItem(id);
            var library = _library.GetLibrary(item.LibraryId);
            if (media is not null && library is not null)
                updated.FilePath = Path.Combine(library.Path, media.RelativePath);

            var messages = new List<string> { "Movie details updated." };
            if (posterWarning is not null) messages.Add(posterWarning);
            if (keptCustom) messages.Add("Your custom cover was kept.");
            return new { item = updated, details, message = string.Join(" ", messages) };
        }
        finally
        {
            if (!committed && poster is not null)
                TryDeleteSelected(poster);
            _gate.Release();
        }
    }

    private void TryDeleteSelected(string path)
    {
        try
        {
            var directory = Path.GetFullPath(Path.Combine(_library.ArtworkDirectory, "selected"));
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), directory, StringComparison.OrdinalIgnoreCase))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not remove an unused movie poster.");
        }
    }

    private async Task<MovieDetails> GetWikipediaDetailsAsync(MovieCandidate candidate, CancellationToken ct)
    {
        var groups = new Dictionary<string, List<string>>();
        string? release = null;
        int? runtime = null;
        var properties = new[] { "P57", "P161", "P136", "P58", "P162", "P86", "P495", "P364" };

        if (candidate.WikidataId is string wid && Regex.IsMatch(wid, @"^Q\d+$"))
        {
            using var doc = await WikiAsync("https://www.wikidata.org/w/api.php", new()
            {
                ["action"] = "wbgetentities", ["ids"] = wid, ["props"] = "claims"
            }, ct);
            var claims = Prop(Prop(Prop(doc.RootElement, "entities"), wid), "claims");
            var ids = new Dictionary<string, List<string>>();
            foreach (var property in properties)
            {
                ids[property] = Array(claims, property)
                    .Where(c => Str(c, "rank") != "deprecated")
                    .Select(c => Str(Prop(Prop(Prop(c, "mainsnak"), "datavalue"), "value"), "id"))
                    .Where(v => v is not null && Regex.IsMatch(v, @"^Q\d+$"))
                    .Select(v => v!)
                    .Distinct()
                    .Take(property == "P161" ? 20 : 10)
                    .ToList();
            }

            var dates = Array(claims, "P577")
                .Where(c => Str(c, "rank") != "deprecated")
                .Select(c => Prop(Prop(Prop(c, "mainsnak"), "datavalue"), "value"))
                .Select(v =>
                {
                    var time = Str(v, "time");
                    var precision = Prop(v, "precision");
                    if (time is null || time.Length < 11 || time[0] != '+') return null;
                    var p = precision.ValueKind == JsonValueKind.Number ? precision.GetInt32() : 0;
                    if (p >= 11) return time.Substring(1, 10);
                    if (p == 10) return time.Substring(1, 7);
                    if (p == 9) return time.Substring(1, 4);
                    return null;
                })
                .Where(v => v is not null)
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToList();
            release = dates.FirstOrDefault();

            foreach (var duration in Array(claims, "P2047"))
            {
                if (Str(duration, "rank") == "deprecated") continue;
                var value = Prop(Prop(Prop(duration, "mainsnak"), "datavalue"), "value");
                var amount = Str(value, "amount");
                var unit = Str(value, "unit") ?? "";
                if (double.TryParse(amount, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var number))
                {
                    if (unit.EndsWith("/Q7727")) runtime = (int)Math.Round(number);
                    else if (unit.EndsWith("/Q25235")) runtime = (int)Math.Round(number * 60);
                    else if (unit.EndsWith("/Q11574")) runtime = (int)Math.Round(number / 60);
                    if (runtime is not null) break;
                }
            }

            var labels = new Dictionary<string, string>();
            foreach (var chunk in ids.Values.SelectMany(v => v).Distinct().Chunk(50))
            {
                using var labelDoc = await WikiAsync("https://www.wikidata.org/w/api.php", new()
                {
                    ["action"] = "wbgetentities",
                    ["ids"] = string.Join("|", chunk),
                    ["props"] = "labels",
                    ["languages"] = "en|mul"
                }, ct);
                var entities = Prop(labelDoc.RootElement, "entities");
                if (entities.ValueKind != JsonValueKind.Object) continue;
                foreach (var entity in entities.EnumerateObject())
                {
                    var l = Prop(entity.Value, "labels");
                    var label = Str(Prop(l, "en"), "value") ?? Str(Prop(l, "mul"), "value");
                    if (!string.IsNullOrWhiteSpace(label))
                        labels[entity.Name] = label;
                }
            }
            foreach (var property in properties)
                groups[property] = ids[property].Where(labels.ContainsKey).Select(v => labels[v]).ToList();
        }

        List<string> G(string p) => groups.TryGetValue(p, out var values) ? values : [];
        var rawGenres = G("P136");
        var genres = MovieMetadataService.NormalizeGenres(rawGenres);
        if (genres is null && rawGenres.Count > 0)
            genres = string.Join(", ", rawGenres);
        genres ??= MovieMetadataService.NormalizeGenres([candidate.Description ?? ""]);

        return new MovieDetails(candidate.Title, candidate.Year, candidate.Overview, genres,
            G("P57"), G("P161"), G("P58"), G("P162"), G("P86"), G("P495"), G("P364"),
            release, runtime, "Wikipedia and Wikidata");
    }

    private async Task<MovieDetails> GetTmdbDetailsAsync(MovieCandidate candidate, CancellationToken ct)
    {
        using var doc = await TmdbAsync($"movie/{Uri.EscapeDataString(candidate.ProviderId)}",
            "append_to_response=credits", ct);
        var root = doc.RootElement;
        var credits = Prop(root, "credits");
        List<string> Names(IEnumerable<JsonElement> values, string field = "name") =>
            values.Select(v => Str(v, field)).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct().ToList();
        List<string> Crew(params string[] jobs) =>
            Names(Array(credits, "crew").Where(c => jobs.Contains(Str(c, "job"))));

        var genres = Names(Array(root, "genres"));
        var release = Str(root, "release_date");
        var runtime = Prop(root, "runtime");
        return new MovieDetails(
            Str(root, "title") ?? candidate.Title,
            candidate.Year,
            Str(root, "overview") is { Length: > 0 } overview ? overview : candidate.Overview,
            genres.Count > 0 ? string.Join(", ", genres) : null,
            Crew("Director"),
            Array(credits, "cast").Take(20)
                .Where(c => !string.IsNullOrWhiteSpace(Str(c, "name")))
                .Select(c => Str(c, "character") is { Length: > 0 } role
                    ? $"{Str(c, "name")} as {role}" : Str(c, "name")!)
                .ToList(),
            Crew("Writer", "Screenplay"),
            Crew("Producer"),
            Crew("Original Music"),
            Names(Array(root, "production_countries")),
            Names(Array(root, "spoken_languages"), "english_name"),
            string.IsNullOrWhiteSpace(release) ? null : release,
            runtime.ValueKind == JsonValueKind.Number && runtime.GetInt32() > 0 ? runtime.GetInt32() : null,
            "TMDB");
    }

    private Task<JsonDocument> TmdbAsync(string path, string query, CancellationToken ct)
    {
        var key = _options.TmdbApiKey!;
        var bearer = key.StartsWith("eyJ", StringComparison.Ordinal);
        var url = $"https://api.themoviedb.org/3/{path}?{query}";
        if (!bearer)
            url += "&api_key=" + Uri.EscapeDataString(key);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return ReadJsonAsync(request, ct);
    }

    private Task<JsonDocument> WikiAsync(string url, Dictionary<string, string> parameters, CancellationToken ct)
    {
        parameters["format"] = "json";
        var query = string.Join("&", parameters.Select(p =>
            Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        return ReadJsonAsync(new HttpRequestMessage(HttpMethod.Get, url + "?" + query), ct);
    }

    private async Task<JsonDocument> ReadJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        using (var response = await _http.SendAsync(request, ct))
        {
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var doc = JsonDocument.Parse(bytes);
            if (Prop(doc.RootElement, "error").ValueKind != JsonValueKind.Undefined)
            {
                doc.Dispose();
                throw new HttpRequestException("The metadata provider returned an error.");
            }
            return doc;
        }
    }

    private async Task<byte[]> DownloadImageAsync(string url, CancellationToken ct)
    {
        for (var redirect = 0; redirect < 4; redirect++)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !(uri.Host.EndsWith(".wikimedia.org", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.EndsWith(".wikipedia.org", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.Equals("image.tmdb.org", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Unsupported movie poster address.");

            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                url = new Uri(uri, location).ToString();
                continue;
            }
            response.EnsureSuccessStatusCode();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (output.Length + read > 10 * 1024 * 1024)
                    throw new InvalidDataException("The movie poster is too large.");
                output.Write(buffer, 0, read);
            }
            var b = output.ToArray();
            var valid = b.Length >= 12 && (
                (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) ||
                (b[0] == 137 && b[1] == 80 && b[2] == 78 && b[3] == 71) ||
                (b[0] == 'G' && b[1] == 'I' && b[2] == 'F') ||
                (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' &&
                 b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P'));
            if (!valid)
                throw new InvalidDataException("The downloaded movie poster is not a supported image.");
            return b;
        }
        throw new InvalidDataException("Too many redirects while downloading the movie poster.");
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? value : default;

    private static string? Str(JsonElement e, string name)
    {
        var value = Prop(e, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name)
    {
        var value = Prop(e, name);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }
}

public static class MovieDetailsEndpoints
{
    public static void MapMovieDetailsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/library/items/{id}/movie-details", (string id, MovieDetailsService service) =>
            Results.Ok(new { details = service.Get(id) }));

        app.MapGet("/api/library/items/{id}/movie-details/search",
            (string id, string? title, int? year, HttpContext context, MovieDetailsService service,
                ILogger<MovieDetailsService> logger, CancellationToken ct) =>
            Handle(async () =>
            {
                var results = await service.SearchAsync(id, title, year, ct);
                return Results.Ok(results.Select(r => new
                {
                    r.Key, r.Title, r.Year, r.Description,
                    source = r.Provider == "tmdb" ? "TMDB" : "Wikipedia"
                }));
            }, context, logger));

        app.MapPost("/api/library/items/{id}/movie-details",
            (string id, ApplyMovieDetails input, HttpContext context, MovieDetailsService service,
                ILogger<MovieDetailsService> logger, CancellationToken ct) =>
            Handle(async () =>
            {
                if (context.Request.Headers["X-Benos-Request"] != "1")
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return Results.Ok(await service.ApplyAsync(id, input, ct));
            }, context, logger));
    }

    private static async Task<IResult> Handle(Func<Task<IResult>> action, HttpContext context, ILogger logger)
    {
        try
        {
            return await action();
        }
        catch (MovieDetailsException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning("Online movie lookup failed: {Type}", ex.GetType().Name);
            return Results.Json(new { error = "Unable to retrieve movie details online. Try again later." }, statusCode: 502);
        }
    }
}
