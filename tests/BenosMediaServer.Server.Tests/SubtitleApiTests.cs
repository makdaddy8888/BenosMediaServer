using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using BenosMediaServer.Server;

namespace BenosMediaServer.Server.Tests;

public class SubtitleApiTests
{
    private const string Srt = "1\n00:00:00,100 --> 00:00:00,900\n<i>Hello</i> & welcome\n";

    [Fact]
    public void ConvertsSubtitlesAndEscapesMarkup()
    {
        var result = SubtitleConverter.ToWebVtt(Srt + "\n2\n00:00:01,000 --> 00:00:02,000\n<script>alert(1)</script>\n");
        Assert.StartsWith("WEBVTT", result);
        Assert.Contains("00:00:00.100 --> 00:00:00.900", result);
        Assert.Contains("<i>Hello</i> &amp; welcome", result);
        Assert.DoesNotContain("<script>", result);
        Assert.Throws<InvalidDataException>(() => SubtitleConverter.ToWebVtt("not a subtitle"));
    }

    [Fact]
    public async Task ReadsEmbeddedAndExternalEnglishSubtitlesAndSavesUploads()
    {
        using var factory = new BenosAppFactory();
        using var client = factory.CreateClient();
        var root = factory.MediaRoot;
        var english = Path.Combine(root, "input-en.srt");
        var french = Path.Combine(root, "input-fr.srt");
        await File.WriteAllTextAsync(english, Srt);
        await File.WriteAllTextAsync(french, Srt.Replace("Hello", "Bonjour"));

        var start = new ProcessStartInfo(ToolPath.Resolve("ffmpeg", "ffmpeg.exe", "ffmpeg"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        foreach (var arg in new[]
        {
            "-y", "-v", "error", "-i", Path.Combine(root, "sample.mp4"), "-i", english, "-i", french,
            "-map", "0", "-map", "1", "-map", "2", "-c", "copy", "-c:s", "srt",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=fre",
            Path.Combine(root, "embedded.mkv")
        }) start.ArgumentList.Add(arg);
        using (var process = Process.Start(start)!)
        {
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, error);
        }

        await File.WriteAllTextAsync(Path.Combine(root, "sample_eng.srt"), Srt);
        await File.WriteAllTextAsync(Path.Combine(root, "sample.fr.srt"), Srt);
        await File.WriteAllTextAsync(Path.Combine(root, "sample.en.ass"),
            "[Script Info]\nScriptType: v4.00+\n\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\nStyle: Default,Arial,20,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.10,0:00:00.90,Default,,0,0,0,,ASS subtitle\n");

        (await client.PostAsync("/api/scan", null)).EnsureSuccessStatusCode();
        var items = (await client.GetFromJsonAsync<List<MediaItemRecord>>("/api/items"))!;
        var embedded = items.Single(i => i.FileName == "embedded.mkv");
        var sample = items.Single(i => i.FileName == "sample.mp4");

        var embeddedUrl = $"/api/library/items/{embedded.Id}/subtitles";
        var embeddedList = (await client.GetFromJsonAsync<SubtitleList>(embeddedUrl))!;
        var track = Assert.Single(embeddedList.Tracks);
        Assert.Equal("embedded", track.Source);
        Assert.Contains("Hello", await client.GetStringAsync($"{embeddedUrl}/{track.Id}"));

        var url = $"/api/library/items/{sample.Id}/subtitles";
        var list = (await client.GetFromJsonAsync<SubtitleList>(url))!;
        Assert.Equal(2, list.Tracks.Count);
        var contents = new List<string>();
        foreach (var t in list.Tracks)
            contents.Add(await client.GetStringAsync($"{url}/{t.Id}"));
        Assert.Contains(contents, c => c.Contains("Hello"));
        Assert.Contains(contents, c => c.Contains("ASS subtitle"));

        var upload = Srt.Replace("Hello", "Uploaded");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsync(url + "/upload?fileName=test.srt", new StringContent(upload))).StatusCode);
        client.DefaultRequestHeaders.Add("X-Benos-Request", "1");
        var response = await client.PostAsync(url + "/upload?fileName=test.srt",
            new StringContent(upload, Encoding.UTF8, "text/plain"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = (await response.Content.ReadFromJsonAsync<SubtitleTrack>())!;
        Assert.Contains("Uploaded", await client.GetStringAsync($"{url}/{saved.Id}"));
        Assert.Equal(3, (await client.GetFromJsonAsync<SubtitleList>(url))!.Tracks.Count);
        Assert.False(File.Exists(Path.Combine(root, "test.srt")));

        var invalid = await client.PostAsync(url + "/upload?fileName=bad.srt", new StringContent("invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url + "/unknown")).StatusCode);
    }
}
