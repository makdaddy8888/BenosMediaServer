using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class LibraryScanService
{
    private readonly ServerOptions _options;
    private readonly LibraryStore _store;
    private readonly FfprobeClient _ffprobe;
    private readonly ILogger<LibraryScanService> _logger;
    private readonly LocationService _locations;

    public LibraryScanService(
        IOptions<ServerOptions> options,
        LibraryStore store,
        FfprobeClient ffprobe,
        ILogger<LibraryScanService> logger,
        LocationService locations)
    {
        _locations = locations;
        _options = options.Value;
        _store = store;
        _ffprobe = ffprobe;
        _logger = logger;
    }

    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public async Task<ScanSummary> ScanAsync(CancellationToken cancellationToken, bool moviesOnly = false)
    {
        await _scanGate.WaitAsync(cancellationToken);
        try
        {
            return await ScanCoreAsync(cancellationToken, moviesOnly);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    internal async Task<T> RunExclusiveAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        if (!await _scanGate.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken))
            throw new RenameException(409, "The library is being scanned. Try renaming the file again when the scan finishes.");
        try
        {
            return action();
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<ScanSummary> ScanCoreAsync(CancellationToken cancellationToken, bool moviesOnly)
    {
        var libraries = new List<LibraryRecord>();
        var probed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var library in _options.Libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (moviesOnly && !string.Equals(library.Kind, "movies", StringComparison.OrdinalIgnoreCase))
                continue;
            var available = Directory.Exists(library.Path);
            var present = new List<string>();
            var removed = _store.GetRemovedItemIds(library.Id);

            if (!available)
            {
                _logger.LogWarning("Library {LibraryId} path is unavailable.", library.Id);
            }
            else
            {
                foreach (var filePath in MediaFileScanner.FindMediaFiles(library.Path))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relativePath = Path.GetRelativePath(library.Path, filePath);
                    present.Add(relativePath);
                    var info = new FileInfo(filePath);
                    var existing = _store.FindItem(library.Id, relativePath);
                    if (existing is not null && removed.Contains(existing.Id))
                    {
                        skipped++;
                        continue;
                    }
                    if (existing is not null
                        && existing.SizeBytes == info.Length
                        && existing.LastWriteUtc == info.LastWriteTimeUtc
                        && existing.ProbeError is null
                        && !existing.Missing)
                    {
                        skipped++;
                        continue;
                    }

                    ProbeResult? probe = null;
                    string? probeError = null;
                    try
                    {
                        probe = await _ffprobe.ProbeAsync(filePath, cancellationToken);
                        probed++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        probeError = ex.Message;
                        failed++;
                        _logger.LogWarning(ex, "Probe failed for {File}", filePath);
                    }

                    var scannedItem = new MediaItemRecord
                    {
                        Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                        LibraryId = library.Id,
                        RelativePath = relativePath,
                        FileName = info.Name,
                        SizeBytes = info.Length,
                        LastWriteUtc = info.LastWriteTimeUtc,
                        Container = probe?.Container,
                        DurationSeconds = probe?.DurationSeconds,
                        VideoCodec = probe?.VideoCodec,
                        Width = probe?.Width,
                        Height = probe?.Height,
                        AudioCodec = probe?.AudioCodec,
                        Interlaced = probe?.Interlaced ?? false,
                        ProbeError = probeError,
                        Missing = false
                    };
                    _store.UpsertItem(scannedItem);
                    if (probe is not null)
                    {
                        _locations.Store(scannedItem, probe.Location);
                    }
                }

                _store.MarkMissingItems(library.Id, present);
            }

            var itemCount = present.Count;
            if (available)
            {
                var currentlyRemoved = _store.GetRemovedItemIds(library.Id);
                if (currentlyRemoved.Count > 0)
                {
                    var presentPaths = new HashSet<string>(present, StringComparer.OrdinalIgnoreCase);
                    itemCount -= _store.GetItems(library.Id)
                        .Count(item => currentlyRemoved.Contains(item.Id) && presentPaths.Contains(item.RelativePath));
                }
            }

            var record = new LibraryRecord
            {
                Id = library.Id,
                Name = library.Name,
                Kind = library.Kind,
                Path = library.Path,
                Available = available,
                LastScanUtc = DateTime.UtcNow,
                ItemCount = itemCount
            };
            _store.UpsertLibrary(record);
            libraries.Add(record);
        }

        return new ScanSummary(libraries, probed, skipped, failed);
    }
}

public sealed record ScanSummary(
    IReadOnlyList<LibraryRecord> Libraries,
    int Probed,
    int Skipped,
    int Failed);
