using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BenosMediaServer.Server;

internal sealed record SubtitleCue(double Start, double End, string Text);

internal static class SubtitleConverter
{
    private const string Time = @"(?:(?:\d{1,3}):)?\d{2}:\d{2}[,.]\d{1,3}";
    private static readonly Regex Timing = new(
        $@"^\s*(?<start>{Time})\s*-->\s*(?<end>{Time})(?:\s.*)?$", RegexOptions.Compiled);

    static SubtitleConverter()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1252).GetString(bytes);
        }
    }

    public static List<SubtitleCue> Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var cues = new List<SubtitleCue>();
        for (var i = 0; i < lines.Length; i++)
        {
            var match = Timing.Match(lines[i]);
            if (!match.Success) continue;
            var start = Seconds(match.Groups["start"].Value);
            var end = Seconds(match.Groups["end"].Value);
            var content = new List<string>();
            while (i + 1 < lines.Length && !string.IsNullOrWhiteSpace(lines[i + 1]))
            {
                if (Timing.IsMatch(lines[i + 1])) break;
                content.Add(lines[++i]);
            }
            var cleaned = Clean(string.Join("\n", content)).Trim();
            if (end > start && cleaned.Length > 0)
                cues.Add(new SubtitleCue(start, end, cleaned));
        }
        return cues.OrderBy(c => c.Start).ToList();
    }

    public static string ToWebVtt(string text)
    {
        var cues = Parse(text);
        if (cues.Count == 0)
            throw new InvalidDataException("The subtitle file does not contain readable text subtitles.");
        var output = new StringBuilder("WEBVTT\n\n");
        foreach (var cue in cues)
            output.Append(Format(cue.Start)).Append(" --> ").Append(Format(cue.End)).Append('\n')
                .Append(cue.Text).Append("\n\n");
        return output.ToString();
    }

    private static double Seconds(string value)
    {
        var parts = value.Replace(',', '.').Split(':');
        double total = 0;
        foreach (var part in parts)
            total = total * 60 + double.Parse(part, CultureInfo.InvariantCulture);
        return total;
    }

    private static string Format(double seconds)
    {
        var ms = (long)Math.Round(seconds * 1000);
        return string.Create(CultureInfo.InvariantCulture,
            $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}.{ms % 1000:000}");
    }

    private static string Clean(string text)
    {
        text = Regex.Replace(text, @"\{\\[^}]*\}", "");
        text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        var result = new StringBuilder();
        var position = 0;
        foreach (Match match in Regex.Matches(text,
                     @"</?(?:i|b|u|font|c|v|span|ruby|rt|s)(?:[.\s][^>]*)?>|<\d{2}:[^>]+>",
                     RegexOptions.IgnoreCase))
        {
            result.Append(Escape(text[position..match.Index]));
            var tag = match.Value.ToLowerInvariant();
            if (Regex.IsMatch(tag, @"^</?[ibu]>$")) result.Append(tag);
            position = match.Index + match.Length;
        }
        result.Append(Escape(text[position..]));
        return result.ToString();
    }

    private static string Escape(string text) =>
        WebUtility.HtmlDecode(text).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
