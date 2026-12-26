using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace BenosMediaServer.Server;

public sealed class FfprobeClient
{
    private readonly ServerOptions _options;
    private readonly ILogger<FfprobeClient> _logger;

    public FfprobeClient(IOptions<ServerOptions> options, ILogger<FfprobeClient> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task<ProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ToolPath.ResolveFfprobe(_options.FfprobePath),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("quiet");
        startInfo.ArgumentList.Add("-print_format");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("-show_format");
        startInfo.ArgumentList.Add("-show_streams");
        startInfo.ArgumentList.Add("-protocol_whitelist");
        startInfo.ArgumentList.Add("file");
        startInfo.ArgumentList.Add("-format_whitelist");
        startInfo.ArgumentList.Add(LocalSecurity.MediaFormats);
        startInfo.ArgumentList.Add(filePath);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("FFprobe failed to start.");
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Unable to start FFprobe at '{_options.FfprobePath}'. Install FFmpeg and set Server:FfprobePath if it is not on PATH.",
                ex);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            _logger.LogWarning("FFprobe failed for {File} with exit code {ExitCode}: {Error}", filePath, process.ExitCode, stderr);
            throw new InvalidOperationException($"FFprobe failed for '{filePath}'.");
        }

        return FfprobeParser.Parse(stdout);
    }
}
