using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BenosMediaServer.Server;

public static class UpdateStatus
{
    public static void MapUpdateEndpoints(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<LibraryStore>();
        var directory = Path.Combine(store.DataDirectory, "updates");
        Directory.CreateDirectory(directory);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenPath = Path.Combine(directory, "shutdown-token");
        File.WriteAllText(tokenPath, token);

        app.MapGet("/api/updates", () =>
        {
            var path = Path.Combine(directory, "status.json");
            if (!File.Exists(path))
                return Results.Ok(new { state = "not-run", messages = Array.Empty<string>() });
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                return Results.Json(document.RootElement.Clone());
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return Results.Ok(new { state = "running", messages = Array.Empty<string>() });
            }
        });

        app.MapPost("/api/updates/shutdown", (HttpRequest request, IHostApplicationLifetime lifetime) =>
        {
            var supplied = request.Headers["X-Benos-Shutdown"].ToString();
            if (!CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
                    SHA256.HashData(Encoding.UTF8.GetBytes(token))))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
                lifetime.StopApplication();
            });
            return Results.Accepted();
        });
    }
}
