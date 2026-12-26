using System.Text.Json;
using System.Text.Json.Serialization;

namespace BenosMediaServer.Server;

public sealed class ProbeResult
{
    public string? Container { get; init; }
    public double? DurationSeconds { get; init; }
    public long? SizeBytes { get; init; }
    public string? VideoCodec { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? PixelFormat { get; init; }
    public string? AudioCodec { get; init; }
    public int? AudioChannels { get; init; }
    public bool Interlaced { get; init; }
    public string? Location { get; init; }
}

public static class FfprobeParser
{
    public static ProbeResult Parse(string json)
    {
        var document = JsonSerializer.Deserialize<FfprobeDocument>(json, JsonOptions)
            ?? throw new InvalidOperationException("FFprobe returned empty JSON.");

        var video = document.Streams?.FirstOrDefault(stream =>
            string.Equals(stream.CodecType, "video", StringComparison.OrdinalIgnoreCase));
        var audio = document.Streams?.FirstOrDefault(stream =>
            string.Equals(stream.CodecType, "audio", StringComparison.OrdinalIgnoreCase));

        return new ProbeResult
        {
            Container = document.Format?.FormatName,
            DurationSeconds = ParseDouble(document.Format?.Duration) ?? video?.DurationSeconds,
            SizeBytes = ParseLong(document.Format?.Size),
            VideoCodec = video?.CodecName,
            Width = video?.Width,
            Height = video?.Height,
            PixelFormat = video?.PixFmt,
            AudioCodec = audio?.CodecName,
            AudioChannels = audio?.Channels,
            Interlaced = IsInterlaced(video?.FieldOrder),
            Location = ReadLocation(document)
        };
    }

    private static string? ReadLocation(FfprobeDocument document)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(Dictionary<string, JsonElement>? source)
        {
            if (source is null) return;
            foreach (var (key, value) in source)
            {
                if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    tags.TryAdd(key, value.GetString()!.Trim());
                }
            }
        }

        Add(document.Format?.Tags);
        foreach (var stream in document.Streams ?? [])
        {
            Add(stream.Tags);
        }

        foreach (var key in new[]
        {
            "com.apple.quicktime.location.name", "location-name", "location_name",
            "location", "location-eng", "com.apple.quicktime.location.ISO6709",
            "com.android.location", "GPS"
        })
        {
            if (!tags.TryGetValue(key, out var value)) continue;
            var match = System.Text.RegularExpressions.Regex.Match(value,
                @"^([+-]\d+(?:\.\d+)?)([+-]\d+(?:\.\d+)?)(?:[+-]\d+(?:\.\d+)?)?/?$");
            if (match.Success)
            {
                if (double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var latitude)
                    && double.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var longitude)
                    && latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180)
                {
                    return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{latitude:0.######}, {longitude:0.######}");
                }
                continue;
            }
            return value;
        }
        return null;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static bool IsInterlaced(string? fieldOrder) =>
        !string.IsNullOrWhiteSpace(fieldOrder)
        && !string.Equals(fieldOrder, "progressive", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(fieldOrder, "unknown", StringComparison.OrdinalIgnoreCase);

    private static double? ParseDouble(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static long? ParseLong(string? value) =>
        long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private sealed class FfprobeDocument
    {
        public List<FfprobeStream>? Streams { get; set; }
        public FfprobeFormat? Format { get; set; }
    }

    private sealed class FfprobeStream
    {
        [JsonPropertyName("codec_type")]
        public string? CodecType { get; set; }

        [JsonPropertyName("codec_name")]
        public string? CodecName { get; set; }

        public int? Width { get; set; }
        public int? Height { get; set; }

        [JsonPropertyName("pix_fmt")]
        public string? PixFmt { get; set; }

        public int? Channels { get; set; }

        [JsonPropertyName("field_order")]
        public string? FieldOrder { get; set; }

        [JsonPropertyName("duration")]
        public string? Duration { get; set; }

        public double? DurationSeconds => ParseDouble(Duration);

        public Dictionary<string, JsonElement>? Tags { get; set; }
    }

    private sealed class FfprobeFormat
    {
        public Dictionary<string, JsonElement>? Tags { get; set; }

        [JsonPropertyName("format_name")]
        public string? FormatName { get; set; }

        public string? Duration { get; set; }
        public string? Size { get; set; }
    }
}
