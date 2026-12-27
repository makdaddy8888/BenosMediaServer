using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed record SubtitleTrack(string Id, string Label, string Source, bool Forced = false);
public sealed record SubtitleList(List<SubtitleTrack> Tracks, bool OnlineAllowed, string? Notice);

public sealed partial class SubtitleService
{
    private const int MaxSubtitleBytes = 5 * 1024 * 1024;
    private static readonly HashSet<string> TextCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text", "microdvd",
        "subviewer", "subviewer1", "sami", "stl", "jacosub", "realtext", "ttml"
    };
    private static readonly HashSet<string> ExternalExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".vtt", ".ass", ".ssa" };

    private readonly LibraryStore _library;
    private readonly MetadataStore _metadata;
    private readonly ServerOptions _options;
    private readonly ILogger<SubtitleService> _logger;
    private readonly string _root;
    private readonly SemaphoreSlim _extractGate = new(2, 2);
    private readonly ConcurrentDictionary<string, ProbeSubtitles> _probes = new();

    private sealed record Embedded(int Index, string Codec, string Language, string Title, bool Forced, bool Default, bool HearingImpaired);
    private sealed record ProbeSubtitles(List<Embedded> Streams);
    private sealed record LocalTrack(SubtitleTrack Track, string Path, int? StreamIndex);
    private sealed record SavedSubtitle(string Id, string Label, string Source, string Fingerprint);

    public SubtitleService(LibraryStore library, MetadataStore metadata, IOptions<ServerOptions> options,
        ILogger<SubtitleService> logger)
    {
        _library = library;
        _metadata = metadata;
        _options = options.Value;
        _logger = logger;
        _root = Path.Combine(library.DataDirectory, "subtitles");
        Directory.CreateDirectory(Path.Combine(_root, "cache"));
        Directory.CreateDirectory(Path.Combine(_root, "saved"));
    }

    private (MediaItemRecord Item, LibraryRecord Library, string Path) Resolve(string id)
    {
        var item = _library.GetItem(id);
        if (item is null || item.Missing)
            throw new SubtitleException(404, "Video not found.");
        var library = _library.GetLibrary(item.LibraryId)
            ?? throw new SubtitleException(404, "Library not found.");
        var path = MediaPathResolver.ResolveExistingFile(library, item)
            ?? throw new SubtitleException(404, "The video file could not be found.");
        return (item, library, path);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Fingerprint(MediaItemRecord item) =>
        Hash($"{item.Id}|{item.SizeBytes}|{item.LastWriteUtc.Ticks}");

    private string SavedDirectory(string id) => Path.Combine(_root, "saved", Hash(id));

    private bool OnlineAllowed(MediaItemRecord item, LibraryRecord library)
    {
        var display = _metadata.GetLibraryItem(item.Id);
        return !string.Equals(library.Kind, "homevideos", StringComparison.OrdinalIgnoreCase) &&
               display is not null && display.MediaKind != "homevideo";
    }

    public async Task<SubtitleList> ListAsync(string id, CancellationToken ct)
    {
        var (item, library, _) = Resolve(id);
        var (tracks, imageCount) = await DiscoverAsync(id, ct);
        string? notice = null;
        if (imageCount > 0)
            notice = "This video also contains image-based English subtitles, which cannot be displayed with custom fonts and colours.";
        return new SubtitleList(tracks.Select(t => t.Track).ToList(), OnlineAllowed(item, library), notice);
    }

    private static bool IsEnglish(string language) =>
        Regex.IsMatch(language.Trim(), @"^(en|eng|english)([-_].*)?$", RegexOptions.IgnoreCase);

    private static bool IsUnknown(string language) =>
        string.IsNullOrWhiteSpace(language) || language.Equals("und", StringComparison.OrdinalIgnoreCase);

    private async Task<(List<LocalTrack> Tracks, int ImageCount)> DiscoverAsync(string id, CancellationToken ct)
    {
        var (item, _, path) = Resolve(id);
        var tracks = new List<LocalTrack>();
        var imageCount = 0;
        string? probeError = null;

        try
        {
            var key = Fingerprint(item) + Hash(path);
            if (!_probes.TryGetValue(key, out var probe))
            {
                var json = await RunAsync(ToolPath.ResolveFfprobe(_options.FfprobePath),
                [
                    "-v", "error", "-print_format", "json", "-show_streams",
                    "-protocol_whitelist", "file", "-format_whitelist", LocalSecurity.MediaFormats, path
                ], ct, TimeSpan.FromSeconds(30));
                using var doc = JsonDocument.Parse(json);
                var streams = new List<Embedded>();
                foreach (var stream in Array(doc.RootElement, "streams"))
                {
                    if (Str(stream, "codec_type") != "subtitle") continue;
                    var tags = Prop(stream, "tags");
                    var disposition = Prop(stream, "disposition");
                    streams.Add(new Embedded(
                        (int)Num(stream, "index"), Str(stream, "codec_name"),
                        Str(tags, "language"), Str(tags, "title"),
                        Num(disposition, "forced") == 1, Num(disposition, "default") == 1,
                        Num(disposition, "hearing_impaired") == 1));
                }
                probe = new ProbeSubtitles(streams);
                if (_probes.Count > 500) _probes.Clear();
                _probes[key] = probe;
            }

            foreach (var stream in probe.Streams)
            {
                var english = IsEnglish(stream.Language) ||
                    (IsUnknown(stream.Language) && Regex.IsMatch(stream.Title, @"\b(english|eng)\b", RegexOptions.IgnoreCase));
                var unknown = IsUnknown(stream.Language) &&
                    (string.IsNullOrWhiteSpace(stream.Title) ||
                     Regex.IsMatch(stream.Title, @"^(subtitles?|sdh|cc|forced|full)$", RegexOptions.IgnoreCase));
                if (!english && !unknown) continue;
                if (!TextCodecs.Contains(stream.Codec))
                {
                    if (english) imageCount++;
                    continue;
                }
                var forced = stream.Forced || Regex.IsMatch(stream.Title, @"\bforced\b", RegexOptions.IgnoreCase);
                var label = english ? "English" : "Embedded subtitles (language unspecified)";
                if (english && !string.IsNullOrWhiteSpace(stream.Title) &&
                    !Regex.IsMatch(stream.Title, @"^(english|eng|en)$", RegexOptions.IgnoreCase))
                    label += " - " + stream.Title;
                else if (stream.HearingImpaired) label += " - SDH";
                if (forced && !label.Contains("forced", StringComparison.OrdinalIgnoreCase)) label += " - forced only";
                label += " (embedded)";
                tracks.Add(new LocalTrack(new SubtitleTrack($"embedded-{stream.Index}", label, "embedded", forced),
                    path, stream.Index));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read embedded subtitles for {ItemId}", id);
            probeError = ex.Message;
        }

        try
        {
            foreach (var file in FindExternal(path))
            {
                var name = Path.GetFileName(file.Path);
                var label = file.English ? "English" : "Subtitle file (language unspecified)";
                if (file.Forced) label += " - forced only";
                label += $" ({name})";
                var relative = Path.GetRelativePath(Path.GetDirectoryName(path)!, file.Path);
                tracks.Add(new LocalTrack(
                    new SubtitleTrack("external-" + Hash(relative.ToLowerInvariant())[..20], label, "external", file.Forced),
                    file.Path, null));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read subtitle files for {ItemId}", id);
        }

        foreach (var saved in ReadSaved(item))
        {
            tracks.Add(new LocalTrack(new SubtitleTrack(saved.Id, saved.Label, saved.Source),
                Path.Combine(SavedDirectory(id), saved.Id + ".vtt"), null));
        }

        if (tracks.Count == 0 && probeError is not null)
            throw new SubtitleException(422, "Unable to read the video's subtitle information.");

        // Prefer full English subtitles, with explicit English tracks before unspecified ones.
        var ordered = tracks
            .OrderBy(t => t.Track.Forced ? 1 : 0)
            .ThenBy(t => t.Track.Label.Contains("language unspecified", StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(t => t.Track.Source switch { "embedded" => 0, "external" => 1, "uploaded" => 2, _ => 3 })
            .ToList();
        return (ordered, imageCount);
    }

    private sealed record ExternalSubtitle(string Path, bool English, bool Forced);

    private static ExternalSubtitle? MatchExternal(string file, string video)
    {
        var extension = Path.GetExtension(file);
        if (!ExternalExtensions.Contains(extension)) return null;
        var name = Path.GetFileNameWithoutExtension(file);
        var videoName = Path.GetFileName(video);
        var videoBase = Path.GetFileNameWithoutExtension(video);

        string suffix;
        if (name.Equals(videoBase, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(videoName, StringComparison.OrdinalIgnoreCase))
            suffix = "";
        else if (name.StartsWith(videoName + ".", StringComparison.OrdinalIgnoreCase))
            suffix = name[(videoName.Length + 1)..];
        else if (name.Length > videoBase.Length && name.StartsWith(videoBase, StringComparison.OrdinalIgnoreCase) &&
                 name[videoBase.Length] is '.' or '_' or '-' or ' ')
            suffix = name[(videoBase.Length + 1)..];
        else
            return null;

        return ClassifyExternal(file, suffix);
    }

    private static ExternalSubtitle? ClassifyExternal(string file, string suffix)
    {
        if (suffix.Length == 0) return new ExternalSubtitle(file, false, false);
        var tokens = Regex.Split(suffix.ToLowerInvariant(), @"[.\s_\-\[\]()]+")
            .Where(t => t.Length > 0).ToArray();
        var english = false;
        var forced = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token is "en" or "eng" or "english")
            {
                english = true;
                if (i + 1 < tokens.Length && tokens[i + 1] is "us" or "gb" or "au" or "ca") i++;
            }
            else if (token == "forced") forced = true;
            else if (token is "sdh" or "cc" or "hi" or "default" or "full" or "sub" or "subs") { }
            else return null;
        }
        return new ExternalSubtitle(file, english, forced);
    }

    private static IEnumerable<ExternalSubtitle> FindExternal(string video)
    {
        var directory = Path.GetDirectoryName(video)!;
        var files = Directory.GetFiles(directory);
        var otherVideos = files.Where(f => MediaFileScanner.Extensions.Contains(Path.GetExtension(f)) &&
                                           !string.Equals(f, video, StringComparison.OrdinalIgnoreCase)).ToArray();
        var result = new List<ExternalSubtitle>();
        foreach (var file in files)
        {
            var match = MatchExternal(file, video);
            if (match is null) continue;
            var baseLength = Path.GetFileNameWithoutExtension(video).Length;
            if (otherVideos.Any(other =>
                    Path.GetFileNameWithoutExtension(other).Length > baseLength &&
                    MatchExternal(file, other) is not null))
                continue;
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
            result.Add(match);
        }

        foreach (var folderName in new[] { "Subs", "Sub", "Subtitles", "Subtitle" })
        {
            var folder = Path.Combine(directory, folderName);
            if (!Directory.Exists(folder) ||
                (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var file in Directory.GetFiles(folder))
            {
                if (!ExternalExtensions.Contains(Path.GetExtension(file)) ||
                    (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                var match = MatchExternal(file, video);
                if (match is null && otherVideos.Length == 0)
                {
                    var generic = Path.GetFileNameWithoutExtension(file);
                    generic = Regex.Replace(generic, @"^\d+[_ .-]+", "");
                    if (generic.Length > 0)
                    {
                        match = ClassifyExternal(file, generic);
                        if (match is { English: false }) match = null;
                    }
                }
                if (match is not null) result.Add(match);
            }
        }
        return result.DistinctBy(r => r.Path, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<string> GetContentAsync(string id, string trackId, CancellationToken ct)
    {
        var (item, _, _) = Resolve(id);
        var (tracks, _) = await DiscoverAsync(id, ct);
        var track = tracks.FirstOrDefault(t => t.Track.Id == trackId)
            ?? throw new SubtitleException(404, "Subtitle track not found.");

        if (track.Track.Source is "online" or "uploaded")
            return await File.ReadAllTextAsync(track.Path, ct);

        var info = new FileInfo(track.Path);
        var cacheKey = Hash($"{Fingerprint(item)}|{trackId}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
        var cache = Path.Combine(_root, "cache", cacheKey + ".vtt");
        if (File.Exists(cache)) return await File.ReadAllTextAsync(cache, ct);

        await _extractGate.WaitAsync(ct);
        try
        {
            if (File.Exists(cache)) return await File.ReadAllTextAsync(cache, ct);
            string content;
            if (track.StreamIndex is int index)
            {
                content = await ExtractAsync(track.Path, index, null, ct);
            }
            else
            {
                if (info.Length > MaxSubtitleBytes)
                    throw new SubtitleException(400, "The subtitle file is too large.");
                content = await ConvertExternalAsync(await File.ReadAllBytesAsync(track.Path, ct),
                    Path.GetExtension(track.Path), ct);
            }
            await WriteAtomicAsync(cache, content, ct);
            return content;
        }
        finally
        {
            _extractGate.Release();
        }
    }

    private async Task<string> ConvertExternalAsync(byte[] bytes, string extension, CancellationToken ct)
    {
        var text = SubtitleConverter.Decode(bytes);
        extension = extension.ToLowerInvariant();
        if (extension is ".ass" or ".ssa")
        {
            var temp = Path.Combine(_root, "cache", Guid.NewGuid().ToString("N") + ".ass");
            try
            {
                await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false), ct);
                return await ExtractAsync(temp, 0, "ass", ct);
            }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
        return SubtitleConverter.ToWebVtt(text);
    }

    private async Task<string> ExtractAsync(string path, int index, string? format, CancellationToken ct)
    {
        var args = new List<string> { "-v", "error", "-nostdin", "-protocol_whitelist", "file" };
        if (format is not null)
        {
            args.AddRange(["-f", format]);
        }
        else
        {
            args.AddRange(["-format_whitelist", LocalSecurity.MediaFormats]);
        }
        args.AddRange(["-i", path, "-map", $"0:{index}", "-c:s", "webvtt", "-f", "webvtt", "pipe:1"]);
        var ffmpeg = ToolPath.Resolve("ffmpeg", "ffmpeg.exe", "ffmpeg");
        var ffprobe = ToolPath.ResolveFfprobe(_options.FfprobePath);
        if (Path.IsPathRooted(ffprobe))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(ffprobe)!, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(sibling)) ffmpeg = sibling;
        }
        var output = await RunAsync(ffmpeg, args, ct, TimeSpan.FromMinutes(3));
        return SubtitleConverter.ToWebVtt(output);
    }

    private static async Task<string> RunAsync(string executable, IEnumerable<string> args, CancellationToken ct, TimeSpan timeout)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        process.Start();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(linked.Token);
            var error = process.StandardError.ReadToEndAsync(linked.Token);
            await process.WaitForExitAsync(linked.Token);
            var text = await output;
            var errors = await error;
            if (process.ExitCode != 0)
                throw new SubtitleException(422, "Unable to extract these subtitles. " + errors.Trim());
            return text;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            if (!ct.IsCancellationRequested)
                throw new SubtitleException(504, "Reading the subtitles took too long.");
            throw;
        }
    }

    private List<SavedSubtitle> ReadSaved(MediaItemRecord item)
    {
        var directory = SavedDirectory(item.Id);
        var result = new List<SavedSubtitle>();
        if (!Directory.Exists(directory)) return result;
        foreach (var file in Directory.GetFiles(directory, "*.json").OrderBy(File.GetCreationTimeUtc))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<SavedSubtitle>(File.ReadAllText(file));
                if (saved is not null && Regex.IsMatch(saved.Id, @"^saved-[a-f0-9]{32}$") &&
                    saved.Fingerprint == Fingerprint(item) &&
                    File.Exists(Path.Combine(directory, saved.Id + ".vtt")))
                    result.Add(saved);
            }
            catch (JsonException) { }
        }
        return result;
    }

    private async Task<SubtitleTrack> SaveAsync(MediaItemRecord item, string content, string label, string source, CancellationToken ct)
    {
        var directory = SavedDirectory(item.Id);
        var existing = ReadSaved(item);
        foreach (var saved in existing)
        {
            if (await File.ReadAllTextAsync(Path.Combine(directory, saved.Id + ".vtt"), ct) == content)
                return new SubtitleTrack(saved.Id, saved.Label, saved.Source);
        }
        Directory.CreateDirectory(directory);
        var id = "saved-" + Guid.NewGuid().ToString("N");
        var record = new SavedSubtitle(id, label, source, Fingerprint(item));
        await WriteAtomicAsync(Path.Combine(directory, id + ".vtt"), content, ct);
        await WriteAtomicAsync(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(record), ct);
        return new SubtitleTrack(id, label, source);
    }

    public async Task<SubtitleTrack> UploadAsync(string id, string fileName, byte[] bytes, CancellationToken ct)
    {
        var (item, _, _) = Resolve(id);
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (!ExternalExtensions.Contains(extension))
            throw new SubtitleException(400, "Choose an English .srt, .vtt, .ass, or .ssa subtitle file.");
        if (bytes.Length == 0 || bytes.Length > MaxSubtitleBytes)
            throw new SubtitleException(400, "Choose a subtitle file smaller than 5 MB.");
        var content = await ConvertExternalAsync(bytes, extension, ct);
        return await SaveAsync(item, content, $"English ({Path.GetFileName(fileName)})", "uploaded", ct);
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content, new UTF8Encoding(false), ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static JsonElement Prop(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string Str(JsonElement element, string name)
    {
        var value = Prop(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" :
            value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
    }

    private static double Num(JsonElement element, string name)
    {
        var value = Prop(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : 0;
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name)
    {
        var value = Prop(element, name);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }
}

public sealed class SubtitleException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
