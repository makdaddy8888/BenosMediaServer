using BenosMediaServer.Server;

namespace BenosMediaServer.Server.Tests;

public class MediaFileScannerTests
{
    [Fact]
    public void FindMediaFiles_ReturnsMediaAndIgnoresOtherFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "benos-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "movie.mkv"), "x");
            File.WriteAllText(Path.Combine(root, "clip.MTS"), "x");
            File.WriteAllText(Path.Combine(root, "notes.txt"), "x");
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            File.WriteAllText(Path.Combine(root, "nested", "episode.mp4"), "x");

            var files = MediaFileScanner.FindMediaFiles(root);

            Assert.Equal(3, files.Count);
            Assert.Contains(files, path => path.EndsWith("movie.mkv", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(files, path => path.EndsWith("clip.MTS", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(files, path => path.EndsWith("episode.mp4", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
