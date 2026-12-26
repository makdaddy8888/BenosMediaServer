using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed record RemoteMetadata(
    string Title,
    int? Year,
    string? Overview,
    string? Genres,
    string Source,
    string SourceId,
    string? PosterUrl);

public sealed class MetadataClients
{
    private readonly HttpClient _http;
    private readonly ServerOptions _options;
    private readonly ILogger<MetadataClients> _logger;

    public MetadataClients(IOptions<ServerOptions> options, ILogger<MetadataClients> logger)
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _options = options.Value;
        _logger = logger;
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "BenosMediaServer/0.2 (https://github.com/makdaddy8888/BenosMediaServer; local household media server)");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Api-User-Agent", "BenosMediaServer/0.2");
    }

    public bool HasTmdbKey => !string.IsNullOrWhiteSpace(_options.TmdbApiKey);

    public async Task<RemoteMetadata?> FindMovieAsync(string title, int? year, CancellationToken cancellationToken)
    {
        if (HasTmdbKey)
        {
            var tmdb = await FindTmdbMovieAsync(title, year, cancellationToken);
            if (tmdb is not null)
            {
                return tmdb;
            }
        }

        return await FindWikipediaMovieAsync(title, year, cancellationToken);
    }

    public async Task<RemoteMetadata?> FindShowAsync(string showTitle, CancellationToken cancellationToken)
    {
        var url = "https://api.tvmaze.com/singlesearch/shows?q=" + Uri.EscapeDataString(showTitle);
        using var response = await _http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var name = root.GetProperty("name").GetString() ?? showTitle;
        var premiered = root.TryGetProperty("premiered", out var premieredElement) ? premieredElement.GetString() : null;
        int? year = premiered is { Length: >= 4 } && int.TryParse(premiered[..4], out var parsedYear) ? parsedYear : null;
        var overview = root.TryGetProperty("summary", out var summary) ? StripHtml(summary.GetString()) : null;
        var genres = root.TryGetProperty("genres", out var genresElement)
            ? string.Join(", ", genresElement.EnumerateArray().Select(item => item.GetString()).Where(item => !string.IsNullOrWhiteSpace(item)))
            : null;
        string? poster = null;
        if (root.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object)
        {
            poster = image.TryGetProperty("original", out var original) ? original.GetString() : null;
            poster ??= image.TryGetProperty("medium", out var medium) ? medium.GetString() : null;
        }

        return new RemoteMetadata(name, year, overview, genres, "tvmaze", root.GetProperty("id").GetInt32().ToString(), poster);
    }

    public async Task DownloadPosterAsync(string posterUrl, string destinationPath, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(posterUrl, cancellationToken);
        response.EnsureSuccessStatusCode();
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = File.Create(destinationPath);
        await input.CopyToAsync(output, cancellationToken);
    }

    private async Task<RemoteMetadata?> FindTmdbMovieAsync(string title, int? year, CancellationToken cancellationToken)
    {
        var url = $"https://api.themoviedb.org/3/search/movie?api_key={Uri.EscapeDataString(_options.TmdbApiKey!)}&query={Uri.EscapeDataString(title)}";
        if (year is not null)
        {
            url += "&year=" + year.Value;
        }

        using var response = await _http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("TMDB search failed with {StatusCode}", response.StatusCode);
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
        {
            return null;
        }

        var first = results[0];
        var id = first.GetProperty("id").GetInt32().ToString();
        var matchTitle = first.GetProperty("title").GetString() ?? title;
        var overview = first.TryGetProperty("overview", out var overviewElement) ? overviewElement.GetString() : null;
        int? matchYear = null;
        if (first.TryGetProperty("release_date", out var release) && release.GetString() is { Length: >= 4 } date && int.TryParse(date[..4], out var parsedYear))
        {
            matchYear = parsedYear;
        }

        string? poster = null;
        if (first.TryGetProperty("poster_path", out var posterPath) && posterPath.GetString() is { Length: > 0 } path)
        {
            poster = "https://image.tmdb.org/t/p/w500" + path;
        }

        return new RemoteMetadata(matchTitle, matchYear, overview, null, "tmdb", id, poster);
    }

    private async Task<RemoteMetadata?> FindWikipediaMovieAsync(string title, int? year, CancellationToken cancellationToken)
    {
        var search = year is null ? $"{title} film" : $"{title} {year} film";
        var searchUrl = "https://en.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit=5&srsearch=" + Uri.EscapeDataString(search);
        using var searchResponse = await GetWithRetryAsync(searchUrl, cancellationToken);
        if (searchResponse is null || !searchResponse.IsSuccessStatusCode)
        {
            return null;
        }

        await using var searchStream = await searchResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var searchDocument = await JsonDocument.ParseAsync(searchStream, cancellationToken: cancellationToken);
        if (!searchDocument.RootElement.TryGetProperty("query", out var query) ||
            !query.TryGetProperty("search", out var hits))
        {
            return null;
        }

        string? pageTitle = null;
        foreach (var hit in hits.EnumerateArray())
        {
            var candidate = hit.GetProperty("title").GetString();
            if (candidate is not null && LooksLikeFilmPage(candidate, title, year))
            {
                pageTitle = candidate;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(pageTitle))
        {
            var workingTitle = Regex.Match(title, @"^Untitled\s+(.+?)(?:\s+(?:Movie|Film|Project))?$", RegexOptions.IgnoreCase);
            if (workingTitle.Success && year is not null)
                return await FindWorkingTitleAsync(workingTitle.Groups[1].Value, year.Value, cancellationToken);
            return null;
        }

        return await GetWikipediaSummaryAsync(pageTitle, title, year, cancellationToken);
    }

    private async Task<RemoteMetadata?> FindWorkingTitleAsync(string title, int year, CancellationToken cancellationToken)
    {
        var url = "https://en.wikipedia.org/w/api.php?action=query&generator=search&format=json&gsrlimit=10" +
                  "&prop=pageprops&ppprop=wikibase-shortdesc%7Cdisambiguation&gsrsearch=" +
                  Uri.EscapeDataString($"{title} {year} film");
        using var response = await GetWithRetryAsync(url, cancellationToken);
        if (response is null || !response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("query", out var query) ||
            !query.TryGetProperty("pages", out var pages))
            return null;

        var wanted = " " + Normalize(title) + " ";
        var matches = new List<string>();
        foreach (var page in pages.EnumerateObject().Select(p => p.Value))
        {
            if (!page.TryGetProperty("title", out var pageTitleElement) ||
                !page.TryGetProperty("pageprops", out var props) ||
                props.TryGetProperty("disambiguation", out _) ||
                !props.TryGetProperty("wikibase-shortdesc", out var descriptionElement))
                continue;

            var candidate = pageTitleElement.GetString() ?? "";
            var description = descriptionElement.GetString() ?? "";
            if (candidate.StartsWith("List of ", StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(description, @"\b(film|movie)\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(description, @"\b(soundtrack|album|series|franchise|filmmaker|director)\b", RegexOptions.IgnoreCase))
                continue;

            var candidateYear = Regex.Match(description, @"\b(?:18|19|20)\d{2}\b");
            if (candidateYear.Success && Math.Abs(int.Parse(candidateYear.Value) - year) <= 1 &&
                (" " + Normalize(candidate) + " ").Contains(wanted, StringComparison.Ordinal))
                matches.Add(candidate);
        }

        return matches.Count == 1
            ? await GetWikipediaSummaryAsync(matches[0], title, year, cancellationToken)
            : null;
    }

    private async Task<RemoteMetadata?> GetWikipediaSummaryAsync(string pageTitle, string title, int? year, CancellationToken cancellationToken)
    {
        var summaryUrl = "https://en.wikipedia.org/api/rest_v1/page/summary/" + Uri.EscapeDataString(pageTitle.Replace(' ', '_'));
        using var summaryResponse = await GetWithRetryAsync(summaryUrl, cancellationToken);
        if (summaryResponse is null || !summaryResponse.IsSuccessStatusCode)
        {
            return null;
        }

        await using var summaryStream = await summaryResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var summary = await JsonDocument.ParseAsync(summaryStream, cancellationToken: cancellationToken);
        var root = summary.RootElement;
        var overview = root.TryGetProperty("extract", out var extract) ? extract.GetString() : null;
        var description = root.TryGetProperty("description", out var descriptionElement) ? descriptionElement.GetString() : null;
        int? matchYear = year ?? ExtractYear(pageTitle) ?? ExtractYear(description) ?? ExtractYear(overview);
        string? poster = null;
        if (root.TryGetProperty("originalimage", out var original) && original.TryGetProperty("source", out var originalSource))
        {
            poster = originalSource.GetString();
        }
        else if (root.TryGetProperty("thumbnail", out var thumbnail) && thumbnail.TryGetProperty("source", out var thumbSource))
        {
            poster = thumbSource.GetString();
        }

        var displayTitle = root.TryGetProperty("title", out var titleElement) ? titleElement.GetString() ?? title : title;
        displayTitle = Regex.Replace(displayTitle, @"\s*\(\d{4} film\)$", "", RegexOptions.IgnoreCase);
        displayTitle = Regex.Replace(displayTitle, @"\s*\(film\)$", "", RegexOptions.IgnoreCase);
        return new RemoteMetadata(displayTitle, matchYear, overview, description, "wikipedia", pageTitle, poster);
    }

    private static bool LooksLikeFilmPage(string pageTitle, string queryTitle, int? year)
    {
        var page = Normalize(pageTitle);
        var query = Normalize(queryTitle);
        if (query.Length <= 2 || page.StartsWith("list of") || page.Contains("disambiguation"))
        {
            return false;
        }

        if (page.Contains(" in film") || page.Contains("in film]"))
        {
            return false;
        }

        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length > 2 && token is not "the" and not "and")
            .ToArray();
        var tokenHits = tokens.Count(token => page.Contains(token));
        var titleMatches = page.Contains(query) || (tokens.Length > 0 && tokenHits >= Math.Max(1, tokens.Length - 1));
        if (!titleMatches)
        {
            return false;
        }

        if (year is not null && page.Contains(year.Value.ToString()))
        {
            return true;
        }

        return page.Contains("film") || titleMatches;
    }

    private static string Normalize(string value)
    {
        var chars = value.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static int? ExtractYear(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var filmYear = Regex.Match(value, @"\((19\d{2}|20\d{2}) film\)", RegexOptions.IgnoreCase);
        if (filmYear.Success)
        {
            return int.Parse(filmYear.Groups[1].Value);
        }

        var match = Regex.Match(value, @"\b(19\d{2}|20\d{2})\b");
        if (!match.Success)
        {
            return null;
        }

        var year = int.Parse(match.Value);
        return year is >= 1888 and <= 2100 && !value.StartsWith(match.Value, StringComparison.Ordinal) ? year : null;
    }

    private async Task<HttpResponseMessage?> GetWithRetryAsync(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var response = await _http.GetAsync(url, cancellationToken);
            if ((int)response.StatusCode != 429)
            {
                return response;
            }

            var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(8 * (attempt + 1));
            response.Dispose();
            await Task.Delay(retryAfter, cancellationToken);
        }

        _logger.LogWarning("Wikipedia rate limit persisted for {Url}", url);
        return null;
    }

    private static string? StripHtml(string? value) =>
        string.IsNullOrWhiteSpace(value) ? value : Regex.Replace(value, "<.*?>", string.Empty).Trim();
}
