using BenosMediaServer.Server;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
if (builder.Environment.IsDevelopment())
{
    builder.Configuration.AddJsonFile("appsettings.Development.local.json", optional: true, reloadOnChange: true);
}
builder.Host.UseWindowsService();
builder.Services.Configure<ServerOptions>(builder.Configuration.GetSection(ServerOptions.SectionName));
builder.Services.AddSingleton<LibraryStore>();
builder.Services.AddSingleton<MetadataStore>();
builder.Services.AddSingleton<MetadataClients>();
builder.Services.AddSingleton<FfprobeClient>();
builder.Services.AddSingleton<LibraryScanService>();
builder.Services.AddSingleton<ArtworkService>();
builder.Services.AddSingleton<LibraryRefreshService>();
builder.Services.AddSingleton<PlaybackService>();
builder.Services.AddSingleton<EditService>();
builder.Services.AddSingleton<RemovalService>();
builder.Services.AddSingleton<TorrentService>();
builder.Services.AddHostedService(services => services.GetRequiredService<TorrentService>());
builder.Services.AddSingleton<LocationService>();
builder.Services.AddSingleton<MovieDetailsService>();
builder.Services.AddSingleton<MovieMetadataService>();
builder.Services.AddHostedService(services => services.GetRequiredService<MovieMetadataService>());
builder.Services.AddSingleton<NewMovieMetadataService>();
builder.Services.AddSingleton<RenameService>();
builder.Services.AddSingleton<SubtitleService>();

var startupOptions = builder.Configuration.GetSection(ServerOptions.SectionName).Get<ServerOptions>() ?? new ServerOptions();
if (!LocalSecurity.IsLoopbackHost(startupOptions.BindAddress))
    throw new InvalidOperationException("The server must bind to a loopback address because it does not provide user authentication.");
var bindAddress = startupOptions.BindAddress.Contains(':') && !startupOptions.BindAddress.StartsWith('[')
    ? $"[{startupOptions.BindAddress}]" : startupOptions.BindAddress;
builder.WebHost.UseUrls($"http://{bindAddress}:{startupOptions.Port}");

var app = builder.Build();
app.UseLocalSecurity();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        context.Context.Response.Headers.CacheControl = "no-cache";
    }
});

app.MapEditEndpoints();
app.MapMovieDetailsEndpoints();
app.MapSeriesEndpoints();
app.MapRemovalEndpoints();
app.MapTorrentEndpoints();
app.MapUpdateEndpoints();
app.MapNewMovieMetadataEndpoints();
app.MapRenameEndpoints();
app.MapSubtitleEndpoints();
app.MapProgressEndpoints();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/status", (LibraryStore store, LibraryRefreshService refresh, MetadataClients metadata, IOptions<ServerOptions> options, IHostEnvironment environment) =>
{
    var server = options.Value;
    return Results.Ok(new
    {
        name = "BenosMediaServer",
        environment = environment.EnvironmentName,
        bindAddress = server.BindAddress,
        port = server.Port,
        dataDirectory = server.DataDirectory,
        databasePath = store.DatabasePath,
        libraryCount = server.Libraries.Count,
        ffprobePath = server.FfprobePath,
        tmdbConfigured = metadata.HasTmdbKey,
        refresh = refresh.Status
    });
});

app.MapGet("/api/libraries", (LibraryStore store, MetadataStore metadata, IOptions<ServerOptions> options) =>
{
    var stored = store.GetLibraries();
    if (stored.Count > 0)
    {
        var seriesCounts = metadata.GetLibraryItems(null, null)
            .Where(item => item.IsSeries)
            .GroupBy(item => item.LibraryId)
            .ToDictionary(group => group.Key, group => group.Count());
        foreach (var library in stored)
        {
            if (seriesCounts.TryGetValue(library.Id, out var count))
            {
                library.SeriesCount = count;
                library.ItemCount = Math.Max(0, library.ItemCount - count);
            }
        }
        return Results.Ok(stored);
    }

    var configured = options.Value.Libraries.Select(library => new LibraryRecord
    {
        Id = library.Id,
        Name = library.Name,
        Kind = library.Kind,
        Path = library.Path,
        Available = Directory.Exists(library.Path),
        LastScanUtc = null,
        ItemCount = 0
    });
    return Results.Ok(configured);
});

app.MapGet("/api/items", (LibraryStore store, string? libraryId) => Results.Ok(store.GetItems(libraryId)));

app.MapGet("/api/library/items", (MetadataStore metadata, string? libraryId, string? q) =>
    Results.Ok(metadata.GetLibraryItems(libraryId, q)));

app.MapGet("/api/library/items/{id}", async (
    MetadataStore metadata,
    LibraryStore store,
    LocationService locations,
    string id,
    CancellationToken cancellationToken) =>
{
    if (store.GetItem(id) is not { } media)
    {
        return Results.NotFound();
    }

    await locations.EnsureAsync(id, cancellationToken);
    var item = metadata.GetLibraryItem(id);
    if (item is null)
    {
        return Results.NotFound();
    }

    var library = store.GetLibrary(media.LibraryId);
    if (library is not null)
    {
        item.FilePath = Path.Combine(library.Path, media.RelativePath);
    }
    return Results.Ok(item);
});

app.MapGet("/api/library/items/{id}/poster", async (
    string id,
    HttpContext context,
    LibraryStore store,
    MetadataStore metadata,
    ArtworkService artwork,
    bool? original,
    CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-cache";
    if (original == true)
    {
        if (store.GetItem(id) is null)
        {
            return Results.NotFound();
        }
        var stored = metadata.Get(id)?.PosterFile;
        var originalPath = !string.IsNullOrWhiteSpace(stored) && File.Exists(stored) ? stored : metadata.PosterPath(id);
        return File.Exists(originalPath) ? Results.File(originalPath, ImageContentType(originalPath)) : Results.NotFound();
    }
    var item = store.GetItem(id);
    if (item is null)
    {
        return Results.NotFound();
    }

    var poster = artwork.GetPosterPath(id);
    if (poster is null)
    {
        var library = store.GetLibrary(item.LibraryId);
        var mediaPath = library is null ? null : MediaPathResolver.ResolveExistingFile(library, item);
        if (mediaPath is not null)
        {
            var destination = metadata.PosterPath(id);
            if (artwork.TryCreateThumbnail(mediaPath, destination))
            {
                poster = destination;
            }
        }
    }

    return poster is null ? Results.NotFound() : Results.File(poster, ImageContentType(poster));
});

app.MapGet("/api/library/items/{id}/stream", (string id, LibraryStore store) =>
{
    var item = store.GetItem(id);
    if (item is null)
    {
        return Results.NotFound();
    }

    var library = store.GetLibrary(item.LibraryId);
    var mediaPath = library is null ? null : MediaPathResolver.ResolveExistingFile(library, item);
    if (mediaPath is null)
    {
        return Results.NotFound();
    }

    var contentType = Path.GetExtension(mediaPath).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".avi" => "video/x-msvideo",
        _ => "application/octet-stream"
    };
    return Results.File(mediaPath, contentType, enableRangeProcessing: true);
});

app.MapGet("/api/library/items/{id}/playback", async (
    string id,
    LibraryStore store,
    PlaybackService playback,
    ILogger<PlaybackService> logger,
    CancellationToken cancellationToken) =>
{
    var item = store.GetItem(id);
    var library = item is null ? null : store.GetLibrary(item.LibraryId);
    var mediaPath = item is null || library is null ? null : MediaPathResolver.ResolveExistingFile(library, item);
    if (mediaPath is null)
    {
        return Results.NotFound();
    }

    if (!PlaybackService.NeedsBrowserConversion(mediaPath))
    {
        return Results.Ok(new { url = $"/api/library/items/{Uri.EscapeDataString(id)}/stream" });
    }

    try
    {
        await playback.PrepareAsync(id, mediaPath, cancellationToken);
        return Results.Ok(new { url = $"/api/library/items/{Uri.EscapeDataString(id)}/compatible-stream" });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        return Results.StatusCode(499);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Unable to prepare playback for {ItemId}", id);
        return Results.Problem("Unable to prepare this video for playback.", statusCode: 500);
    }
});

app.MapGet("/api/library/items/{id}/compatible-stream", async (
    string id,
    LibraryStore store,
    PlaybackService playback,
    ILogger<PlaybackService> logger,
    CancellationToken cancellationToken) =>
{
    var item = store.GetItem(id);
    var library = item is null ? null : store.GetLibrary(item.LibraryId);
    var mediaPath = item is null || library is null ? null : MediaPathResolver.ResolveExistingFile(library, item);
    if (mediaPath is null)
    {
        return Results.NotFound();
    }

    if (!PlaybackService.NeedsBrowserConversion(mediaPath))
    {
        return Results.NotFound();
    }

    try
    {
        var converted = await playback.PrepareAsync(id, mediaPath, cancellationToken);
        return Results.File(converted, "video/mp4", enableRangeProcessing: true);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        return Results.StatusCode(499);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Unable to stream converted video for {ItemId}", id);
        return Results.Problem("Unable to prepare this video for playback.", statusCode: 500);
    }
});

app.MapPost("/api/scan", async (LibraryScanService scanner, CancellationToken cancellationToken) =>
{
    var summary = await scanner.ScanAsync(cancellationToken);
    return Results.Ok(summary);
});

app.MapPost("/api/refresh", (LibraryRefreshService refresh) =>
{
    return refresh.TryStart(scanFiles: true, refreshMetadata: true)
        ? Results.Accepted("/api/refresh", refresh.Status)
        : Results.Conflict(refresh.Status);
});

app.MapGet("/api/refresh", (LibraryRefreshService refresh) => Results.Ok(refresh.Status));
app.MapGet("/api/movies/status", (MovieMetadataService movies) => Results.Ok(movies.Status));

app.MapPost("/api/metadata/refresh", (LibraryRefreshService refresh) =>
{
    return refresh.TryStart(scanFiles: false, refreshMetadata: true)
        ? Results.Accepted("/api/refresh", refresh.Status)
        : Results.Conflict(refresh.Status);
});

app.Run();

static string ImageContentType(string path)
{
    try
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (read >= 8 && header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return "image/png";
        if (read >= 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        if (read >= 3 && header[0] == 'G' && header[1] == 'I' && header[2] == 'F')
            return "image/gif";
    }
    catch (IOException)
    {
    }
    return "image/jpeg";
}

public partial class Program;
