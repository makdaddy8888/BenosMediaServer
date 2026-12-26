using System.Globalization;
using System.Text.RegularExpressions;

namespace BenosMediaServer.Server;

public sealed record FlexibleDate(
    string? Text,
    string? Start,
    string? End,
    string Precision,
    int? Year,
    bool Approximate = false,
    string? Offset = null);

public static class FlexibleDateParser
{
    private const string MonthNames =
        "January|Jan|February|Feb|March|Mar|April|Apr|May|June|Jun|July|Jul|August|Aug|September|Sept|Sep|October|Oct|November|Nov|December|Dec";

    private static readonly string[] Months =
        ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    private static Regex Rx(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly (Regex Pattern, string Precision)[] Patterns =
    [
        (Rx(@"^(?<y>\d{4})$"), "year"),
        (Rx(@"^(?<y>\d{4})[-/](?<m>\d{1,2})$"), "month"),
        (Rx(@"^(?<m>\d{1,2})[/.-](?<y>\d{4})$"), "month"),
        (Rx($@"^(?<month>{MonthNames})\.?[\s,]+(?<y>\d{{4}})$"), "month"),
        (Rx($@"^(?<y>\d{{4}})[\s,]+(?<month>{MonthNames})\.?$"), "month"),
        (Rx(@"^(?<y>\d{4})[-/.](?<m>\d{1,2})[-/.](?<d>\d{1,2})(?<rest>.*)$"), "day"),
        (Rx(@"^(?<d>\d{1,2})[/.-](?<m>\d{1,2})[/.-](?<y>\d{4})(?<rest>.*)$"), "day"),
        (Rx($@"^(?<d>\d{{1,2}})(?:st|nd|rd|th)?[\s-]+(?:of\s+)?(?<month>{MonthNames})\.?[\s,-]+(?<y>\d{{4}})(?<rest>.*)$"), "day"),
        (Rx($@"^(?<month>{MonthNames})\.?[\s-]+(?<d>\d{{1,2}})(?:st|nd|rd|th)?[\s,-]+(?<y>\d{{4}})(?<rest>.*)$"), "day"),
        (Rx($@"^(?<y>\d{{4}})[\s-]+(?<month>{MonthNames})\.?[\s-]+(?<d>\d{{1,2}})(?:st|nd|rd|th)?(?<rest>.*)$"), "day"),
        (Rx(@"^(?<season>summer|autumn|fall|winter|spring)(?:\s+of)?[\s,]+(?<y>\d{4})$"), "season")
    ];

    private static readonly Regex TimePattern = Rx(
        @"^(?:,\s*(?:at\s+)?|\s+at\s+|\s+|T)(?<h>\d{1,2})(?::(?<min>\d{2})(?::(?<sec>\d{2})(?:[.,](?<frac>\d{1,7}))?)?)?\s*(?<ampm>a\.?m\.?|p\.?m\.?)?(?:\s*(?<tz>Z|UTC|GMT|AEST|AEDT|ACST|ACDT|AWST|[+-]\d{2}(?::?\d{2})?))?$");

    private static readonly Regex ApproximatePattern = Rx(
        @"^(?:circa\b\.?|approx(?:imately)?\b\.?|about\b|around\b|ca\.?\b|c\.|~)\s*");

    private static readonly Regex WeekdayPattern = Rx(
        @"^(?:Monday|Mon|Tuesday|Tue|Tues|Wednesday|Wed|Thursday|Thu|Thur|Thurs|Friday|Fri|Saturday|Sat|Sunday|Sun)\.?,?\s+");

    public static FlexibleDate Parse(string? original)
    {
        if (string.IsNullOrWhiteSpace(original))
        {
            return new FlexibleDate(null, null, null, "unknown", null);
        }

        var unknown = new FlexibleDate(original, null, null, "unknown", null);
        var text = Regex.Replace(original.Trim(), @"\s+", " ");
        var approximate = false;
        var prefix = ApproximatePattern.Match(text);
        if (prefix.Success)
        {
            approximate = true;
            text = text[prefix.Length..];
        }
        text = WeekdayPattern.Replace(text, "");

        foreach (var (pattern, precision) in Patterns)
        {
            var match = pattern.Match(text);
            if (!match.Success)
            {
                continue;
            }

            var year = Int(match.Groups["y"].Value);
            if (year < 1 || year > 9999)
            {
                return unknown;
            }

            var month = match.Groups["m"].Success ? Int(match.Groups["m"].Value) : 1;
            if (match.Groups["month"].Success)
            {
                month = Array.IndexOf(Months, match.Groups["month"].Value[..3].ToLowerInvariant()) + 1;
            }
            var day = match.Groups["d"].Success ? Int(match.Groups["d"].Value) : 1;
            var season = match.Groups["season"].Success ? match.Groups["season"].Value.ToLowerInvariant() : null;
            if (season is not null)
            {
                // Australian meteorological seasons. Summer YYYY means December YYYY through February YYYY+1.
                month = season switch
                {
                    "summer" => 12,
                    "autumn" or "fall" => 3,
                    "winter" => 6,
                    "spring" => 9,
                    _ => 1
                };
            }

            if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return unknown;
            }

            var start = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
            var actualPrecision = precision;
            string? offset = null;
            DateTime? end;

            try
            {
                end = precision switch
                {
                    "year" => start.AddYears(1),
                    "month" => start.AddMonths(1),
                    "season" => start.AddMonths(3),
                    _ => start.AddDays(1)
                };
            }
            catch (ArgumentOutOfRangeException)
            {
                end = null;
            }

            var rest = match.Groups["rest"].Value;
            if (rest.Length > 0)
            {
                var time = TimePattern.Match(rest);
                if (!time.Success)
                {
                    return unknown;
                }

                var hour = Int(time.Groups["h"].Value);
                var hasMinutes = time.Groups["min"].Success;
                var hasSeconds = time.Groups["sec"].Success;
                var minute = hasMinutes ? Int(time.Groups["min"].Value) : 0;
                var second = hasSeconds ? Int(time.Groups["sec"].Value) : 0;
                var ampm = time.Groups["ampm"].Value.Replace(".", "").ToLowerInvariant();

                if (!hasMinutes && ampm.Length == 0)
                {
                    return unknown;
                }
                if (minute > 59 || second > 59)
                {
                    return unknown;
                }
                if (ampm.Length > 0)
                {
                    if (hour is < 1 or > 12)
                    {
                        return unknown;
                    }
                    hour = hour % 12 + (ampm == "pm" ? 12 : 0);
                }
                else if (hour > 23)
                {
                    return unknown;
                }

                if (time.Groups["tz"].Success)
                {
                    offset = NormalizeOffset(time.Groups["tz"].Value);
                    if (offset is null)
                    {
                        return unknown;
                    }
                }

                start = start.AddHours(hour).AddMinutes(minute).AddSeconds(second);
                TimeSpan step;
                if (time.Groups["frac"].Success)
                {
                    var fraction = time.Groups["frac"].Value;
                    start = start.AddTicks(long.Parse(fraction.PadRight(7, '0'), CultureInfo.InvariantCulture));
                    step = TimeSpan.FromTicks((long)Math.Pow(10, 7 - fraction.Length));
                    actualPrecision = "fraction";
                }
                else if (hasSeconds)
                {
                    step = TimeSpan.FromSeconds(1);
                    actualPrecision = "second";
                }
                else if (hasMinutes)
                {
                    step = TimeSpan.FromMinutes(1);
                    actualPrecision = "minute";
                }
                else
                {
                    step = TimeSpan.FromHours(1);
                    actualPrecision = "hour";
                }

                end = DateTime.MaxValue - start >= step ? start.Add(step) : null;
            }

            return new FlexibleDate(original, Format(start), end is null ? null : Format(end.Value),
                actualPrecision, year, approximate, offset);
        }

        return unknown;
    }

    private static string? NormalizeOffset(string value)
    {
        var named = value.ToUpperInvariant() switch
        {
            "Z" or "UTC" or "GMT" => "+00:00",
            "AEST" => "+10:00",
            "AEDT" => "+11:00",
            "ACST" => "+09:30",
            "ACDT" => "+10:30",
            "AWST" => "+08:00",
            _ => null
        };
        if (named is not null)
        {
            return named;
        }

        var digits = value[1..].Replace(":", "");
        var hours = Int(digits[..2]);
        var minutes = digits.Length == 4 ? Int(digits[2..]) : 0;
        if (hours > 14 || minutes > 59 || (hours == 14 && minutes > 0))
        {
            return null;
        }
        return $"{value[0]}{hours:00}:{minutes:00}";
    }

    private static int Int(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    private static string Format(DateTime value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
}
