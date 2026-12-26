using System.Diagnostics;
using Microsoft.Win32;

namespace BenosMediaServer.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string DashboardUrl = "http://127.0.0.1:8741/";
    private const string HealthUrl = "http://127.0.0.1:8741/health";
    private const string RefreshUrl = "http://127.0.0.1:8741/api/refresh";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "BenosMediaServer";

    private readonly NotifyIcon _tray;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private Process? _server;

    private readonly bool _background;

    public TrayApplicationContext(bool background = false)
    {
        _background = background;
        _tray = new NotifyIcon
        {
            Text = "Benos Media Server",
            Icon = SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = BuildMenu()
        };
        _tray.DoubleClick += (_, _) => OpenDashboard();
        _ = StartAsync();
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Benos Media", null, (_, _) => OpenDashboard());
        menu.Items.Add("Update libraries", null, async (_, _) => await UpdateLibrariesAsync());
        menu.Items.Add("Start with Windows", null, (_, _) => ToggleStartup());
        menu.Items.Add("Exit", null, (_, _) => Exit());
        menu.Opening += (_, _) =>
        {
            if (menu.Items[2] is ToolStripMenuItem startup)
            {
                startup.Checked = IsStartupEnabled();
            }
        };
        return menu;
    }

    private async Task StartAsync()
    {
        try
        {
            if (!await IsHealthyAsync())
            {
                StartServer();
                for (var attempt = 0; attempt < 30 && !await IsHealthyAsync(); attempt++)
                {
                    await Task.Delay(500);
                }
            }

            if (!_background) OpenDashboard();
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(4000, "Benos Media Server", ex.Message, ToolTipIcon.Error);
        }
    }

    private void StartServer()
    {
        var serverExe = FindServerExecutable();
        var startInfo = new ProcessStartInfo
        {
            FileName = serverExe.FileName,
            Arguments = serverExe.Arguments,
            WorkingDirectory = serverExe.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        var runtime = RuntimeSelection.FindPrivateRuntime();
        RuntimeSelection.Apply(startInfo, runtime);
        if (runtime is not null && startInfo.FileName == "dotnet")
            startInfo.FileName = Path.Combine(runtime, "dotnet.exe");
        _server = Process.Start(startInfo);
    }

    private static (string FileName, string Arguments, string WorkingDirectory) FindServerExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var localExe = Path.Combine(baseDir, "BenosMediaServer.Server.exe");
        if (File.Exists(localExe))
        {
            return (localExe, "", baseDir);
        }

        var repoRoot = FindRepoRoot(baseDir);
        if (repoRoot is not null)
        {
            var project = Path.Combine(repoRoot, "src", "BenosMediaServer.Server", "BenosMediaServer.Server.csproj");
            return ("dotnet", $"run --project \"{project}\" --no-launch-profile", repoRoot);
        }

        throw new InvalidOperationException("Could not find the Benos Media Server executable.");
    }

    private static string? FindRepoRoot(string start)
    {
        var current = new DirectoryInfo(start);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "BenosMediaServer.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    private async Task<bool> IsHealthyAsync()
    {
        try
        {
            using var response = await _http.GetAsync(HealthUrl);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void OpenDashboard()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = DashboardUrl,
            UseShellExecute = true
        });
    }

    private async Task UpdateLibrariesAsync()
    {
        try
        {
            if (!await IsHealthyAsync())
            {
                StartServer();
            }

            using var response = await _http.PostAsync(RefreshUrl, content: null);
            _tray.ShowBalloonTip(3000, "Benos Media Server", response.IsSuccessStatusCode || (int)response.StatusCode == 409
                ? "Library update started."
                : "Library update could not start.", ToolTipIcon.Info);
            OpenDashboard();
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(4000, "Benos Media Server", ex.Message, ToolTipIcon.Error);
        }
    }

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(RunValueName) is string;
    }

    private static void ToggleStartup()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (IsStartupEnabled())
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(RunValueName, $"\"{Application.ExecutablePath}\"");
        }
    }

    private void Exit()
    {
        _tray.Visible = false;
        if (_server is { HasExited: false })
        {
            _server.Kill(entireProcessTree: true);
        }

        ExitThread();
    }
}
