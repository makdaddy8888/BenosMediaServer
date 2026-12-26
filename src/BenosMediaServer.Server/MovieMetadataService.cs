using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace BenosMediaServer.Server;

public sealed class MovieMetadataStatus
{
    public bool Running { get; set; }
    public int Processed { get; set; }
    public int Total { get; set; }
    public int Failed { get; set; }
    public int Revision { get; set; }
}

public sealed class MovieMetadataService : BackgroundService
{
    private readonly LibraryStore _library;
    private readonly MetadataClients _clients;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<MovieMetadataService> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Dictionary<string, string> _downloads = new(StringComparer.Ordinal);

    private static readonly (string Name, Regex Pattern)[] GenrePatterns =
    [
        Genre("Action", @"\baction\b|martial arts|kung fu|wuxia|superhero|swashbuckl|\bninja\b|samurai"),
        Genre("Adventure", @"\badventure\b|treasure hunt|\bpirate\b|swashbuckl"),
        Genre("Animation", @"animat|\banime\b|stop.motion"),
        Genre("Biography", @"biograph|\bbiopic\b"),
        Genre("Christmas", @"\bchristmas\b"),
        Genre("Comedy", @"comedy|comedic|\bparody\b|satir|slapstick|mockumentary|tragicomedy"),
        Genre("Crime", @"\bcrime\b|\bheist\b|gangster|detective|film noir|neo-noir|\bpolice\b|buddy cop|prison film"),
        Genre("Documentary", @"(?<!pseudo-)\bdocumentary\b|docudrama|concert film"),
        Genre("Drama", @"drama|coming-of-age|tragicomedy"),
        Genre("Family", @"\bfamily\b|children"),
        Genre("Fantasy", @"fantasy|fairy tale|superhero|sword and sorcery"),
        Genre("History", @"historical|period (film|drama)|medieval"),
        Genre("Horror", @"horror|slasher|zombie|vampire|monster film|ghost film|werewolf|splatter|kaiju"),
        Genre("Music", @"\bmusical\b|\bmusic\b|concert film|dance film"),
        Genre("Mystery", @"mystery|detective"),
        Genre("Romance", @"\bromanc|\bromantic\b"),
        Genre("Science Fiction", @"science fiction|sci-fi|cyberpunk|dystopian|space opera|steampunk|time-travel|alien invasion"),
        Genre("Sports", @"\bsports?\b|boxing|football|athletics"),
        Genre("Thriller", @"thriller|suspense|\bspy\b"),
        Genre("War", @"\bwar\b"),
        Genre("Western", @"\bwestern\b")
    ];

    private static (string, Regex) Genre(string name, string pattern) =>
        (name, new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    public MovieMetadataService(LibraryStore library, MetadataClients clients,
        IHostEnvironment environment, ILogger<MovieMetadataService> logger)
    {
        _library = library;
        _clients = clients;
        _environment = environment;
        _logger = logger;
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "BenosMediaServer/0.2 (https://github.com/makdaddy8888/BenosMediaServer; local household media server)");
    }

    public MovieMetadataStatus Status { get; } = new();

    public void RequestUpdate()
    {
        if (!_environment.IsEnvironment("Testing"))
            _requests.Writer.TryWrite(true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_environment.IsEnvironment("Testing"))
            return;

        RequestUpdate();
        try
        {
        await foreach (var _ in _requests.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Movie poster and genre update failed.");
            }
            finally
            {
                Status.Running = false;
            }
        }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal static string? NormalizeGenres(IEnumerable<string> values)
    {
        var text = string.Join("; ", values);
        var result = GenrePatterns.Where(g => g.Pattern.IsMatch(text)).Select(g => g.Name).ToArray();
        return result.Length == 0 ? null : string.Join(", ", result);
    }

    private sealed record Movie(string Id, string Title, int? Year, string Kind, string? ShowTitle,
        string? Overview, string? Genres, string? Source, string? SourceId, string? SavedPoster);

    private sealed record Page(string Title, string? Image, string? Wikidata, string? Description, bool Disambiguation);

    private async Task RunAsync(CancellationToken ct)
    {
        var pending = ReadPending();
        if (pending.Count == 0)
            return;

        Status.Running = true;
        Status.Processed = 0;
        Status.Total = pending.Count;
        Status.Failed = 0;
        Directory.CreateDirectory(Path.Combine(_library.ArtworkDirectory, "movies"));

        var retry = new List<Movie[]>();
        foreach (var batch in pending.Chunk(25))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ProcessBatchAsync(batch, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Status.Failed += batch.Length;
                retry.Add(batch);
                _logger.LogWarning(ex, "Could not update a batch of movie posters and genres.");
            }
            Status.Processed += batch.Length;
            Status.Revision++;
        }
        foreach (var batch in retry)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ProcessBatchAsync(batch, ct);
                Status.Failed -= batch.Length;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Retrying movie posters and genres failed.");
            }
            Status.Revision++;
        }
        _downloads.Clear();
    }

    internal async Task<bool> EnrichSelectedAsync(string id, bool force, CancellationToken ct)
    {
        var movies = ReadPending(id, force);
        if (movies.Count == 0) return true;
        Directory.CreateDirectory(Path.Combine(_library.ArtworkDirectory, "movies"));

        if (force)
        {
            var movie = movies[0];
            // Use a corrected title for the poster lookup when the user has edited the movie.
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT title, year, show_title FROM media_edits WHERE item_id = $id";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                var title = reader.GetString(0);
                int? year = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                var show = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (movie.Kind == "episode")
                    movies[0] = movie with { ShowTitle = string.IsNullOrWhiteSpace(show) ? movie.ShowTitle : show, SavedPoster = null };
                else if (!title.Equals(movie.Title, StringComparison.OrdinalIgnoreCase) || year != movie.Year)
                    movies[0] = movie with { Title = title, Year = year, Source = null, SourceId = null, SavedPoster = null };
                else
                    movies[0] = movie with { SavedPoster = null };
            }
            else
            {
                movies[0] = movie with { SavedPoster = null };
            }
        }

        await ProcessBatchAsync(movies.ToArray(), ct);
        lock (Status) Status.Revision++;
        return ReadPending(id).Count == 0;
    }

    private List<Movie> ReadPending(string? id = null, bool force = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.item_id, m.title, m.year, m.media_kind, m.show_title, m.overview, m.genres,
                   m.source, m.source_id, e.poster_file
            FROM media_items i
            JOIN libraries l ON l.id = i.library_id
            JOIN media_metadata m ON m.item_id = i.id
            LEFT JOIN movie_enrichment e ON e.item_id = i.id
            WHERE l.kind = 'movies' AND i.missing = 0 AND m.match_status <> 'locked'
              AND ($force = 1 OR e.item_id IS NULL OR e.completed = 0)
              AND ($id IS NULL OR i.id = $id)
            ORDER BY l.name, m.title;
            """;
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        command.Parameters.AddWithValue("$force", force ? 1 : 0);
        var result = new List<Movie>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? S(int n) => reader.IsDBNull(n) ? null : reader.GetString(n);
            result.Add(new Movie(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetString(3), S(4), S(5), S(6), S(7), S(8), S(9)));
        }
        return result;
    }

    private static List<string> Candidates(Movie movie)
    {
        if (movie.Source == "wikipedia" && !string.IsNullOrWhiteSpace(movie.SourceId))
            return [movie.SourceId];

        var title = Regex.Replace(movie.Title, @"\s+(?:CD|DVD|Disc|Disk)\s*\d+$", "", RegexOptions.IgnoreCase).Trim();
        var result = new List<string>();
        if (movie.Year is int year)
            result.Add($"{title} ({year} film)");
        result.Add($"{title} (film)");
        result.Add(title);
        return result.Where(t => t.Length > 0 && !t.Contains('|')).Distinct(StringComparer.Ordinal).ToList();
    }

    private async Task ProcessBatchAsync(Movie[] batch, CancellationToken ct)
    {
        var titles = batch.Where(m => m.Kind != "episode").SelectMany(Candidates)
            .Distinct(StringComparer.Ordinal).ToArray();
        var pages = new Dictionary<string, Page>(StringComparer.Ordinal);
        foreach (var chunk in titles.Chunk(40))
        {
            foreach (var pair in await GetPagesAsync(chunk, ct))
                pages[pair.Key] = pair.Value;
        }

        var selected = new Dictionary<string, Page>();
        foreach (var movie in batch.Where(m => m.Kind != "episode"))
        {
            foreach (var candidate in Candidates(movie))
            {
                if (!pages.TryGetValue(candidate, out var page))
                    continue;
                if (movie.Source != "wikipedia")
                {
                    var description = page.Description ?? "";
                    if (page.Disambiguation ||
                        !Regex.IsMatch(description, @"\b(film|movie|animated feature|television film|miniseries)\b", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(description, @"\b(soundtrack|album|film series|franchise|filmmaker|film director)\b", RegexOptions.IgnoreCase))
                        continue;
                    var yearMatch = Regex.Match(description, @"\b(18|19|20)\d{2}\b");
                    if (movie.Year is int year && yearMatch.Success &&
                        Math.Abs(int.Parse(yearMatch.Value) - year) > 1)
                        continue;
                }
                selected[movie.Id] = page;
                break;
            }
        }

        var ids = selected.Values.Select(p => p.Wikidata)
            .Where(id => id is not null && Regex.IsMatch(id, @"^Q\d+$"))
            .Select(id => id!).Distinct().ToArray();
        var genres = new Dictionary<string, List<string>>();
        if (ids.Length > 0)
        {
            var query = "SELECT ?item ?label WHERE { VALUES ?item { " +
                string.Join(" ", ids.Select(id => "wd:" + id)) +
                " } { ?item wdt:P136 ?value. } UNION { ?item wdt:P31 ?value. } " +
                "?value rdfs:label ?label. FILTER(LANG(?label) = \"en\") }";
            var bytes = await PostAsync("https://query.wikidata.org/sparql",
                new Dictionary<string, string> { ["query"] = query, ["format"] = "json" }, ct);
            using var doc = JsonDocument.Parse(bytes);
            foreach (var row in doc.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray())
            {
                var id = row.GetProperty("item").GetProperty("value").GetString()!.Split('/').Last();
                var label = row.GetProperty("label").GetProperty("value").GetString() ?? "";
                if (!genres.TryGetValue(id, out var list))
                    genres[id] = list = [];
                list.Add(label);
            }
        }

        var shows = new Dictionary<string, RemoteMetadata?>(StringComparer.OrdinalIgnoreCase);
        foreach (var movie in batch.Where(m => m.Kind == "episode" && !string.IsNullOrWhiteSpace(m.ShowTitle)))
        {
            if (!shows.ContainsKey(movie.ShowTitle!))
                shows[movie.ShowTitle!] = await _clients.FindShowAsync(movie.ShowTitle!, ct);
        }

        await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (movie, token) =>
            {
                selected.TryGetValue(movie.Id, out var page);
                string? image = page?.Image;
                string? normalized = null;
                if (page?.Wikidata is string wid && genres.TryGetValue(wid, out var labels))
                    normalized = NormalizeGenres(labels);

                if (movie.Kind == "episode" && movie.ShowTitle is not null &&
                    shows.TryGetValue(movie.ShowTitle, out var show) && show is not null)
                {
                    image = show.PosterUrl;
                    normalized = NormalizeGenres([show.Genres ?? ""]) ?? show.Genres;
                }

                if (normalized is null && page is not null)
                {
                    var firstSentence = Regex.Split(movie.Overview ?? "", @"(?<=[.!?])\s+")[0];
                    normalized = NormalizeGenres([page.Description ?? "", firstSentence]);
                }

                var poster = movie.SavedPoster is not null && File.Exists(movie.SavedPoster) ? movie.SavedPoster : null;
                var completed = true;
                if (poster is null && !string.IsNullOrWhiteSpace(image))
                {
                    try
                    {
                        poster = await SavePosterAsync(movie.Id, image, token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        completed = false;
                        _logger.LogWarning(ex, "Could not download movie poster for {Title}", movie.Title);
                    }
                }

                Save(movie, page, normalized, poster, completed);
                if (!completed)
                {
                    lock (Status) Status.Failed++;
                }
            });
    }

    private async Task<Dictionary<string, Page>> GetPagesAsync(string[] titles, CancellationToken ct)
    {
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        var pages = new Dictionary<string, Page>(StringComparer.Ordinal);
        string? continuation = null;
        do
        {
            var form = new Dictionary<string, string>
            {
                ["action"] = "query",
                ["format"] = "json",
                ["titles"] = string.Join("|", titles),
                ["prop"] = "pageimages|pageprops",
                ["ppprop"] = "wikibase_item|wikibase-shortdesc|disambiguation",
                ["pilicense"] = "any",
                ["pithumbsize"] = "500",
                ["redirects"] = "1"
            };
            if (continuation is not null)
                form["picontinue"] = continuation;

            var bytes = await PostAsync("https://en.wikipedia.org/w/api.php", form, ct);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw new InvalidDataException("Wikipedia returned an error: " + error);

            if (root.TryGetProperty("query", out var query))
            {
                foreach (var key in new[] { "normalized", "redirects" })
                {
                    if (query.TryGetProperty(key, out var list))
                        foreach (var entry in list.EnumerateArray())
                            mapping[entry.GetProperty("from").GetString()!] = entry.GetProperty("to").GetString()!;
                }
                if (query.TryGetProperty("pages", out var result))
                {
                    foreach (var entry in result.EnumerateObject())
                    {
                        var p = entry.Value;
                        if (p.TryGetProperty("missing", out _) || p.TryGetProperty("invalid", out _))
                            continue;
                        var title = Str(p, "title");
                        if (title is null)
                            continue;
                        string? image = p.TryGetProperty("thumbnail", out var thumb) ? Str(thumb, "source") : null;
                        string? wid = null, description = null;
                        var disambiguation = false;
                        if (p.TryGetProperty("pageprops", out var props))
                        {
                            wid = Str(props, "wikibase_item");
                            description = Str(props, "wikibase-shortdesc");
                            disambiguation = props.TryGetProperty("disambiguation", out _);
                        }
                        if (pages.TryGetValue(title, out var previous))
                            pages[title] = new Page(title, image ?? previous.Image, wid ?? previous.Wikidata,
                                description ?? previous.Description, disambiguation || previous.Disambiguation);
                        else
                            pages[title] = new Page(title, image, wid, description, disambiguation);
                    }
                }
            }
            continuation = root.TryGetProperty("continue", out var cont) ? Str(cont, "picontinue") : null;
        } while (continuation is not null);

        var mapped = new Dictionary<string, Page>(StringComparer.Ordinal);
        foreach (var title in titles)
        {
            var final = title;
            for (var i = 0; i < 5 && mapping.TryGetValue(final, out var next); i++)
                final = next;
            if (pages.TryGetValue(final, out var page))
                mapped[title] = page;
        }
        return mapped;
    }

    private async Task<string> SavePosterAsync(string id, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !(uri.Host.EndsWith(".wikimedia.org", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".wikipedia.org", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.Equals("static.tvmaze.com", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unsupported movie poster address.");

        var destination = Path.Combine(_library.ArtworkDirectory, "movies", Path.GetFileName(id) + ".jpg");
        string? cached;
        lock (_downloads)
            _downloads.TryGetValue(url, out cached);

        byte[] bytes;
        if (cached is not null && File.Exists(cached))
        {
            bytes = await File.ReadAllBytesAsync(cached, ct);
        }
        else
        {
            bytes = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), ct);
        }

        if (!IsImage(bytes))
            throw new InvalidDataException("The downloaded movie poster is not a supported image.");

        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
        lock (_downloads)
            _downloads[url] = destination;
        await Task.Delay(100, ct);
        return destination;
    }

    private static bool IsImage(byte[] b) =>
        b.Length >= 12 && (
            (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) ||
            (b[0] == 137 && b[1] == 80 && b[2] == 78 && b[3] == 71) ||
            (b[0] == 'G' && b[1] == 'I' && b[2] == 'F') ||
            (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' &&
             b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P'));

    private Task<byte[]> PostAsync(string url, Dictionary<string, string> form, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) }, ct);

    private async Task<byte[]> SendAsync(Func<HttpRequestMessage> create, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = create();
            using var response = await _http.SendAsync(request, ct);
            if (((int)response.StatusCode == 429 || (int)response.StatusCode >= 500) && attempt < 4)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(3 * (attempt + 1));
                if (delay > TimeSpan.FromSeconds(60))
                    delay = TimeSpan.FromSeconds(60);
                await Task.Delay(delay, ct);
                continue;
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
    }

    private void Save(Movie movie, Page? page, string? genres, string? poster, bool completed)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO movie_enrichment (item_id, genres, poster_file, completed, updated_utc)
            VALUES ($id, $genres, $poster, $completed, $updated)
            ON CONFLICT(item_id) DO UPDATE SET
                genres = COALESCE(excluded.genres, movie_enrichment.genres),
                poster_file = COALESCE(excluded.poster_file, movie_enrichment.poster_file),
                completed = excluded.completed,
                updated_utc = excluded.updated_utc;

            UPDATE media_metadata SET
                genres = COALESCE($genres, genres),
                poster_file = COALESCE($poster, poster_file),
                year = COALESCE(year, $year)
            WHERE item_id = $id AND match_status <> 'locked';
            """;
        int? year = null;
        if (movie.Year is null && page?.Description is string description)
        {
            var match = Regex.Match(description, @"\b(?:18|19|20)\d{2}\b");
            if (match.Success)
                year = int.Parse(match.Value);
        }
        command.Parameters.AddWithValue("$id", movie.Id);
        command.Parameters.AddWithValue("$genres", (object?)genres ?? DBNull.Value);
        command.Parameters.AddWithValue("$poster", (object?)poster ?? DBNull.Value);
        command.Parameters.AddWithValue("$completed", completed ? 1 : 0);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
        command.ExecuteNonQuery();
        transaction.Commit();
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

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
