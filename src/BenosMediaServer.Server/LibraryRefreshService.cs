using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class RefreshStatus
{
    public string State { get; set; } = "idle";
    public string? Message { get; set; }
    public int Processed { get; set; }
    public int Total { get; set; }
    public int Matched { get; set; }
    public int Failed { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
}

public sealed class LibraryRefreshService
{
    private readonly LibraryScanService _scanner;
    private readonly LibraryStore _libraryStore;
    private readonly MetadataStore _metadataStore;
    private readonly MetadataClients _clients;
    private readonly ArtworkService _artwork;
    private readonly IOptions<ServerOptions> _options;
    private readonly ILogger<LibraryRefreshService> _logger;
    private readonly MovieMetadataService? _movies;
    private readonly object _gate = new();
    private Task? _running;

    public LibraryRefreshService(
        LibraryScanService scanner,
        LibraryStore libraryStore,
        MetadataStore metadataStore,
        MetadataClients clients,
        ArtworkService artwork,
        IOptions<ServerOptions> options,
        ILogger<LibraryRefreshService> logger,
        MovieMetadataService? movies = null)
    {
        _movies = movies;
        _scanner = scanner;
        _libraryStore = libraryStore;
        _metadataStore = metadataStore;
        _clients = clients;
        _artwork = artwork;
        _options = options;
        _logger = logger;
    }

    public RefreshStatus Status { get; } = new();

    public bool TryStart(bool scanFiles, bool refreshMetadata)
    {
        lock (_gate)
        {
            if (_running is { IsCompleted: false })
            {
                return false;
            }

            Status.State = "starting";
            Status.Message = "Library update queued.";
            Status.Processed = 0;
            Status.Total = 0;
            Status.Matched = 0;
            Status.Failed = 0;
            Status.StartedUtc = DateTime.UtcNow;
            Status.FinishedUtc = null;
            _running = Task.Run(() => RunAsync(scanFiles, refreshMetadata, CancellationToken.None));
            return true;
        }
    }

    public async Task RunAsync(bool scanFiles, bool refreshMetadata, CancellationToken cancellationToken)
    {
        try
        {
            if (scanFiles)
            {
                Status.State = "scanning";
                Status.Message = "Scanning library folders.";
                await _scanner.ScanAsync(cancellationToken);
            }

            if (refreshMetadata)
            {
                await EnrichAsync(cancellationToken);
            }

            if (refreshMetadata)
                _movies?.RequestUpdate();

            Status.State = "idle";
            Status.Message = "Library update finished.";
            Status.FinishedUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Library refresh failed.");
            Status.State = "error";
            Status.Message = ex.Message;
            Status.FinishedUtc = DateTime.UtcNow;
        }
    }

    private async Task EnrichAsync(CancellationToken cancellationToken)
    {
        Status.State = "matching";
        var libraries = _options.Value.Libraries.ToDictionary(library => library.Id, StringComparer.OrdinalIgnoreCase);
        var items = _libraryStore.GetItems(null).Where(item => !item.Missing).ToList();
        Status.Total = items.Count;
        Status.Processed = 0;
        Status.Message = "Matching titles and caching artwork.";

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var skipDelay = false;
            try
            {
                var previous = _metadataStore.Get(item.Id);
                skipDelay = previous is { MatchStatus: "locked" } ||
                    (previous is { MatchStatus: "matched" or "local" } &&
                     !string.IsNullOrWhiteSpace(previous.PosterFile) && File.Exists(previous.PosterFile));
                await EnrichItemAsync(item, libraries, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Status.Failed++;
                _logger.LogWarning(ex, "Metadata refresh failed for {File}", item.FileName);
            }

            Status.Processed++;
            if (!skipDelay && item.LibraryId is not null && libraries.TryGetValue(item.LibraryId, out var library) &&
                !string.Equals(library.Kind, "homevideos", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(2500, cancellationToken);
            }
        }
    }

    internal Task EnrichSingleItemAsync(MediaItemRecord item, CancellationToken cancellationToken) =>
        EnrichItemAsync(item,
            _options.Value.Libraries.ToDictionary(library => library.Id, StringComparer.OrdinalIgnoreCase),
            cancellationToken);

    private async Task EnrichItemAsync(
        MediaItemRecord item,
        IReadOnlyDictionary<string, LibraryOptions> libraries,
        CancellationToken cancellationToken)
    {
        if (!libraries.TryGetValue(item.LibraryId, out var libraryOptions))
        {
            return;
        }

        // The file may have been renamed since the refresh started.
        item = _libraryStore.GetItem(item.Id) ?? item;
        var existing = _metadataStore.Get(item.Id);
        if (existing is { MatchStatus: "locked" })
        {
            return;
        }

        if (existing is { MatchStatus: "matched" } && !string.IsNullOrWhiteSpace(existing.PosterFile) && File.Exists(existing.PosterFile))
        {
            Status.Matched++;
            return;
        }

        if (existing is { MatchStatus: "local" } && !string.IsNullOrWhiteSpace(existing.PosterFile) && File.Exists(existing.PosterFile))
        {
            Status.Matched++;
            return;
        }

        var parsed = FilenameParser.Parse(item.FileName, libraryOptions.Kind);
        var library = _libraryStore.GetLibrary(item.LibraryId) ?? new LibraryRecord
        {
            Id = libraryOptions.Id,
            Name = libraryOptions.Name,
            Kind = libraryOptions.Kind,
            Path = libraryOptions.Path
        };
        var mediaPath = MediaPathResolver.ResolveExistingFile(library, item);

        RemoteMetadata? remote = null;
        if (parsed.MediaKind == "homevideo")
        {
            // Home videos stay local and are not sent to metadata providers.
        }
        else if (parsed.MediaKind == "episode" && !string.IsNullOrWhiteSpace(parsed.ShowTitle))
        {
            remote = await _clients.FindShowAsync(parsed.ShowTitle, cancellationToken);
        }
        else
        {
            remote = await _clients.FindMovieAsync(parsed.Title, parsed.Year, cancellationToken);
        }

        var dto = new LibraryItemDto
        {
            Id = item.Id,
            LibraryId = item.LibraryId,
            RelativePath = item.RelativePath,
            FileName = item.FileName,
            Title = parsed.Title,
            MediaKind = parsed.MediaKind,
            MatchStatus = "unmatched",
            ProbeError = item.ProbeError
        };

        string? posterFile = existing?.PosterFile;
        if (mediaPath is not null)
        {
            posterFile = await _artwork.EnsurePosterAsync(dto, mediaPath, _clients, remote, cancellationToken)
                ?? posterFile;
        }

        var matched = remote is not null || parsed.MediaKind == "homevideo";
        if (matched)
        {
            Status.Matched++;
        }

        _metadataStore.Upsert(new MetadataRecord
        {
            ItemId = item.Id,
            Title = remote?.Title ?? parsed.Title,
            Year = remote?.Year ?? parsed.Year,
            MediaKind = parsed.MediaKind,
            ShowTitle = parsed.ShowTitle ?? (parsed.MediaKind == "episode" ? remote?.Title : null),
            Season = parsed.Season,
            Episode = parsed.Episode,
            Overview = remote?.Overview,
            Genres = remote?.Genres,
            Source = remote?.Source ?? (parsed.MediaKind == "homevideo" ? "filename" : "filename"),
            SourceId = remote?.SourceId,
            PosterFile = posterFile,
            MatchStatus = remote is not null ? "matched" : parsed.MediaKind == "homevideo" ? "local" : "parsed",
            UpdatedUtc = DateTime.UtcNow
        });
    }
}
