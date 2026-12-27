using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BenosMediaServer.Server;

public sealed record OnlineSubtitle(string Key, string Label, string Provider);
public sealed record OnlineSubtitleSearch(string MatchedTitle, List<OnlineSubtitle> Results, string? Message);
public sealed record SubtitleSearchInput(string? Title = null, int? Year = null, bool Automatic = false);
public sealed record SubtitleDownloadInput(string Key);

public sealed partial class SubtitleService
{
    private sealed record Candidate(string Key, string ItemId, string Url, string Label, string Provider,
        double Score, DateTime Expires);

    private readonly ConcurrentDictionary<string, Candidate> _online = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly HttpClient _http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "BenosMediaServer/0.2 (https://github.com/makdaddy8888/BenosMediaServer; local household media server)");
        return client;
    }

    private static bool AllowedHost(Uri uri)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host is "v3-cinemeta.strem.io" or "opensubtitles-v3.strem.io" or "api.tvmaze.com" ||
               Regex.IsMatch(host, @"^subs\d*\.strem\.io$") ||
               host == "thesubtitledb.org" || host.EndsWith(".thesubtitledb.org", StringComparison.Ordinal);
    }

    private async Task<byte[]> FetchAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InvalidDataException("The subtitle service returned an invalid address.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        for (var redirect = 0; redirect < 4; redirect++)
        {
            if (!AllowedHost(uri))
                throw new InvalidDataException("The subtitle service returned an unsupported address.");
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NotFound) return [];
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxSubtitleBytes)
                throw new InvalidDataException("The online subtitle response is too large.");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var data = await ReadLimitedAsync(stream, timeout.Token);
            if (data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b)
            {
                using var input = new MemoryStream(data);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                data = await ReadLimitedAsync(gzip, timeout.Token);
            }
            return data;
        }
        throw new InvalidDataException("The subtitle service redirected too many times.");
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + count > MaxSubtitleBytes)
                throw new InvalidDataException("The subtitle file is too large.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private async Task<JsonElement> FetchJsonAsync(string url, CancellationToken ct)
    {
        var data = await FetchAsync(url, ct);
        if (data.Length == 0) return default;
        using var doc = JsonDocument.Parse(data);
        return doc.RootElement.Clone();
    }

    private (MediaItemRecord Item, LibraryRecord Library, LibraryItemDto Display) RequireOnline(string id)
    {
        var (item, library, _) = Resolve(id);
        var display = _metadata.GetLibraryItem(id);
        if (!string.Equals(library.Kind, "movies", StringComparison.OrdinalIgnoreCase) ||
            display is null || display.MediaKind == "homevideo")
            throw new SubtitleException(403, "Online subtitle searches are available for movies and series. Home videos stay on this computer.");
        return (item, library, display);
    }

    private static string Normalize(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var chars = decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ').ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string CleanSearchTitle(string title)
    {
        title = Regex.Replace(title, @"[\s._-]+(?:extended(?:\s+(?:edition|cut))?|unrated|uncut|remastered|director'?s\s+cut)\s*$",
            "", RegexOptions.IgnoreCase);
        return title.Trim();
    }

    private static bool IsTransient(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested &&
        ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or IOException;

    public async Task<OnlineSubtitleSearch> SearchOnlineAsync(string id, SubtitleSearchInput input,
        MovieDetailsService movieDetails, CancellationToken ct)
    {
        var (item, library, display) = RequireOnline(id);
        var series = display.IsSeries || display.MediaKind == "episode";
        var parsed = FilenameParser.Parse(item.FileName, library.Kind);
        var custom = !string.IsNullOrWhiteSpace(input.Title);
        if (input.Title?.Length > 300 || input.Year is < 1800 or > 2200)
            throw new SubtitleException(400, "Enter a valid title and year.");

        var queries = new List<(string Title, int? Year)>();
        if (custom)
        {
            queries.Add((input.Title!.Trim(), input.Year));
        }
        else if (series)
        {
            var show = display.SeriesName ?? display.ShowTitle ?? parsed.ShowTitle ?? display.Title;
            queries.Add((show, null));
            if (!string.IsNullOrWhiteSpace(parsed.ShowTitle)) queries.Add((parsed.ShowTitle, null));
        }
        else
        {
            var selected = movieDetails.Get(id);
            if (selected is not null) queries.Add((selected.Title, selected.Year ?? display.Year));
            queries.Add((display.Title, display.Year));
            queries.Add((CleanSearchTitle(display.Title), display.Year));
            if (!display.Edited)
            {
                queries.Add((parsed.Title, parsed.Year ?? display.Year));
                queries.Add((CleanSearchTitle(parsed.Title), parsed.Year ?? display.Year));
            }
        }
        queries = queries.Where(q => !string.IsNullOrWhiteSpace(q.Title))
            .DistinctBy(q => (Normalize(q.Title), q.Year)).Take(4).ToList();

        var season = display.Season ?? parsed.Season;
        var episode = display.Episode ?? parsed.Episode;
        if (series && (season is null || episode is null))
            throw new SubtitleException(400, "Add the season and episode numbers in Edit metadata before searching for subtitles.");

        string? imdb = null;
        var matched = "";
        var failures = 0;
        foreach (var query in queries)
        {
            try
            {
                var type = series ? "series" : "movie";
                var catalog = await FetchJsonAsync(
                    $"https://v3-cinemeta.strem.io/catalog/{type}/top/search={Uri.EscapeDataString(query.Title)}.json", ct);
                var matches = new List<(string Id, string Name, int? Year, int Order)>();
                var order = 0;
                foreach (var meta in Array(catalog, "metas"))
                {
                    order++;
                    var candidateId = Str(meta, "id");
                    var name = Str(meta, "name");
                    if (!Regex.IsMatch(candidateId, @"^tt\d+$") || Normalize(name) != Normalize(query.Title)) continue;
                    var yearMatch = Regex.Match(Str(meta, "releaseInfo"), @"\d{4}");
                    int? year = yearMatch.Success ? int.Parse(yearMatch.Value) : null;
                    if (query.Year is int wanted && (year is null || Math.Abs(wanted - year.Value) > 1)) continue;
                    matches.Add((candidateId, name, year, order));
                }
                var best = matches.OrderBy(m => query.Year is int y && m.Year is int cy ? Math.Abs(y - cy) : 0)
                    .ThenBy(m => m.Order).FirstOrDefault();
                if (best.Id is not null)
                {
                    imdb = best.Id;
                    matched = best.Name + (best.Year is int by && !series ? $" ({by})" : "");
                    break;
                }
            }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                failures++;
                _logger.LogWarning(ex, "Online subtitle title lookup failed");
            }

            if (series)
            {
                try
                {
                    var show = await FetchJsonAsync("https://api.tvmaze.com/singlesearch/shows?q=" +
                        Uri.EscapeDataString(query.Title), ct);
                    var candidateId = Str(Prop(show, "externals"), "imdb");
                    if (Normalize(Str(show, "name")) == Normalize(query.Title) && Regex.IsMatch(candidateId, @"^tt\d+$"))
                    {
                        imdb = candidateId;
                        matched = Str(show, "name");
                        break;
                    }
                }
                catch (Exception ex) when (IsTransient(ex, ct))
                {
                    failures++;
                    _logger.LogWarning(ex, "TVMaze subtitle title lookup failed");
                }
            }
        }

        if (imdb is null)
        {
            if (failures > 0)
                throw new SubtitleException(502, "The online subtitle service could not identify this video. Try again or search using another title.");
            return new OnlineSubtitleSearch("", [], "No matching movie or series was found online. Enter the title and year to try again.");
        }

        if (series) matched += $" S{season:00}E{episode:00}";
        var candidates = new List<Candidate>();
        var providerFailures = 0;

        async Task<List<Candidate>> OpenSubtitles()
        {
            var list = new List<Candidate>();
            var url = series
                ? $"https://opensubtitles-v3.strem.io/subtitles/series/{imdb}:{season}:{episode}.json"
                : $"https://opensubtitles-v3.strem.io/subtitles/movie/{imdb}.json";
            var json = await FetchJsonAsync(url, ct);
            var order = 0;
            foreach (var sub in Array(json, "subtitles"))
            {
                order++;
                if (!IsEnglish(Str(sub, "lang"))) continue;
                if (series)
                {
                    var s = Prop(sub, "season");
                    var e = Prop(sub, "episode");
                    if (s.ValueKind == JsonValueKind.Number && Num(sub, "season") != season) continue;
                    if (e.ValueKind == JsonValueKind.Number && Num(sub, "episode") != episode) continue;
                }
                var release = Str(sub, "movieReleaseName");
                var file = Str(sub, "subtitleFileName");
                var label = string.IsNullOrWhiteSpace(file) ? release : file;
                AddCandidate(list, item, Str(sub, "url"), label, release + " " + file + " " + Str(sub, "releaseOther"),
                    "OpenSubtitles", order, 0, 0, false);
            }
            return list;
        }

        async Task<List<Candidate>> SubtitleDb()
        {
            var list = new List<Candidate>();
            if (series) return list;
            var json = await FetchJsonAsync($"https://api.thesubtitledb.org/v1/by-imdb/{imdb}?lang=en", ct);
            if (Str(Prop(json, "title"), "imdb") is { Length: > 0 } returned && returned != imdb) return list;
            var order = 0;
            foreach (var sub in Array(Prop(json, "subtitles"), "items"))
            {
                order++;
                if (!IsEnglish(Str(sub, "language"))) continue;
                if (Str(sub, "format") is not ("srt" or "vtt")) continue;
                var release = Str(sub, "release_name");
                AddCandidate(list, item, Str(sub, "download_url"), release, release, "SubtitleDB", order,
                    Num(sub, "duration_s"), Num(sub, "cues"), Prop(sub, "ai_transcribed").ValueKind == JsonValueKind.True);
            }
            return list;
        }

        async Task<List<Candidate>> Safe(Func<Task<List<Candidate>>> action)
        {
            try { return await action(); }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                Interlocked.Increment(ref providerFailures);
                _logger.LogWarning(ex, "Online subtitle provider failed");
                return [];
            }
        }

        var results = await Task.WhenAll(Safe(OpenSubtitles), Safe(SubtitleDb));
        foreach (var result in results) candidates.AddRange(result);
        if (candidates.Count == 0 && providerFailures > 0)
            throw new SubtitleException(502, "Unable to retrieve subtitles from the online service. Please try again.");

        foreach (var old in _online.Where(p => p.Value.Expires < DateTime.UtcNow))
            _online.TryRemove(old.Key, out _);
        if (_online.Count > 2000) _online.Clear();

        var ranked = candidates.OrderByDescending(c => c.Score)
            .DistinctBy(c => c.Provider + "|" + Normalize(c.Label))
            .Take(30).ToList();
        foreach (var candidate in ranked) _online[candidate.Key] = candidate;
        return new OnlineSubtitleSearch(matched,
            ranked.Select(c => new OnlineSubtitle(c.Key, c.Label, c.Provider)).ToList(),
            ranked.Count == 0 ? "No English subtitles were found online for this video." : null);
    }

    private static void AddCandidate(List<Candidate> list, MediaItemRecord item, string url, string label,
        string description, string provider, int order, double duration, double cues, bool ai)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !AllowedHost(uri)) return;
        if (Regex.IsMatch(description, @"commentary|foreign[ ._-]*parts|forced|signs[ ._-]*(and|&)[ ._-]*songs",
                RegexOptions.IgnoreCase)) return;

        double score = -Math.Min(order, 100) * 0.05;
        var local = Normalize(Path.GetFileNameWithoutExtension(item.FileName)).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var remote = Normalize(description).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        foreach (var token in new[] { "bluray", "brrip", "bdrip", "web", "webrip", "dvdrip", "hdtv", "xvid", "x264", "x265", "hevc", "yify", "yts", "rarbg" })
            if (local.Contains(token) && remote.Contains(token)) score += 3;
        foreach (var edition in new[] { "extended", "unrated", "uncut", "directors" })
        {
            if (local.Contains(edition) != remote.Contains(edition)) score -= 8;
            else if (local.Contains(edition)) score += 8;
        }
        if (Regex.IsMatch(description, @"\b(sdh|hearing[ ._-]*impaired|closed[ ._-]*captions)\b", RegexOptions.IgnoreCase))
            score += 1;
        if (ai) score -= 10;
        if (item.DurationSeconds is double videoDuration && videoDuration > 0)
        {
            if (duration > 0)
            {
                if (duration > videoDuration + 120) return;
                var difference = Math.Abs(videoDuration - duration);
                score -= Math.Min(30, difference / 30);
            }
            if (cues > 0 && videoDuration > 1200 && cues < 100) return;
        }
        if (string.IsNullOrWhiteSpace(label)) label = "English subtitles";
        if (label.Length > 200) label = label[..200];
        list.Add(new Candidate(Guid.NewGuid().ToString("N"), item.Id, url, label, provider, score,
            DateTime.UtcNow.AddHours(1)));
    }

    public async Task<SubtitleTrack> DownloadOnlineAsync(string id, string key, CancellationToken ct)
    {
        var (item, _, _) = RequireOnline(id);
        if (string.IsNullOrEmpty(key) || !_online.TryGetValue(key, out var candidate) ||
            candidate.ItemId != id || candidate.Expires < DateTime.UtcNow)
            throw new SubtitleException(409, "This search result has expired. Search online again.");

        var bytes = await FetchAsync(candidate.Url, ct);
        var content = SubtitleConverter.ToWebVtt(SubtitleConverter.Decode(bytes));
        var cues = SubtitleConverter.Parse(content);
        if (item.DurationSeconds is double duration && duration > 0)
        {
            if (cues.Count(c => c.Start > duration + 60) > Math.Max(2, cues.Count / 100))
                throw new InvalidDataException("These subtitles extend beyond the end of the video. Choose another result.");
            if (duration > 1200 && (cues.Count < 50 || cues.Max(c => c.End) < duration * 0.45))
                throw new InvalidDataException("These subtitles appear to cover only part of the video. Choose another result.");
        }
        var beginning = string.Join(" ", cues.Take(8).Select(c => c.Text));
        if (Regex.IsMatch(beginning, @"\b(audio commentary|director'?s commentary|commentary by)\b", RegexOptions.IgnoreCase))
            throw new InvalidDataException("This result contains commentary subtitles. Choose another result.");
        if (!LooksEnglish(cues))
            throw new InvalidDataException("This subtitle file does not appear to be in English. Choose another result.");

        await _saveGate.WaitAsync(ct);
        try
        {
            var current = Resolve(id).Item;
            if (Fingerprint(current) != Fingerprint(item))
                throw new SubtitleException(409, "The video changed while downloading subtitles. Search again.");
            return await SaveAsync(item, content, $"English - {candidate.Label} (online)", "online", ct);
        }
        finally { _saveGate.Release(); }
    }

    private static bool LooksEnglish(List<SubtitleCue> cues)
    {
        var text = string.Join(" ", cues.Take(300).Select(c => c.Text));
        var letters = text.Count(char.IsLetter);
        if (letters > 100 && text.Count(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') < letters * 0.7)
            return false;
        var words = Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 100) return true;
        var english = new HashSet<string>
        {
            "the","you","and","to","is","it","that","what","this","are","we","have","not","of",
            "in","my","me","your","do","be","for","was","just","all","no","can","don","t","s"
        };
        return words.Count(english.Contains) >= words.Length * 0.08;
    }

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _autoLocks = new();

    public async Task<SubtitleTrack> FindAutomaticallyAsync(string id, MovieDetailsService details, CancellationToken ct)
    {
        RequireOnline(id);
        var gate = _autoLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var (local, _) = await DiscoverAsync(id, ct);
            var existing = local.FirstOrDefault(t => !t.Track.Forced);
            if (existing is not null) return existing.Track;

            var search = await SearchOnlineAsync(id, new SubtitleSearchInput(), details, ct);
            foreach (var candidate in search.Results.Take(5))
            {
                try
                {
                    return await DownloadOnlineAsync(id, candidate.Key, ct);
                }
                catch (Exception ex) when (IsTransient(ex, ct))
                {
                    _logger.LogWarning(ex, "Could not download subtitle candidate");
                }
            }
            throw new SubtitleException(404, search.Message ??
                "No suitable English subtitles could be downloaded. Try another online search.");
        }
        finally { gate.Release(); }
    }

    public async Task<SubtitleTrack> UploadLockedAsync(string id, string name, byte[] bytes, CancellationToken ct)
    {
        await _saveGate.WaitAsync(ct);
        try { return await UploadAsync(id, name, bytes, ct); }
        finally { _saveGate.Release(); }
    }

    public static async Task<byte[]> ReadUploadAsync(Stream stream, CancellationToken ct) =>
        await ReadLimitedAsync(stream, ct);
}
