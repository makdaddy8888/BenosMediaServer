namespace BenosMediaServer.Server;

public static class ToolPath
{
    private static string? _managedDirectory;

    public static void SetManagedDirectory(string directory) => Volatile.Write(ref _managedDirectory, directory);

    public static string ResolveFfprobe(string configuredPath) =>
        Resolve(configuredPath, "ffprobe.exe", "ffprobe");

    public static string Resolve(string configuredPath, string windowsName, string unixName)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        var managed = Volatile.Read(ref _managedDirectory);
        if (OperatingSystem.IsWindows() && managed is not null &&
            windowsName is "ffmpeg.exe" or "ffprobe.exe")
        {
            try
            {
                var pointer = Path.Combine(managed, "current.txt");
                if (File.Exists(pointer))
                {
                    var version = File.ReadAllText(pointer).Trim();
                    if (version.Length > 0 && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                    {
                        var candidate = Path.Combine(managed, version, "bin", windowsName);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var fromPath = FindOnPath(windowsName) ?? FindOnPath(unixName);
        if (fromPath is not null)
        {
            return fromPath;
        }

        var wingetRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Packages",
            "Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe");
        if (Directory.Exists(wingetRoot))
        {
            var winget = Directory.EnumerateDirectories(wingetRoot, "ffmpeg-*")
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .Select(directory => Path.Combine(directory, "bin", windowsName))
                .FirstOrDefault(File.Exists);
            if (winget is not null) return winget;
        }

        return string.IsNullOrWhiteSpace(configuredPath) ? windowsName : configuredPath;
    }

    private static string? FindOnPath(string fileName)
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var candidate = Path.Combine(path.Trim(), fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
