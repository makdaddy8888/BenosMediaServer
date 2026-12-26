using System.Net;
using BenosMediaServer.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server.Tests;

public class SecurityApiTests : IClassFixture<BenosAppFactory>
{
    private readonly BenosAppFactory _factory;

    public SecurityApiTests(BenosAppFactory factory) => _factory = factory;

    [Theory]
    [InlineData("Host", "attacker.example")]
    [InlineData("Origin", "https://attacker.example")]
    [InlineData("Origin", "http://localhost:9999")]
    [InlineData("Origin", "null")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    public async Task RejectsRequestsFromOtherHostsOrWebsites(string header, string value)
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/scan");
        request.Headers.TryAddWithoutValidation(header, value);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AllowsLocalDashboardAndAddsSecurityHeaders()
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/updates");
        request.Headers.Add("Origin", "http://localhost");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public async Task ShutdownRequiresPrivateToken()
    {
        var client = _factory.CreateClient();
        using var response = await client.PostAsync("/api/updates/shutdown", null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        (await client.GetAsync("/health")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task ProbeRejectsPlaylistDisguisedAsVideo()
    {
        var path = Path.Combine(_factory.DataRoot, "disguised.mp4");
        await File.WriteAllTextAsync(path,
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\n" +
            Path.Combine(_factory.MediaRoot, "sample.mp4").Replace('\\', '/') + "\n#EXT-X-ENDLIST\n");
        try
        {
            var probe = new FfprobeClient(Options.Create(new ServerOptions()), NullLogger<FfprobeClient>.Instance);
            await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ProbeAsync(path, CancellationToken.None));
            var valid = await probe.ProbeAsync(Path.Combine(_factory.MediaRoot, "sample.mp4"), CancellationToken.None);
            Assert.Equal("h264", valid.VideoCodec);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
