using System.Net;
using System.Net.Http.Json;
using BenosMediaServer.Server;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace BenosMediaServer.Server.Tests;

public class LibraryApiTests : IClassFixture<BenosAppFactory>
{
    private readonly BenosAppFactory _factory;

    public LibraryApiTests(BenosAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task MtsPlayback_ConvertsToCachedSeekableMp4AndPreservesOriginal()
    {
        var client = _factory.CreateClient();
        var source = Path.Combine(_factory.MediaRoot, "camera.MTS");
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ToolPath.Resolve("ffmpeg", "ffmpeg.exe", "ffmpeg"),
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in new[]
            {
                "-y", "-loglevel", "error", "-i", Path.Combine(_factory.MediaRoot, "sample.mp4"),
                "-c:v", "copy", "-c:a", "ac3", "-f", "mpegts", source
            })
            {
                info.ArgumentList.Add(arg);
            }

            using (var process = System.Diagnostics.Process.Start(info)!)
            {
                await process.WaitForExitAsync();
                Assert.Equal(0, process.ExitCode);
            }

            var original = await File.ReadAllBytesAsync(source);
            (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
            var items = await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items?libraryId=test");
            var mts = Assert.Single(items!, item => item.FileName == "camera.MTS");
            var mp4 = Assert.Single(items!, item => item.FileName == "sample.mp4");

            var direct = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/library/items/{mp4.Id}/playback");
            Assert.Equal($"/api/library/items/{mp4.Id}/stream", direct.GetProperty("url").GetString());

            var prepared = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/library/items/{mts.Id}/playback");
            var url = prepared.GetProperty("url").GetString()!;
            Assert.Equal($"/api/library/items/{mts.Id}/compatible-stream", url);

            var response = await client.GetAsync(url);
            response.EnsureSuccessStatusCode();
            Assert.Equal("video/mp4", response.Content.Headers.ContentType?.MediaType);
            var converted = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal("ftyp", System.Text.Encoding.ASCII.GetString(converted, 4, 4));

            using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, url);
            rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 31);
            var range = await client.SendAsync(rangeRequest);
            Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
            Assert.Equal(32, (await range.Content.ReadAsByteArrayAsync()).Length);

            var cache = Path.Combine(_factory.DataRoot, "playback-cache");
            var cached = Assert.Single(Directory.GetFiles(cache, "*.mp4"));
            var probe = new FfprobeClient(
                Microsoft.Extensions.Options.Options.Create(new ServerOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FfprobeClient>.Instance);
            var result = await probe.ProbeAsync(cached, CancellationToken.None);
            Assert.Equal("h264", result.VideoCodec);
            Assert.Equal("aac", result.AudioCodec);

            (await client.GetAsync($"/api/library/items/{mts.Id}/playback")).EnsureSuccessStatusCode();
            Assert.Single(Directory.GetFiles(cache, "*.mp4"));
            Assert.Equal(original, await File.ReadAllBytesAsync(source));
            Assert.Equal(original, await client.GetByteArrayAsync($"/api/library/items/{mts.Id}/stream"));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/library/items/missing/playback")).StatusCode);
        }
        finally
        {
            File.Delete(source);
            await client.PostAsync("/api/scan", null);
        }
    }

    [Fact]
    public async Task Scan_ProbesGeneratedClipAndListsItem()
    {
        var client = _factory.CreateClient();
        var scanResponse = await client.PostAsync("/api/scan", content: null);
        scanResponse.EnsureSuccessStatusCode();

        var items = await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items?libraryId=test");
        Assert.NotNull(items);
        var item = Assert.Single(items);
        Assert.Equal("sample.mp4", item.FileName);
        Assert.False(item.Missing);
        Assert.Null(item.ProbeError);
        Assert.Equal("h264", item.VideoCodec);
        Assert.Equal("aac", item.AudioCodec);
    }
}

public sealed class BenosAppFactory : WebApplicationFactory<Program>
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "benos-api-" + Guid.NewGuid().ToString("N"));

    public BenosAppFactory()
    {
        Directory.CreateDirectory(_root);
        var mediaRoot = Path.Combine(_root, "media");
        Directory.CreateDirectory(mediaRoot);
        CreateSampleClip(Path.Combine(mediaRoot, "sample.mp4"));
    }

    public string MediaRoot => Path.Combine(_root, "media");
    public string DataRoot => Path.Combine(_root, "data");

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        var mediaRoot = Path.Combine(_root, "media");
        var dataRoot = Path.Combine(_root, "data");
        builder.UseSetting("environment", "Testing");
        builder.UseSetting("Server:BindAddress", "127.0.0.1");
        builder.UseSetting("Server:Port", "0");
        builder.UseSetting("Server:DataDirectory", dataRoot);
        builder.UseSetting("Server:FfprobePath", ToolPath.ResolveFfprobe("ffprobe"));
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Server:DataDirectory"] = dataRoot,
                ["Server:FfprobePath"] = ToolPath.ResolveFfprobe("ffprobe"),
                ["Server:Libraries:0:Id"] = "test",
                ["Server:Libraries:0:Name"] = "Test",
                ["Server:Libraries:0:Kind"] = "movies",
                ["Server:Libraries:0:Path"] = mediaRoot
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (!Directory.Exists(_root))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void CreateSampleClip(string outputPath)
    {
        var ffmpeg = ToolPath.Resolve("ffmpeg", "ffmpeg.exe", "ffmpeg");
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("lavfi");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("testsrc=size=320x240:rate=25");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("lavfi");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("sine=frequency=1000:sample_rate=48000");
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-c:v");
        startInfo.ArgumentList.Add("libx264");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("yuv420p");
        startInfo.ArgumentList.Add("-c:a");
        startInfo.ArgumentList.Add("aac");
        startInfo.ArgumentList.Add(outputPath);

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start FFmpeg to create a test clip.");
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(outputPath))
        {
            throw new InvalidOperationException("FFmpeg failed to create the test clip: " + process.StandardError.ReadToEnd());
        }
    }
}
