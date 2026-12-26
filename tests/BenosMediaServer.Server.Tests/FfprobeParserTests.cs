using BenosMediaServer.Server;

namespace BenosMediaServer.Server.Tests;

public class FfprobeParserTests
{
    [Fact]
    public void Parse_ReadsVideoAndAudioStreams()
    {
        const string json =
            """
            {
              "streams": [
                {
                  "codec_type": "video",
                  "codec_name": "hevc",
                  "width": 1920,
                  "height": 1080,
                  "pix_fmt": "yuv420p10le",
                  "field_order": "progressive"
                },
                {
                  "codec_type": "audio",
                  "codec_name": "ac3",
                  "channels": 6
                }
              ],
              "format": {
                "format_name": "matroska,webm",
                "duration": "12.500000",
                "size": "123456"
              }
            }
            """;

        var result = FfprobeParser.Parse(json);

        Assert.Equal("matroska,webm", result.Container);
        Assert.Equal(12.5, result.DurationSeconds);
        Assert.Equal(123456, result.SizeBytes);
        Assert.Equal("hevc", result.VideoCodec);
        Assert.Equal(1920, result.Width);
        Assert.Equal(1080, result.Height);
        Assert.Equal("ac3", result.AudioCodec);
        Assert.Equal(6, result.AudioChannels);
        Assert.False(result.Interlaced);
    }

    [Fact]
    public void Parse_DetectsInterlacedFieldOrder()
    {
        const string json =
            """
            {
              "streams": [
                {
                  "codec_type": "video",
                  "codec_name": "h264",
                  "field_order": "tt"
                }
              ],
              "format": { "format_name": "mpegts" }
            }
            """;

        var result = FfprobeParser.Parse(json);
        Assert.True(result.Interlaced);
    }
}
