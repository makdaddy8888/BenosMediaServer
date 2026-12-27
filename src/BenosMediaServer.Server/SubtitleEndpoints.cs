using Microsoft.AspNetCore.Http.Features;

namespace BenosMediaServer.Server;

public static class SubtitleEndpoints
{
    public static void MapSubtitleEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/library/items/{id}/subtitles");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["X-Benos-Request"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                return await next(context);
            }
            catch (SubtitleException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            {
                return Results.Json(new { error = "The online subtitle service is unavailable. Please try again." }, statusCode: 502);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                app.Logger.LogWarning(ex, "Subtitle operation failed");
                return Results.Json(new { error = "Unable to read or save the subtitles." }, statusCode: 500);
            }
        });

        group.MapGet("", async (string id, SubtitleService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(id, ct)));

        group.MapGet("/{track}", async (string id, string track, SubtitleService service, CancellationToken ct) =>
            Results.Text(await service.GetContentAsync(id, track, ct), "text/vtt; charset=utf-8"));

        group.MapPost("/search", async (string id, SubtitleSearchInput input, SubtitleService service,
            MovieDetailsService details, CancellationToken ct) =>
            Results.Ok(await service.SearchOnlineAsync(id, input, details, ct)));

        group.MapPost("/download", async (string id, SubtitleDownloadInput input, SubtitleService service, CancellationToken ct) =>
            Results.Ok(await service.DownloadOnlineAsync(id, input.Key, ct)));

        group.MapPost("/auto", async (string id, SubtitleService service, MovieDetailsService details, CancellationToken ct) =>
            Results.Ok(await service.FindAutomaticallyAsync(id, details, ct)));

        group.MapPost("/upload", async (string id, string fileName, HttpContext context, SubtitleService service, CancellationToken ct) =>
        {
            var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 5 * 1024 * 1024;
            var bytes = await SubtitleService.ReadUploadAsync(context.Request.Body, ct);
            return Results.Ok(await service.UploadLockedAsync(id, fileName, bytes, ct));
        });
    }
}
