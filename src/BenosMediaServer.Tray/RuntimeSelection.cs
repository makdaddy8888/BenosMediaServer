using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BenosMediaServer.Tray;

internal static class RuntimeSelection
{
    public static string? FindRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "BenosMediaServer.slnx")))
                return current.FullName;
            current = current.Parent;
        }
        return null;
    }

    public static string? FindPrivateRuntime()
    {
        try
        {
            var root = FindRoot();
            if (root is null) return null;
            var server = Path.Combine(root, "src", "BenosMediaServer.Server");
            var data = "data";
            foreach (var name in new[] { "appsettings.json", "appsettings.Development.json", "appsettings.Local.json", "appsettings.Development.local.json" })
            {
                var path = Path.Combine(server, name);
                if (!File.Exists(path)) continue;
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.TryGetProperty("Server", out var section) &&
                    section.TryGetProperty("DataDirectory", out var value) &&
                    value.ValueKind == JsonValueKind.String)
                    data = value.GetString() ?? "data";
            }
            var managed = Path.Combine(Path.GetFullPath(Path.Combine(server, data)), "tools", "dotnet");
            var pointer = Path.Combine(managed, "current.txt");
            if (!File.Exists(pointer)) return null;
            var text = File.ReadAllText(pointer).Trim();
            if (!Version.TryParse(text, out var version)) return null;
            var directory = Path.Combine(managed, text);
            if (!File.Exists(Path.Combine(directory, "dotnet.exe"))) return null;

            var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "sdk");
            if (Directory.Exists(system))
            {
                foreach (var sdk in Directory.EnumerateDirectories(system))
                {
                    if (Version.TryParse(Path.GetFileName(sdk), out var installed) &&
                        installed.Major == version.Major && installed >= version)
                        return null;
                }
            }
            return directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    public static void Apply(ProcessStartInfo info, string? runtime)
    {
        if (runtime is null) return;
        info.Environment["DOTNET_ROOT"] = runtime;
        info.Environment["PATH"] = runtime + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
    }

    public static bool TryRelaunch(string[] args)
    {
        var runtime = FindPrivateRuntime();
        if (runtime is null) return false;
        var current = RuntimeEnvironment.GetRuntimeDirectory();
        if (current.StartsWith(runtime + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return false;
        var dll = Path.Combine(AppContext.BaseDirectory, "BenosMediaServer.Tray.dll");
        if (!File.Exists(dll)) return false;
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(runtime, "dotnet.exe"),
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add(dll);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        Apply(info, runtime);
        try
        {
            using var process = Process.Start(info);
            return process is not null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
