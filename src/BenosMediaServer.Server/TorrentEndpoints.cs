using Microsoft.AspNetCore.Mvc;

namespace BenosMediaServer.Server;

public sealed record TorrentAction(bool DeleteFiles = false, string? LibraryId = null);
public sealed record TorrentLimits(long DownloadLimit, long UploadLimit);

public static class TorrentEndpoints
{
    public static void MapTorrentEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/torrents");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.Request.Headers["X-Benos-Request"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var host = http.Request.Host.Host;
            if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                !(System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            try
            {
                return await next(context);
            }
            catch (TorrentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
            {
                app.Logger.LogWarning(ex, "BitTorrent request failed");
                return Results.Json(new { error = $"The BitTorrent operation failed. {ex.Message}" }, statusCode: 502);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not BadHttpRequestException)
            {
                app.Logger.LogError(ex, "BitTorrent request failed");
                return Results.Json(new { error = $"The BitTorrent operation failed. {ex.Message}" }, statusCode: 500);
            }
        });

        group.MapGet("/", async (TorrentService torrents, CancellationToken ct) =>
            Results.Ok(new { status = torrents.Status(), torrents = await torrents.ListAsync(ct) }));

        group.MapPost("/start", async (TorrentService torrents) =>
        {
            await torrents.StartClientAsync(CancellationToken.None);
            return Results.Ok(torrents.Status());
        });
        group.MapPost("/stop", async (TorrentService torrents) =>
        {
            await torrents.StopClientAsync();
            return Results.Ok(torrents.Status());
        });
        group.MapPost("/add", async (HttpRequest request, TorrentService torrents, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                return Results.BadRequest(new { error = "Enter a magnet link or choose a .torrent file." });
            var form = await request.ReadFormAsync(ct);
            if (form.Files.Count > 1)
                return Results.BadRequest(new { error = "Choose one .torrent file at a time." });
            await torrents.AddAsync(form["magnet"].ToString(), form.Files.GetFile("torrent"),
                form["libraryId"].ToString(), form["seed"] == "true", ct);
            return Results.Ok(new { added = true });
        }).WithMetadata(new RequestSizeLimitAttribute(6 * 1024 * 1024));

        group.MapPost("/limits", async (TorrentLimits limits, TorrentService torrents, CancellationToken ct) =>
        {
            await torrents.SetLimitsAsync(limits.DownloadLimit, limits.UploadLimit, ct);
            return Results.Ok(torrents.Status());
        });
        group.MapPost("/{hash}/{action}", async (string hash, string action, TorrentAction input,
            TorrentService torrents, CancellationToken ct) =>
        {
            await torrents.ActionAsync(hash, action, input.DeleteFiles, input.LibraryId, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
