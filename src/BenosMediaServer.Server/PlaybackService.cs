using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class PlaybackService
{
    private const long CacheLimitBytes = 5L * 1024 * 1024 * 1024;
    private readonly FfprobeClient _ffprobe;
    private readonly ServerOptions _options;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<PlaybackService> _logger;
    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PlaybackService(
        LibraryStore store,
        FfprobeClient ffprobe,
        IOptions<ServerOptions> options,
        IHostApplicationLifetime lifetime,
        ILogger<PlaybackService> logger)
    {
        _ffprobe = ffprobe;
        _options = options.Value;
        _lifetime = lifetime;
        _logger = logger;
        _cacheDirectory = Path.Combine(store.DataDirectory, "playback-cache");
    }

    public static bool NeedsBrowserConversion(string mediaPath) =>
        Path.GetExtension(mediaPath).ToLowerInvariant() is ".mts" or ".m2ts" or ".ts";

    public async Task<string> PrepareAsync(string id, string mediaPath, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.ApplicationStopping);
        var token = linked.Token;
        var source = new FileInfo(mediaPath);
        var identity = $"v1|{id}|{source.FullName}|{source.Length}|{source.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        var destination = Path.Combine(_cacheDirectory, hash + ".mp4");

        if (File.Exists(destination))
        {
            Touch(destination);
            return destination;
        }

        await _gate.WaitAsync(token);
        try
        {
            if (File.Exists(destination))
            {
                Touch(destination);
                return destination;
            }

            Directory.CreateDirectory(_cacheDirectory);
            var probe = await _ffprobe.ProbeAsync(mediaPath, token);
            if (probe.VideoCodec is null)
            {
                throw new InvalidOperationException("The media file does not contain a video stream.");
            }

            var copyVideo = probe.VideoCodec == "h264" && probe.PixelFormat is "yuv420p" or "yuvj420p";
            var temporary = Path.Combine(_cacheDirectory, hash + "." + Guid.NewGuid().ToString("N") + ".partial.mp4");
            try
            {
                var result = await ConvertAsync(mediaPath, temporary, probe, copyVideo, token);
                if (!result.Success && copyVideo)
                {
                    _logger.LogWarning("Remuxing {ItemId} failed; retrying with video transcoding.", id);
                    result = await ConvertAsync(mediaPath, temporary, probe, copyVideo: false, token);
                }

                if (!result.Success || !File.Exists(temporary) || new FileInfo(temporary).Length == 0)
                {
                    throw new InvalidOperationException("FFmpeg could not prepare the video for browser playback.");
                }

                File.Move(temporary, destination, overwrite: true);
                TrimCache(destination);
                return destination;
            }
            finally
            {
                TryDelete(temporary);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void DeleteCachedCopies(MediaItemRecord item, LibraryRecord library)
    {
        try
        {
            var fullName = Path.GetFullPath(Path.Combine(library.Path, item.RelativePath));
            var identity = $"v1|{item.Id}|{fullName}|{item.SizeBytes}|{item.LastWriteUtc.Ticks}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
            TryDelete(Path.Combine(_cacheDirectory, hash + ".mp4"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Unable to remove cached playback for {ItemId}", item.Id);
        }
    }

    internal void MoveCachedCopy(MediaItemRecord item, string from, string to)
    {
        try
        {
            string CachePath(string path)
            {
                var identity = $"v1|{item.Id}|{Path.GetFullPath(path)}|{item.SizeBytes}|{item.LastWriteUtc.Ticks}";
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
                return Path.Combine(_cacheDirectory, hash + ".mp4");
            }
            var source = CachePath(from);
            var destination = CachePath(to);
            if (File.Exists(source) && !File.Exists(destination))
                File.Move(source, destination, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Unable to move cached playback for {ItemId}", item.Id);
        }
    }

    private async Task<(bool Success, string Error)> ConvertAsync(
        string mediaPath, string output, ProbeResult probe, bool copyVideo, CancellationToken token)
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

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-protocol_whitelist", "file", "-format_whitelist", LocalSecurity.MediaFormats, "-i", mediaPath,
            "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn"
        };

        if (copyVideo)
        {
            args.AddRange(["-c:v", "copy"]);
        }
        else
        {
            args.AddRange([
                "-vf", "yadif=0:-1:1,scale=trunc(iw/2)*2:trunc(ih/2)*2",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p"
            ]);
        }

        if (probe.AudioCodec == "aac")
        {
            args.AddRange(["-c:a", "copy"]);
        }
        else
        {
            args.AddRange(["-c:a", "aac", "-ac", "2", "-b:a", "192k"]);
        }

        args.AddRange(["-movflags", "+faststart", "-f", "mp4", output]);
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = info };
        token.ThrowIfCancellationRequested();
        process.Start();
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(token);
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
            await errorTask;
            throw;
        }

        var error = await errorTask;
        if (process.ExitCode != 0)
        {
            _logger.LogWarning("FFmpeg playback conversion exited with {ExitCode}: {Error}", process.ExitCode, error);
        }

        return (process.ExitCode == 0, error);
    }

    private void TrimCache(string current)
    {
        try
        {
            var files = new DirectoryInfo(_cacheDirectory).GetFiles("*.mp4")
                .Where(file => !file.Name.EndsWith(".partial.mp4", StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file.LastAccessTimeUtc)
                .ToList();
            var total = files.Sum(file => file.Length);
            foreach (var file in files)
            {
                if (total <= CacheLimitBytes)
                {
                    break;
                }

                if (string.Equals(file.FullName, current, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var length = file.Length;
                if (TryDelete(file.FullName))
                {
                    total -= length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to clean the playback cache.");
        }
    }

    private static void Touch(string path)
    {
        try
        {
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
