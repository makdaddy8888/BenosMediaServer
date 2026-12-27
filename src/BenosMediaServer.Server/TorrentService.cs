using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class TorrentException(string message) : Exception(message);

public sealed class TorrentJob
{
    public string? LibraryId { get; set; }
    public bool Seed { get; set; }
    public string? ImportedLibraryId { get; set; }
    public int ImportedCount { get; set; }
    public string? ImportError { get; set; }
    public bool PendingRefresh { get; set; }
    public bool PendingCheck { get; set; }
    public bool PausedBeforeCheck { get; set; }
    public string? SecurityError { get; set; }
    public long SelectedBytes { get; set; }
}

public sealed class TorrentSettings
{
    public bool Enabled { get; set; }
    public long DownloadLimit { get; set; }
    public long UploadLimit { get; set; } = 1024 * 1024;
}

public sealed record TorrentInfo(
    string Hash, string Name, long Size, double Progress, string State,
    long DownloadSpeed, long UploadSpeed, long Eta, int Seeds, string SavePath,
    bool Completed, bool Seed, string? LibraryId, string? ImportedLibraryId,
    int ImportedCount, string? ImportError, bool PendingCheck = false, string? SecurityError = null);

public sealed class TorrentService : BackgroundService
{
    private readonly LibraryStore _store;
    private readonly ServerOptions _options;
    private readonly IConfiguration _config;
    private readonly LibraryRefreshService _refresh;
    private readonly ILogger<TorrentService> _logger;
    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _stateLock = new();
    private readonly string _root;
    private Process? _process;
    private IntPtr _jobHandle;
    private string _password = "";
    private TorrentSettings _settings;
    private volatile bool _ready;
    private volatile string? _startupError;

    public TorrentService(LibraryStore store, IOptions<ServerOptions> options, IConfiguration config,
        LibraryRefreshService refresh, ILogger<TorrentService> logger)
    {
        _store = store;
        _options = options.Value;
        _config = config;
        _refresh = refresh;
        _logger = logger;
        _root = Path.Combine(store.DataDirectory, "qbittorrent");
        DownloadDirectory = Path.GetFullPath(config["Torrents:DownloadDirectory"] is { Length: > 0 } directory
            ? directory : Path.Combine(store.DataDirectory, "downloads"));
        WebPort = config.GetValue("Torrents:WebPort", 8743);
        PeerPort = config.GetValue("Torrents:PeerPort", 8744);
        _http = new HttpClient(new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            UseProxy = false,
            AllowAutoRedirect = false
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{WebPort}/api/v2/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        _settings = ReadJson<TorrentSettings>(Path.Combine(_root, "settings.json")) ?? new TorrentSettings();
    }

    public string DownloadDirectory { get; }
    private int WebPort { get; }
    private int PeerPort { get; }
    public bool Running => _ready && _process is { HasExited: false };

    public string? FindExecutable()
    {
        var candidates = new List<string?>
        {
            _config["Torrents:ExecutablePath"],
            Path.Combine(_store.DataDirectory, "tools", "qbittorrent", "qbittorrent.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qBittorrent", "qbittorrent.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "qBittorrent", "qbittorrent.exe")
        };
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(Path.Combine(directory.Trim('"'), "qbittorrent.exe")); }
            catch (ArgumentException) { }
        }
        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    public object Status() => new
    {
        installed = FindExecutable() is not null,
        running = Running,
        startupError = Running ? null : _startupError,
        downloadDirectory = DownloadDirectory,
        downloadLimit = _settings.DownloadLimit,
        uploadLimit = _settings.UploadLimit,
        libraries = _options.Libraries.Select(l => new { l.Id, l.Name, l.Kind })
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (_settings.Enabled)
        {
            try { await StartClientAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not start qBittorrent");
            }
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (!Running) continue;
                try { await ProcessCompletedAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not process completed torrents"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await _lifecycle.WaitAsync(CancellationToken.None);
        try { await StopProcessAsync(); }
        finally { _lifecycle.Release(); }
    }

    public async Task StartClientAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (Running) return;
            _startupError = null;
            await StopProcessAsync();
            var executable = FindExecutable()
                ?? throw new TorrentException("qBittorrent 5.3 or later was not found. Install qBittorrent and try again.");

            foreach (var library in _options.Libraries)
            {
                if (string.IsNullOrWhiteSpace(library.Path)) continue;
                if (IsWithin(DownloadDirectory, library.Path) || IsWithin(library.Path, DownloadDirectory))
                    throw new TorrentException("The torrent download folder must be separate from the media library folders.");
            }

            EnsurePortAvailable(WebPort);
            EnsurePortAvailable(PeerPort);
            Directory.CreateDirectory(_root);
            LocalSecurity.SecureDirectory(DownloadDirectory);
            var profile = Path.Combine(_root, "profile");
            var configDirectory = Path.Combine(profile, "qBittorrent", "config");
            Directory.CreateDirectory(configDirectory);

            _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var salt = RandomNumberGenerator.GetBytes(16);
            var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(_password), salt, 100000, HashAlgorithmName.SHA512, 64);
            var passwordHash = $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
            var version = FileVersionInfo.GetVersionInfo(executable);
            var legacy = version.FileMajorPart > 0 &&
                         (version.FileMajorPart < 5 || (version.FileMajorPart == 5 && version.FileMinorPart < 3));
            if (version.FileMajorPart > 0 && version.FileMajorPart < 5)
                throw new TorrentException("This integration requires qBittorrent 5 or later.");

            var web = new Dictionary<string, string>
            {
                ["Enabled"] = "true",
                ["Address"] = "127.0.0.1",
                ["Port"] = WebPort.ToString(),
                ["Username"] = "benos",
                ["Password_PBKDF2"] = $"\"@ByteArray({passwordHash})\"",
                ["LocalHostAuth"] = "true",
                ["AuthSubnetWhitelistEnabled"] = "false",
                ["UseUPnP"] = "false"
            };
            var localOnly = _config.GetValue("Torrents:LocalOnly", false);
            var ini = new StringBuilder();
            ini.AppendLine("[Meta]");
            ini.AppendLine($"MigrationVersion={(legacy ? 8 : 12)}");
            ini.AppendLine("[LegalNotice]\nAccepted=true");
            ini.AppendLine("[GUI]\nStartUpWindowState=Hidden");
            ini.AppendLine("[Network]\nPortForwardingEnabled=false");
            ini.AppendLine("[Preferences]");
            ini.AppendLine("Advanced\\updateCheck=false");
            ini.AppendLine("General\\ExitConfirm=false");
            if (legacy)
            {
                foreach (var (key, value) in web)
                    ini.AppendLine($"WebUI\\{key}={value}");
            }
            else
            {
                ini.AppendLine("[WebUI]");
                foreach (var (key, value) in web)
                    ini.AppendLine($"{key}={value}");
            }
            ini.AppendLine("[BitTorrent]");
            ini.AppendLine($"Session\\DefaultSavePath={DownloadDirectory.Replace('\\', '/')}");
            ini.AppendLine($"Session\\Port={PeerPort}");
            ini.AppendLine("Session\\TempPathEnabled=false");
            ini.AppendLine("Session\\AddExtensionToIncompleteFiles=true");
            ini.AppendLine("Session\\ShareLimitAction=Stop");
            ini.AppendLine($"Session\\GlobalDLSpeedLimit={_settings.DownloadLimit}");
            ini.AppendLine($"Session\\GlobalUPSpeedLimit={_settings.UploadLimit}");
            if (localOnly)
            {
                ini.AppendLine("Session\\InterfaceAddress=127.0.0.1");
                ini.AppendLine("Session\\DHTEnabled=false");
                ini.AppendLine("Session\\LSDEnabled=false");
                ini.AppendLine("Session\\PeXEnabled=false");
            }
            await File.WriteAllTextAsync(Path.Combine(configDirectory, "qBittorrent.ini"), ini.ToString(), new UTF8Encoding(false), cancellationToken);

            var start = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.ArgumentList.Add($"--profile={profile}");
            start.ArgumentList.Add("--confirm-legal-notice");
            start.ArgumentList.Add("--no-splash");
            start.ArgumentList.Add($"--webui-port={WebPort}");
            start.ArgumentList.Add($"--torrenting-port={PeerPort}");
            try
            {
                _process = Process.Start(start) ?? throw new TorrentException("Could not start qBittorrent.");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                _logger.LogWarning(ex, "Windows could not start qBittorrent");
                throw new TorrentException(ex.NativeErrorCode switch
                {
                    4551 or 4556 or 4557 or 4558 or 4559 or 1260 =>
                        "Windows blocked qBittorrent from starting because of its application security policy, such as Smart App Control. qBittorrent is still installed, so you don't need to download it again.",
                    225 or 226 =>
                        "Windows antivirus blocked qBittorrent from starting. Check Windows Security for details.",
                    5 =>
                        "Windows denied permission to start qBittorrent. Check the permissions for the installed qBittorrent files.",
                    2 or 3 =>
                        "Windows could not find the qBittorrent executable or a file it needs to start.",
                    193 =>
                        "Windows could not start qBittorrent because the executable is invalid or incompatible with this computer.",
                    _ => $"Windows could not start qBittorrent (Windows error {ex.NativeErrorCode}): {new System.ComponentModel.Win32Exception(ex.NativeErrorCode).Message}"
                });
            }
            AttachToJob(_process);

            Exception? lastError = null;
            for (var attempt = 0; attempt < 40; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_process.HasExited)
                    throw new TorrentException("qBittorrent closed during startup.");
                try
                {
                    await LoginAsync(cancellationToken);
                    using var preferences = JsonDocument.Parse(await SendCoreAsync(HttpMethod.Get, "app/preferences", null, cancellationToken));
                    var prefs = preferences.RootElement;
                    if (prefs.GetProperty("web_ui_address").GetString() != "127.0.0.1" ||
                        prefs.GetProperty("upnp").GetBoolean())
                        throw new TorrentException("qBittorrent did not apply the required local network settings.");
                    _ready = true;
                    lock (_stateLock)
                    {
                        _settings.Enabled = true;
                        SaveSettings();
                    }
                    return;
                }
                catch (TorrentException) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    lastError = ex;
                    await Task.Delay(250, cancellationToken);
                }
            }
            throw new TorrentException($"qBittorrent did not respond during startup. {lastError?.Message}");
        }
        catch (Exception ex)
        {
            _startupError = ex switch
            {
                OperationCanceledException => null,
                TorrentException => ex.Message,
                UnauthorizedAccessException => $"qBittorrent could not start because access to a required file or folder was denied. {ex.Message}",
                IOException => $"qBittorrent could not start because a required file or folder could not be read or written. {ex.Message}",
                _ => $"qBittorrent could not start. {ex.Message}"
            };
            await StopProcessAsync();
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopClientAsync()
    {
        await _operations.WaitAsync();
        try
        {
            await _lifecycle.WaitAsync();
            try
            {
                await StopProcessAsync();
                _startupError = null;
                lock (_stateLock)
                {
                    _settings.Enabled = false;
                    SaveSettings();
                }
            }
            finally { _lifecycle.Release(); }
        }
        finally { _operations.Release(); }
    }

    private async Task StopProcessAsync()
    {
        var process = _process;
        var wasReady = _ready;
        _ready = false;
        _process = null;
        try
        {
            if (process is not null && !process.HasExited)
            {
                if (wasReady)
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await SendCoreAsync(HttpMethod.Post, "app/shutdown", new Dictionary<string, string>(), timeout.Token);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TorrentException) { }
                }
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await process.WaitForExitAsync(wait.Token); }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync();
                    }
                }
            }
        }
        finally
        {
            process?.Dispose();
            if (_jobHandle != IntPtr.Zero)
            {
                CloseHandle(_jobHandle);
                _jobHandle = IntPtr.Zero;
            }
        }
    }

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "benos",
            ["password"] = _password
        });
        using var response = await _http.PostAsync("auth/login", content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode || body.Trim().Equals("Fails.", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("Could not sign in to qBittorrent.");
    }

    private async Task<string> SendCoreAsync(HttpMethod method, string path,
        IDictionary<string, string>? form, CancellationToken cancellationToken, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Content = content ?? (form is null ? null : new FormUrlEncodedContent(form));
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("qBittorrent authentication expired.", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Conflict && path == "torrents/add")
                throw new TorrentException("This torrent is already in Downloads or could not be added.");
            if (response.StatusCode == HttpStatusCode.UnsupportedMediaType)
                throw new TorrentException("The torrent file is not valid.");
            throw new TorrentException($"qBittorrent returned an error ({(int)response.StatusCode}).");
        }
        return body;
    }

    private async Task<string> SendAsync(string path, IDictionary<string, string>? form = null,
        CancellationToken cancellationToken = default, Func<HttpContent>? contentFactory = null)
    {
        if (!Running)
            throw new TorrentException("Start the BitTorrent client first.");
        var method = form is null && contentFactory is null ? HttpMethod.Get : HttpMethod.Post;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await SendCoreAsync(method, path, form, cancellationToken, contentFactory?.Invoke());
            }
            catch (HttpRequestException ex) when (attempt == 0 &&
                ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                await LoginAsync(cancellationToken);
            }
        }
    }

    public async Task<List<TorrentInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!Running) return [];
        using var document = JsonDocument.Parse(await SendAsync("torrents/info?sort=added_on&reverse=true", cancellationToken: cancellationToken));
        var result = new List<TorrentInfo>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var state = Str(item, "state");
            var progress = Num(item, "progress");
            var savePath = Str(item, "save_path");
            var job = GetJob(savePath);
            var completed = job?.PendingCheck != true && progress >= 1 && state is "uploading" or "stalledUP" or "pausedUP" or "stoppedUP" or "queuedUP" or "forcedUP";
            result.Add(new TorrentInfo(
                Str(item, "hash"), Str(item, "name"),
                job is { SelectedBytes: > 0 } ? job.SelectedBytes : (long)Num(item, "size"), progress, state,
                (long)Num(item, "dlspeed"), (long)Num(item, "upspeed"), (long)Num(item, "eta"),
                (int)Num(item, "num_seeds"), savePath, completed, job?.Seed ?? false,
                job?.LibraryId, job?.ImportedLibraryId, job?.ImportedCount ?? 0, job?.ImportError,
                job?.PendingCheck ?? false, job?.SecurityError));
        }
        return result;
    }

    public async Task AddAsync(string? magnet, IFormFile? file, string? libraryId, bool seed, CancellationToken cancellationToken)
    {
        magnet = magnet?.Trim();
        var hasMagnet = !string.IsNullOrEmpty(magnet);
        if (hasMagnet == (file is not null))
            throw new TorrentException("Enter one magnet link or choose one .torrent file.");
        if (hasMagnet)
        {
            if (magnet!.Length > 16000 || magnet.Any(char.IsControl) ||
                !magnet.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(magnet, @"[?&]xt=urn:(btih|btmh):[^&]+", RegexOptions.IgnoreCase))
                throw new TorrentException("Enter a valid magnet link.");
        }
        if (!string.IsNullOrEmpty(libraryId) && !_options.Libraries.Any(l => l.Id == libraryId))
            throw new TorrentException("Choose an existing library.");

        byte[]? bytes = null;
        if (file is not null)
        {
            if (file.Length is <= 0 or > 5 * 1024 * 1024)
                throw new TorrentException("Choose a .torrent file smaller than 5 MB.");
            using var memory = new MemoryStream();
            await file.CopyToAsync(memory, cancellationToken);
            bytes = memory.ToArray();
            if (bytes[0] != (byte)'d' || bytes[^1] != (byte)'e')
                throw new TorrentException("The selected file is not a valid .torrent file.");
        }

        await _operations.WaitAsync(cancellationToken);
        try
        {
            if (!Running) throw new TorrentException("Start the BitTorrent client first.");
            var id = Guid.NewGuid().ToString("N");
            var directory = Path.Combine(DownloadDirectory, id);
            Directory.CreateDirectory(directory);
            var job = new TorrentJob { LibraryId = string.IsNullOrEmpty(libraryId) ? null : libraryId, Seed = seed, PendingCheck = true };
            SaveJob(id, job);
            try
            {
                var response = await SendAsync("torrents/add", cancellationToken: CancellationToken.None, contentFactory: () =>
                {
                    var content = new MultipartFormDataContent();
                    content.Add(new StringContent(directory.Replace('\\', '/')), "savepath");
                    content.Add(new StringContent("false"), "autoTMM");
                    content.Add(new StringContent("false"), "useDownloadPath");
                    content.Add(new StringContent("false"), "stopped");
                    content.Add(new StringContent("MetadataReceived"), "stopCondition");
                    content.Add(new StringContent("Original"), "contentLayout");
                    if (bytes is not null)
                    {
                        var upload = new ByteArrayContent(bytes);
                        upload.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");
                        content.Add(upload, "torrents", "download.torrent");
                    }
                    else
                    {
                        content.Add(new StringContent(magnet!), "urls");
                    }
                    return content;
                });
                if (response.Trim().Equals("Fails.", StringComparison.OrdinalIgnoreCase))
                    throw new TorrentException("qBittorrent could not add this torrent. It may already be in Downloads.");
            }
            catch (TorrentException)
            {
                // Keep the folder if qBittorrent nevertheless registered the torrent.
                var torrents = await ListAsync(CancellationToken.None);
                if (!torrents.Any(t => JobId(t.SavePath) == id))
                {
                    File.Delete(JobPath(id));
                    if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                throw;
            }
        }
        finally { _operations.Release(); }
    }

    public async Task ActionAsync(string hash, string action, bool deleteFiles, string? libraryId, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(hash, "^[a-fA-F0-9]{40}$|^[a-fA-F0-9]{64}$"))
            throw new TorrentException("Invalid torrent identifier.");

        await _operations.WaitAsync(cancellationToken);
        try
        {
            var torrent = (await ListAsync(cancellationToken)).FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                ?? throw new TorrentException("This torrent is no longer in Downloads.");
            var id = JobId(torrent.SavePath);
            var job = id is null ? null : ReadJson<TorrentJob>(JobPath(id));

            switch (action)
            {
                case "pause":
                    if (job is { PendingCheck: true })
                    {
                        job.PausedBeforeCheck = true;
                        SaveJob(id!, job);
                    }
                    if (job is not null && torrent.Completed)
                    {
                        job.Seed = false;
                        SaveJob(id!, job);
                    }
                    await SendAsync("torrents/stop", new Dictionary<string, string> { ["hashes"] = hash }, cancellationToken);
                    break;
                case "resume":
                    if (job is { PendingCheck: true })
                    {
                        job.PausedBeforeCheck = false;
                        job.SecurityError = null;
                        SaveJob(id!, job);
                        using (var files = JsonDocument.Parse(await SendAsync(
                            $"torrents/files?hash={Uri.EscapeDataString(hash)}", cancellationToken: cancellationToken)))
                        {
                            if (files.RootElement.ValueKind != JsonValueKind.Array || files.RootElement.GetArrayLength() == 0)
                            {
                                await SendAsync("torrents/start", new Dictionary<string, string> { ["hashes"] = hash }, cancellationToken);
                                break;
                            }
                        }
                        if (!await CheckTorrentAsync(torrent, id!, job, cancellationToken))
                            throw new TorrentException(job.SecurityError ?? "The torrent could not be checked.");
                        break;
                    }
                    if (job is not null && torrent.Completed)
                    {
                        job.Seed = true;
                        SaveJob(id!, job);
                    }
                    await SendAsync("torrents/start", new Dictionary<string, string> { ["hashes"] = hash }, cancellationToken);
                    break;
                case "remove":
                    if (deleteFiles && id is null)
                        throw new TorrentException("The downloaded files are outside the managed download folder.");
                    await SendAsync("torrents/delete", new Dictionary<string, string>
                    {
                        ["hashes"] = hash,
                        ["deleteFiles"] = deleteFiles ? "true" : "false"
                    }, cancellationToken);
                    if (id is not null)
                        File.Delete(JobPath(id));
                    break;
                case "import":
                    if (id is null || job is null)
                        throw new TorrentException("The downloaded files are outside the managed download folder.");
                    await ImportAsync(torrent, id, job, libraryId ?? "", CancellationToken.None);
                    FlushRefresh();
                    break;
                default:
                    throw new TorrentException("Unknown torrent action.");
            }
        }
        finally { _operations.Release(); }
    }

    public async Task SetLimitsAsync(long download, long upload, CancellationToken cancellationToken)
    {
        if (download < 0 || upload < 0 || download > 10_000_000_000L || upload > 10_000_000_000L)
            throw new TorrentException("Enter valid speed limits.");
        await SendAsync("transfer/setDownloadLimit", new Dictionary<string, string> { ["limit"] = download.ToString() }, cancellationToken);
        await SendAsync("transfer/setUploadLimit", new Dictionary<string, string> { ["limit"] = upload.ToString() }, cancellationToken);
        lock (_stateLock)
        {
            _settings.DownloadLimit = download;
            _settings.UploadLimit = upload;
            SaveSettings();
        }
    }

    private async Task ProcessCompletedAsync(CancellationToken cancellationToken)
    {
        if (!await _operations.WaitAsync(0, cancellationToken)) return;
        try
        {
            foreach (var torrent in await ListAsync(cancellationToken))
            {
                var id = JobId(torrent.SavePath);
                if (id is null) continue;
                var job = ReadJson<TorrentJob>(JobPath(id));
                if (job is null) continue;
                if (job.PendingCheck)
                {
                    if (torrent.State is "downloading" or "stalledDL" or "forcedDL" or "uploading" or "stalledUP" or "forcedUP" or "queuedDL")
                    {
                        // Stop any torrent that began transferring before its files were approved.
                        using var metadata = JsonDocument.Parse(await SendAsync(
                            $"torrents/files?hash={Uri.EscapeDataString(torrent.Hash)}", cancellationToken: cancellationToken));
                        if (metadata.RootElement.ValueKind == JsonValueKind.Array && metadata.RootElement.GetArrayLength() > 0)
                            await SendAsync("torrents/stop", new Dictionary<string, string> { ["hashes"] = torrent.Hash }, cancellationToken);
                        continue;
                    }
                    if (!job.PausedBeforeCheck && job.SecurityError is null &&
                        torrent.State is "stoppedDL" or "pausedDL" or "stoppedUP" or "pausedUP")
                    {
                        try { await CheckTorrentAsync(torrent, id, job, cancellationToken); }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Could not check torrent before downloading");
                            job.SecurityError = $"The download was stopped because its files could not be checked. {ex.Message}";
                            SaveJob(id, job);
                        }
                    }
                    continue;
                }
                if (!torrent.Completed) continue;

                if (!job.Seed && torrent.State is not ("stoppedUP" or "pausedUP"))
                    await SendAsync("torrents/stop", new Dictionary<string, string> { ["hashes"] = torrent.Hash }, cancellationToken);

                if (job.LibraryId is not null && job.ImportedLibraryId is null && job.ImportError is null)
                {
                    try
                    {
                        await ImportAsync(torrent, id, job, job.LibraryId, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not import torrent into library");
                        job.ImportError = ex.Message;
                        SaveJob(id, job);
                    }
                }
            }
            FlushRefresh();
        }
        finally { _operations.Release(); }
    }

    private long MaxDownloadBytes =>
        Math.Max(1, _config.GetValue("Torrents:MaxDownloadSizeGB", 100L)) * 1024 * 1024 * 1024;

    private async Task<bool> CheckTorrentAsync(TorrentInfo torrent, string id, TorrentJob job, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await SendAsync(
            $"torrents/files?hash={Uri.EscapeDataString(torrent.Hash)}", cancellationToken: cancellationToken));
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
        {
            job.SecurityError = "The torrent file list is not available yet. Resume to try again.";
            SaveJob(id, job);
            return false;
        }

        try
        {
            var subtitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt", ".sub" };
            var skipped = new List<int>();
            long selected = 0;
            var videos = 0;
            var position = 0;
            var root = Path.Combine(DownloadDirectory, id);
            if (document.RootElement.GetArrayLength() > 10000)
                throw new TorrentException("This torrent contains too many files.");

            foreach (var file in document.RootElement.EnumerateArray())
            {
                var index = file.TryGetProperty("index", out var indexValue) && indexValue.ValueKind == JsonValueKind.Number
                    ? indexValue.GetInt32() : position;
                position++;
                var name = Str(file, "name").Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                var parts = name.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
                if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name) || name.Contains(':') ||
                    parts.Any(p => p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
                                   p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                    throw new TorrentException("The torrent contains an invalid file path.");
                var full = Path.GetFullPath(Path.Combine(root, name));
                if (!IsWithin(full, root) || full.Equals(root, StringComparison.OrdinalIgnoreCase))
                    throw new TorrentException("The torrent contains an invalid file path.");

                var extension = Path.GetExtension(name);
                var video = MediaFileScanner.Extensions.Contains(extension);
                var size = (long)Num(file, "size");
                if (size < 0) throw new TorrentException("The torrent contains an invalid file size.");
                if (video || subtitles.Contains(extension))
                {
                    if (video) videos++;
                    if (size > MaxDownloadBytes - selected)
                        throw new TorrentException($"This download exceeds the limit of {MaxDownloadBytes / (1024 * 1024 * 1024)} GB.");
                    selected += size;
                }
                else if (Num(file, "priority") != 0)
                {
                    skipped.Add(index);
                }
            }

            if (videos == 0)
                throw new TorrentException("This torrent does not contain any supported video files.");

            const long reserve = 2L * 1024 * 1024 * 1024;
            var downloadDrive = new DriveInfo(Path.GetPathRoot(DownloadDirectory)!);
            var required = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            void Require(string path, long amount)
            {
                var drive = Path.GetPathRoot(Path.GetFullPath(path))!;
                required[drive] = required.GetValueOrDefault(drive) + amount;
            }

            Require(DownloadDirectory, selected);
            var library = _options.Libraries.FirstOrDefault(l => l.Id == job.LibraryId);
            if (library is not null)
            {
                if (!Directory.Exists(library.Path))
                    throw new TorrentException("The selected library drive is unavailable.");
                Require(library.Path, selected);
            }

            // Include space needed by other downloads that have not finished importing.
            foreach (var other in await ListAsync(cancellationToken))
            {
                var otherId = JobId(other.SavePath);
                if (otherId is null || otherId == id) continue;
                var otherJob = ReadJson<TorrentJob>(JobPath(otherId));
                if (otherJob is null || otherJob.PendingCheck || otherJob.SelectedBytes <= 0) continue;
                var remaining = (long)(otherJob.SelectedBytes * Math.Clamp(1 - other.Progress, 0, 1));
                Require(DownloadDirectory, remaining);
                if (otherJob.ImportedLibraryId is null && otherJob.LibraryId is not null)
                {
                    var otherLibrary = _options.Libraries.FirstOrDefault(l => l.Id == otherJob.LibraryId);
                    if (otherLibrary is not null) Require(otherLibrary.Path, otherJob.SelectedBytes);
                }
            }

            foreach (var (drive, amount) in required)
            {
                var info = drive.Equals(downloadDrive.Name, StringComparison.OrdinalIgnoreCase) ? downloadDrive : new DriveInfo(drive);
                if (info.AvailableFreeSpace < amount + reserve)
                    throw new TorrentException($"There is not enough free space on {drive} for this download.");
            }

            await SendAsync("torrents/stop", new Dictionary<string, string> { ["hashes"] = torrent.Hash }, cancellationToken);
            foreach (var batch in skipped.Chunk(200))
            {
                await SendAsync("torrents/filePrio", new Dictionary<string, string>
                {
                    ["hash"] = torrent.Hash,
                    ["id"] = string.Join('|', batch),
                    ["priority"] = "0"
                }, cancellationToken);
            }

            job.SelectedBytes = selected;
            job.SecurityError = null;
            SaveJob(id, job);
            await SendAsync("torrents/start", new Dictionary<string, string> { ["hashes"] = torrent.Hash }, cancellationToken);
            job.PendingCheck = false;
            job.PausedBeforeCheck = false;
            SaveJob(id, job);
            return true;
        }
        catch (TorrentException ex)
        {
            await SendAsync("torrents/stop", new Dictionary<string, string> { ["hashes"] = torrent.Hash }, CancellationToken.None);
            job.SecurityError = ex.Message;
            SaveJob(id, job);
            return false;
        }
    }

    private async Task ImportAsync(TorrentInfo torrent, string id, TorrentJob job, string libraryId, CancellationToken cancellationToken)
    {
        if (!torrent.Completed)
            throw new TorrentException("Wait until the download is complete before adding it to the library.");
        var library = _options.Libraries.FirstOrDefault(l => l.Id == libraryId)
            ?? throw new TorrentException("Choose a library.");
        if (!Directory.Exists(library.Path))
            throw new TorrentException("The selected library drive is unavailable.");

        var sourceRoot = Path.Combine(DownloadDirectory, id);
        using var document = JsonDocument.Parse(await SendAsync($"torrents/files?hash={Uri.EscapeDataString(torrent.Hash)}", cancellationToken: cancellationToken));
        var files = new List<(string Source, string Relative, bool Video)>();
        var subtitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt", ".sub" };
        foreach (var file in document.RootElement.EnumerateArray())
        {
            var name = Str(file, "name").Replace('/', Path.DirectorySeparatorChar);
            var extension = Path.GetExtension(name);
            var video = MediaFileScanner.Extensions.Contains(extension);
            if (!video && !subtitles.Contains(extension)) continue;
            if (Num(file, "priority") == 0 || Num(file, "progress") < 1) continue;
            if (Path.IsPathRooted(name) || name.Contains(':'))
                throw new TorrentException("The torrent contains an invalid file path.");
            var source = Path.GetFullPath(Path.Combine(sourceRoot, name));
            if (!IsWithin(source, sourceRoot) || !File.Exists(source))
                throw new TorrentException("A downloaded file could not be found.");
            CheckLinks(sourceRoot, source);
            files.Add((source, name, video));
        }
        if (!files.Any(f => f.Video))
            throw new TorrentException("This download does not contain any supported video files.");

        var copied = 0;
        var videoNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.OrderByDescending(f => f.Video))
        {
            var destination = Path.GetFullPath(Path.Combine(library.Path, file.Relative));
            if (!IsWithin(destination, library.Path))
                throw new TorrentException("The destination file is outside the selected library.");

            if (!file.Video)
            {
                // Copy subtitles only when they belong to an imported video.
                var subtitleDirectory = Path.GetDirectoryName(file.Relative) ?? "";
                var subtitleName = Path.GetFileNameWithoutExtension(file.Relative);
                var match = files.FirstOrDefault(v => v.Video &&
                    string.Equals(Path.GetDirectoryName(v.Relative) ?? "", subtitleDirectory, StringComparison.OrdinalIgnoreCase) &&
                    (subtitleName.Equals(Path.GetFileNameWithoutExtension(v.Relative), StringComparison.OrdinalIgnoreCase) ||
                     subtitleName.StartsWith(Path.GetFileNameWithoutExtension(v.Relative) + ".", StringComparison.OrdinalIgnoreCase)));
                if (match.Source is null || !videoNames.TryGetValue(match.Relative, out var mappedVideo)) continue;
                var suffix = Path.GetFileName(file.Relative)[Path.GetFileNameWithoutExtension(match.Relative).Length..];
                destination = Path.Combine(Path.GetDirectoryName(mappedVideo)!, Path.GetFileNameWithoutExtension(mappedVideo) + suffix);
            }

            var parent = Path.GetDirectoryName(destination)!;
            CheckLinks(library.Path, destination);
            Directory.CreateDirectory(parent);
            CheckLinks(library.Path, destination);

            var originalDestination = destination;
            var index = 2;
            var identical = false;
            while (File.Exists(destination) || Directory.Exists(destination))
            {
                if (File.Exists(destination) && await SameContentAsync(file.Source, destination, cancellationToken))
                {
                    identical = true;
                    break;
                }
                destination = Path.Combine(parent,
                    $"{Path.GetFileNameWithoutExtension(originalDestination)} ({index++}){Path.GetExtension(originalDestination)}");
            }

            if (!identical)
            {
                var temporary = Path.Combine(parent, $".{Guid.NewGuid():N}.partial");
                try
                {
                    await using (var input = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                        await input.CopyToAsync(output, cancellationToken);
                    File.Move(temporary, destination, overwrite: false);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            if (file.Video)
            {
                copied++;
                videoNames[file.Relative] = destination;
            }
        }

        job.ImportedLibraryId = libraryId;
        job.ImportedCount = copied;
        job.ImportError = null;
        job.PendingRefresh = true;
        SaveJob(id, job);
    }

    private void FlushRefresh()
    {
        var directory = Path.Combine(_root, "jobs");
        if (!Directory.Exists(directory)) return;
        var pending = new List<(string Id, TorrentJob Job)>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var job = ReadJson<TorrentJob>(path);
            if (job?.PendingRefresh == true)
                pending.Add((Path.GetFileNameWithoutExtension(path), job));
        }
        if (pending.Count == 0) return;
        if (_refresh.TryStart(scanFiles: true, refreshMetadata: true))
        {
            foreach (var (id, job) in pending)
            {
                job.PendingRefresh = false;
                SaveJob(id, job);
            }
        }
    }

    private string? JobId(string savePath)
    {
        if (string.IsNullOrWhiteSpace(savePath)) return null;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(savePath));
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !string.Equals(Path.TrimEndingDirectorySeparator(parent),
                Path.TrimEndingDirectorySeparator(DownloadDirectory), StringComparison.OrdinalIgnoreCase))
            return null;
        var name = Path.GetFileName(full);
        return Regex.IsMatch(name, "^[a-f0-9]{32}$") ? name : null;
    }

    private TorrentJob? GetJob(string savePath)
    {
        var id = JobId(savePath);
        return id is null ? null : ReadJson<TorrentJob>(JobPath(id));
    }

    private string JobPath(string id) => Path.Combine(_root, "jobs", id + ".json");
    private void SaveJob(string id, TorrentJob job) => WriteJson(JobPath(id), job);
    private void SaveSettings() => WriteJson(Path.Combine(_root, "settings.json"), _settings);

    private T? ReadJson<T>(string path)
    {
        lock (_stateLock)
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default;
    }

    private void WriteJson<T>(string path, T value)
    {
        lock (_stateLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
        }
    }

    private static bool IsWithin(string path, string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void CheckLinks(string root, string path)
    {
        var current = Path.GetFullPath(root);
        var parts = Path.GetRelativePath(current, path).Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in new[] { "" }.Concat(parts))
        {
            if (part is not ("" or "."))
                current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
                throw new TorrentException("The download or destination contains a linked file or folder.");
        }
    }

    private static async Task<bool> SameContentAsync(string first, string second, CancellationToken cancellationToken)
    {
        if (new FileInfo(first).Length != new FileInfo(second).Length) return false;
        await using var a = File.OpenRead(first);
        await using var b = File.OpenRead(second);
        var ah = await SHA256.HashDataAsync(a, cancellationToken);
        var bh = await SHA256.HashDataAsync(b, cancellationToken);
        return ah.SequenceEqual(bh);
    }

    private static void EnsurePortAvailable(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException) { throw new TorrentException($"Port {port}, used by the BitTorrent client, is already in use."); }
        finally { listener.Stop(); }
    }

    private static string Str(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static double Num(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;

    private void AttachToJob(Process process)
    {
        if (!OperatingSystem.IsWindows()) return;
        _jobHandle = CreateJobObject(IntPtr.Zero, null);
        if (_jobHandle == IntPtr.Zero) return;
        var info = new JobExtendedLimits();
        info.Basic.LimitFlags = 0x2000;
        if (!SetInformationJobObject(_jobHandle, 9, ref info, (uint)Marshal.SizeOf<JobExtendedLimits>()) ||
            !AssignProcessToJobObject(_jobHandle, process.Handle))
        {
            _logger.LogWarning("Could not attach qBittorrent to the server process lifetime.");
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobIoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimits
    {
        public JobBasicLimits Basic;
        public JobIoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobExtendedLimits info, uint length);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
