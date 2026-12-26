using System.Text.RegularExpressions;

namespace BenosMediaServer.Server;

public sealed record ParsedMediaName(
    string Title,
    int? Year,
    string MediaKind,
    string? ShowTitle,
    int? Season,
    int? Episode);

public static partial class FilenameParser
{
    private static readonly string[] NoiseTags =
    [
        "dvdscr", "dvdrip", "bdrip", "brrip", "hdrip", "webrip", "web-dl", "webdl",
        "bluray", "blu-ray", "hdtv", "hdcam",
        "1080p", "720p", "480p", "2160p", "4k", "uhd",
        "x264", "x265", "h264", "h265", "hevc", "xvid", "divx",
        "aac", "ac3", "dts", "yify", "rarbg"
    ];

    public static ParsedMediaName Parse(string fileName, string libraryKind)
    {
        var name = Path.GetFileNameWithoutExtension(fileName).Trim();
        if (string.Equals(libraryKind, "homevideos", StringComparison.OrdinalIgnoreCase))
        {
            return new ParsedMediaName(CleanTitle(name), ExtractYear(name), "homevideo", null, null, null);
        }

        var episodeMatch = EpisodeRegex().Match(name);
        if (episodeMatch.Success)
        {
            var show = CleanTitle(episodeMatch.Groups["show"].Value);
            var season = int.Parse(episodeMatch.Groups["season"].Value);
            var episode = int.Parse(episodeMatch.Groups["episode"].Value);
            var episodeTitle = episodeMatch.Groups["title"].Success
                ? CleanTitle(episodeMatch.Groups["title"].Value)
                : $"Episode {episode}";
            return new ParsedMediaName(episodeTitle, ExtractYear(name), "episode", show, season, episode);
        }

        var year = ExtractYear(name);
        var titleSource = (year is not null ? TitleBeforeReleaseSuffix(name, year.Value) : null) ?? name;
        if (year is not null)
        {
            titleSource = ParenYearRegex().Replace(titleSource, " ");
            titleSource = Regex.Replace(titleSource, $@"\b{year}\b", " ");
        }

        var title = CleanTitle(titleSource);
        if (Regex.IsMatch(CleanTitle(name), @"^(19|20)\d{2}$"))
        {
            return new ParsedMediaName(CleanTitle(name), null, "movie", null, null, null);
        }

        return new ParsedMediaName(title, year, "movie", null, null, null);
    }

    internal static bool HasReleaseSuffix(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName).Trim();
        var year = ExtractYear(name);
        return year is not null && TitleBeforeReleaseSuffix(name, year.Value) is not null;
    }

    // Release filenames put encoding details and uploader names after the year.
    private static string? TitleBeforeReleaseSuffix(string name, int year)
    {
        var yearMatch = YearRegex().Matches(name)
            .Cast<Match>()
            .LastOrDefault(m => m.Groups["year"].Value == year.ToString());
        if (yearMatch is null)
            return null;

        var suffix = name[(yearMatch.Index + yearMatch.Length)..];
        var normalizedSuffix = Regex.Replace(suffix, @"[._\-\[\]()]+", " ").Trim();
        var release = Regex.Match(normalizedSuffix,
            @"^(?:(?:internal|proper|repack|rerip|remastered|extended|unrated|uncut|limited|directors|cut|special|edition|multi|hdr|hdr10|10bit|8bit|hc|sm)\s+)*(?:360p|480p|576p|720p|1080p|1080i|1440p|2160p|4k|uhd|dvdscr|dvdrip|bdrip|brrip|hdrip|webrip|web\s*dl|webdl|web|bluray|blu\s*ray|hdtv|hdcam|remux|x264|x265|h264|h265|hevc|xvid|divx|yts|yify|rarbg)(?:\s|$)",
            RegexOptions.IgnoreCase);
        var prefix = name[..yearMatch.Index];
        return release.Success && Regex.IsMatch(prefix, @"[\p{L}\p{N}]") ? prefix : null;
    }

    public static string CleanTitle(string value)
    {
        var cleaned = value.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ')
            .Replace('(', ' ').Replace(')', ' ').Replace('[', ' ').Replace(']', ' ');
        foreach (var tag in NoiseTags)
        {
            cleaned = Regex.Replace(cleaned, $@"\b{Regex.Escape(tag)}\b", " ", RegexOptions.IgnoreCase);
        }

        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? value.Trim() : cleaned;
    }

    private static int? ExtractYear(string value)
    {
        var dateMatch = DateRegex().Match(value);
        if (dateMatch.Success)
        {
            return int.Parse(dateMatch.Groups["year"].Value);
        }

        var paren = ParenYearRegex().Match(value);
        if (paren.Success)
        {
            return int.Parse(paren.Groups["year"].Value);
        }

        var matches = YearRegex().Matches(value);
        if (matches.Count == 0)
        {
            return null;
        }

        var year = int.Parse(matches[^1].Groups["year"].Value);
        var withoutYear = YearRegex().Replace(value, " ");
        return string.IsNullOrWhiteSpace(CleanTitle(withoutYear)) ? null : year;
    }

    [GeneratedRegex(@"^(?<show>.+?)[ ._-]*S(?<season>\d{1,2})E(?<episode>\d{1,2})(?:[ ._-]+(?<title>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeRegex();

    [GeneratedRegex(@"(?:\(|\[|\b)(?<year>19\d{2}|20\d{2})(?:\)|\]|\b)")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(?<year>19\d{2}|20\d{2})-\d{2}-\d{2}")]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"[\(\[](?<year>19\d{2}|20\d{2})[\)\]]")]
    private static partial Regex ParenYearRegex();
}
