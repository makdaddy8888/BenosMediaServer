using System.Diagnostics;

namespace BenosMediaServer.Server;

public sealed class ArtworkService
{
    private readonly MetadataStore _metadata;
    private readonly ILogger<ArtworkService> _logger;

    public ArtworkService(MetadataStore metadata, ILogger<ArtworkService> logger)
    {
        _metadata = metadata;
        _logger = logger;
    }

    public string? GetPosterPath(string itemId)
    {
        var custom = _metadata.GetCustomPoster(itemId);
        if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom))
        {
            return custom;
        }

        var metadata = _metadata.Get(itemId);
        if (!string.IsNullOrWhiteSpace(metadata?.PosterFile) && File.Exists(metadata.PosterFile))
        {
            return metadata.PosterFile;
        }

        var fallback = _metadata.PosterPath(itemId);
        return File.Exists(fallback) ? fallback : null;
    }

    public async Task<string?> EnsurePosterAsync(LibraryItemDto item, string mediaPath, MetadataClients clients, RemoteMetadata? remote, CancellationToken cancellationToken)
    {
        var destination = _metadata.PosterPath(item.Id);
        if (File.Exists(destination))
        {
            return destination;
        }

        if (!string.IsNullOrWhiteSpace(remote?.PosterUrl))
        {
            try
            {
                await clients.DownloadPosterAsync(remote.PosterUrl, destination, cancellationToken);
                return destination;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Poster download failed for {ItemId}", item.Id);
            }
        }

        if (item.MediaKind == "homevideo")
        {
            return TryCreateThumbnail(mediaPath, destination) ? destination : null;
        }

        return null;
    }

    public bool TryCreateThumbnail(string mediaPath, string destination)
    {
        try
        {
            var ffmpeg = ToolPath.Resolve("ffmpeg", "ffmpeg.exe", "ffmpeg");
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add("3");
            startInfo.ArgumentList.Add("-protocol_whitelist");
            startInfo.ArgumentList.Add("file");
            startInfo.ArgumentList.Add("-format_whitelist");
            startInfo.ArgumentList.Add(LocalSecurity.MediaFormats);
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(mediaPath);
            startInfo.ArgumentList.Add("-frames:v");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("-vf");
            startInfo.ArgumentList.Add("scale=400:-1");
            startInfo.ArgumentList.Add(destination);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(15000);
            return process.ExitCode == 0 && File.Exists(destination);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Thumbnail generation failed for {File}", mediaPath);
            return false;
        }
    }
}
