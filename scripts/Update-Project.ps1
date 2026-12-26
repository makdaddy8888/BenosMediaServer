#Requires -Version 7.0
[CmdletBinding()]
param(
    [switch]$IfDue,
    [switch]$CheckOnly,
    [switch]$ForceDeploy
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
. (Join-Path $PSScriptRoot 'Security.ps1')
$config = Get-BenosLocalConfig -Root $root
$data = $config.DataDirectory
Set-BenosPrivateDirectory -Path $data
$updates = Join-Path $data 'updates'
New-Item -ItemType Directory -Force -Path $updates | Out-Null
$statusPath = Join-Path $updates 'status.json'
$statePath = Join-Path $updates 'schedule.json'
$serverDir = Join-Path $root 'src\BenosMediaServer.Server'
$serverOut = Join-Path $serverDir 'bin\Debug\net11.0'
$trayOut = Join-Path $root 'src\BenosMediaServer.Tray\bin\Debug\net11.0-windows'
$qbtDir = Join-Path $data 'tools\qbittorrent'
$ffmpegDir = Join-Path $data 'tools\ffmpeg'
$dotnetDir = Join-Path $data 'tools\dotnet'
$sevenDir = Join-Path $data 'tools\7zip'
$baseUrl = "http://127.0.0.1:$($config.Port)"
$utf8 = [Text.UTF8Encoding]::new($false)

$lock = $null
try {
    $lock = [IO.File]::Open((Join-Path $updates 'update.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
}
catch [IO.IOException] {
    Write-Host 'Another update is already running.'
    exit 0
}

function Read-JsonFile([string]$Path) {
    if (Test-Path -LiteralPath $Path) { return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json }
    return $null
}

function Write-JsonFile([string]$Path, $Value) {
    $temp = "$Path.tmp"
    [IO.File]::WriteAllText($temp, ($Value | ConvertTo-Json -Depth 8), $utf8)
    [IO.File]::Move($temp, $Path, $true)
}

$schedule = Read-JsonFile $statePath
if ($IfDue -and $schedule -and $schedule.nextRunUtc) {
    $value = $schedule.nextRunUtc
    $next = if ($value -is [DateTime]) { [DateTimeOffset]$value.ToUniversalTime() }
            elseif ($value -is [DateTimeOffset]) { $value }
            else { [DateTimeOffset]::Parse([string]$value, [Globalization.CultureInfo]::InvariantCulture) }
    if ([DateTimeOffset]::UtcNow -lt $next) {
        $lock.Dispose()
        exit 0
    }
}

$runId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 6)
$workRoot = Join-Path $env:LOCALAPPDATA 'BenosMediaServer\update-work'
Set-BenosPrivateDirectory -Path $workRoot
$work = Join-Path $workRoot "work-$runId"
$backup = Join-Path $updates "backup-$runId"
$logDir = Join-Path $updates 'logs'
New-Item -ItemType Directory -Force -Path $work, $logDir | Out-Null
$log = Join-Path $logDir "$runId.log"
$messages = [Collections.Generic.List[string]]::new()
$warnings = [Collections.Generic.List[string]]::new()
$started = [DateTimeOffset]::UtcNow.ToString('o')
$originalPath = $env:PATH
$originalDotnetRoot = $env:DOTNET_ROOT
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'never'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Log([string]$Message) {
    $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $Message"
    [IO.File]::AppendAllText($log, $line + [Environment]::NewLine, $utf8)
    Write-Host $line
}
function Note([string]$Message) { $messages.Add($Message); Log $Message }
function Warn([string]$Message) { $warnings.Add($Message); Log "WARNING: $Message" }

function Save-Status([string]$State) {
    Write-JsonFile $statusPath ([ordered]@{
        state = $State
        startedUtc = $started
        finishedUtc = $(if ($State -eq 'running') { $null } else { [DateTimeOffset]::UtcNow.ToString('o') })
        intervalHours = 24
        messages = @($messages.ToArray())
        warnings = @($warnings.ToArray())
    })
}

function Invoke-Native {
    param(
        [Parameter(Mandatory)][string]$File,
        [string[]]$Arguments = @(),
        [switch]$AllowFailure,
        [switch]$Quiet
    )
    $output = @(& $File @Arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    if (-not $Quiet -or $code -ne 0) {
        [IO.File]::AppendAllText($log, "> $File $($Arguments -join ' ')`n$($output -join "`n")`n", $utf8)
    }
    if ($code -ne 0 -and -not $AllowFailure) {
        throw "$([IO.Path]::GetFileName($File)) failed with exit code $code. See $log."
    }
    if ($AllowFailure) {
        return [pscustomobject]@{ Code = $code; Output = ($output -join "`n").Trim() }
    }
    return ($output -join "`n").Trim()
}

function Get-Json([string]$Url) {
    Invoke-RestMethod -Uri $Url -Headers @{ 'User-Agent' = 'BenosMediaServer-Updater' } -TimeoutSec 60 -MaximumRetryCount 2 -RetryIntervalSec 2
}

function Get-Text([string]$Url) {
    $content = (Invoke-WebRequest -Uri $Url -Headers @{ 'User-Agent' = 'BenosMediaServer-Updater' } -TimeoutSec 60).Content
    if ($content -is [byte[]]) { $content = [Text.Encoding]::UTF8.GetString($content) }
    return ([string]$content).Trim()
}

function Convert-Version([string]$Value) {
    if ($Value -notmatch '^(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?$') { return $null }
    $parts = @($Value.Split('.') | ForEach-Object { [int]$_ })
    while ($parts.Count -lt 4) { $parts += 0 }
    return [version]::new($parts[0], $parts[1], $parts[2], $parts[3])
}

function Save-VerifiedDownload {
    param(
        [Parameter(Mandatory)][string]$Url,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Hash,
        [ValidateSet('SHA256', 'SHA512')][string]$Algorithm = 'SHA256'
    )
    if (([uri]$Url).Scheme -ne 'https') { throw "Refusing a download that does not use HTTPS: $Url" }
    $length = if ($Algorithm -eq 'SHA256') { 64 } else { 128 }
    if ($Hash -notmatch "^[a-fA-F0-9]{$length}$") { throw "Missing or invalid checksum for $Url" }
    Invoke-Native "$env:SystemRoot\System32\curl.exe" @(
        '--fail', '--location', '--silent', '--show-error',
        '--proto', '=https', '--proto-redir', '=https',
        '--connect-timeout', '30', '--max-time', '1800',
        '--retry', '2', '--retry-delay', '3',
        '--user-agent', 'BenosMediaServer-Updater',
        '--output', $Destination, $Url) | Out-Null
    $actual = (Get-FileHash -LiteralPath $Destination -Algorithm $Algorithm).Hash
    if ($actual -ne $Hash) {
        Remove-Item -LiteralPath $Destination -Force
        throw "Checksum verification failed for $Url"
    }
}

function Save-GitHubAsset($Asset, [string]$Destination) {
    if (-not $Asset) { throw 'The release does not contain the expected Windows download.' }
    if ([string]$Asset.digest -notmatch '^sha256:([a-fA-F0-9]{64})$') {
        throw "The release does not provide a SHA-256 checksum for $($Asset.name)."
    }
    $hash = $Matches[1]
    if (([uri]$Asset.browser_download_url).Host -ne 'github.com') { throw 'Unexpected release download host.' }
    Save-VerifiedDownload -Url $Asset.browser_download_url -Destination $Destination -Hash $hash
}

function Remove-ManagedDirectory([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $full = [IO.Path]::GetFullPath($Path)
    $allowedRoots = @($updates, $workRoot, $ffmpegDir, $dotnetDir, (Join-Path $data 'tools'))
    $parent = Split-Path -Parent $full
    if ($parent -notin $allowedRoots) { throw "Refusing to remove unexpected directory: $full" }
    $item = Get-Item -LiteralPath $full -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to remove linked directory: $full" }
    Remove-Item -LiteralPath $full -Recurse -Force
}

function Get-Pointer([string]$Directory) {
    $path = Join-Path $Directory 'current.txt'
    if (Test-Path -LiteralPath $path) { return [IO.File]::ReadAllText($path).Trim() }
    return $null
}
function Set-Pointer([string]$Directory, $Value) {
    New-Item -ItemType Directory -Force -Path $Directory | Out-Null
    $path = Join-Path $Directory 'current.txt'
    if ($null -eq $Value -or $Value -eq '') {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
    else {
        [IO.File]::WriteAllText("$path.tmp", [string]$Value, $utf8)
        [IO.File]::Move("$path.tmp", $path, $true)
    }
}

function Use-Dotnet($Version) {
    $env:PATH = $originalPath
    $env:DOTNET_ROOT = $originalDotnetRoot
    if ($Version) {
        $private = Join-Path $dotnetDir $Version
        if (Test-Path -LiteralPath (Join-Path $private 'dotnet.exe')) {
            $env:PATH = "$private;$originalPath"
            $env:DOTNET_ROOT = $private
            $script:dotnet = Join-Path $private 'dotnet.exe'
            return
        }
    }
    $script:dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
}

function Get-InstalledSdk {
    $output = Invoke-Native $script:dotnet @('--list-sdks') -Quiet
    $versions = foreach ($line in ($output -split "`n")) {
        if ($line -match '^(\d+\.\d+\.\d+)\s') { $Matches[1] }
    }
    $versions | Where-Object { ([version]$_).Major -eq 11 } | Sort-Object { [version]$_ } -Descending | Select-Object -First 1
}

function Get-SevenZip {
    $release = Get-Json 'https://api.github.com/repos/ip7z/7zip/releases/latest'
    $version = ([string]$release.tag_name).TrimStart('v')
    if (-not (Convert-Version $version)) { throw "Unexpected 7-Zip version: $version" }
    $existing = Join-Path $sevenDir '7z.exe'
    $installed = Get-Pointer $sevenDir
    if ((Test-Path -LiteralPath $existing) -and $installed -and (Convert-Version $installed) -ge (Convert-Version $version)) {
        return $existing
    }
    $asset = @($release.assets | Where-Object { $_.name -match '^7z\d+-x64\.exe$' }) | Select-Object -First 1
    $installer = Join-Path $work '7zip.exe'
    Save-GitHubAsset $asset $installer
    $extract = Join-Path $work '7zip'
    New-Item -ItemType Directory -Force -Path $extract | Out-Null
    Invoke-Native "$env:SystemRoot\System32\tar.exe" @('-xf', $installer, '-C', $extract) | Out-Null
    if (-not (Test-Path -LiteralPath (Join-Path $extract '7z.exe'))) { throw 'Could not extract 7-Zip.' }
    New-Item -ItemType Directory -Force -Path $sevenDir | Out-Null
    foreach ($name in '7z.exe', '7z.dll', 'License.txt') {
        Copy-Item -LiteralPath (Join-Path $extract $name) -Destination (Join-Path $sevenDir $name) -Force
    }
    Set-Pointer $sevenDir $version
    return $existing
}

function Expand-SevenZip([string]$Archive, [string]$Destination) {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Invoke-Native (Join-Path $sevenDir '7z.exe') @('x', $Archive, "-o$Destination", '-y', '-bso0', '-bsp0') | Out-Null
}

function Get-ProjectProcesses([string]$Name, [string]$Directory) {
    $found = @(Get-CimInstance Win32_Process -Filter "Name='$Name'" | Where-Object {
        $_.ExecutablePath -and [IO.Path]::GetFullPath($_.ExecutablePath).StartsWith(
            ([IO.Path]::GetFullPath($Directory).TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)
    })
    if ($Name -eq 'BenosMediaServer.Tray.exe') {
        $dll = Join-Path $Directory 'BenosMediaServer.Tray.dll'
        $found += @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object {
            $_.CommandLine -and $_.CommandLine.IndexOf($dll, [StringComparison]::OrdinalIgnoreCase) -ge 0
        })
    }
    return $found
}

function Stop-BenosServer {
    $servers = @(Get-ProjectProcesses 'BenosMediaServer.Server.exe' $serverOut)
    if ($servers.Count -gt 0) {
        $tokenPath = Join-Path $updates 'shutdown-token'
        if (Test-Path -LiteralPath $tokenPath) {
            try {
                $token = [IO.File]::ReadAllText($tokenPath).Trim()
                Invoke-WebRequest -Uri "$baseUrl/api/updates/shutdown" -Method Post -Headers @{ 'X-Benos-Shutdown' = $token } -TimeoutSec 10 | Out-Null
            }
            catch { Log "Graceful shutdown request failed: $($_.Exception.Message)" }
        }
        foreach ($server in $servers) {
            $process = Get-Process -Id $server.ProcessId -ErrorAction SilentlyContinue
            if ($process -and -not $process.WaitForExit(30000)) {
                throw 'The media server did not stop within 30 seconds.'
            }
        }
    }
    # Wait for the dedicated torrent process to exit.
    for ($i = 0; $i -lt 20; $i++) {
        if (@(Get-ProjectProcesses 'qbittorrent.exe' $qbtDir).Count -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }
    if (@(Get-ProjectProcesses 'qbittorrent.exe' $qbtDir).Count -gt 0) {
        throw 'The dedicated BitTorrent client is still running.'
    }
}

function Stop-ForRollback {
    try { Stop-BenosServer }
    catch {
        Log "Stopping failed during rollback: $($_.Exception.Message)"
        foreach ($p in @(Get-ProjectProcesses 'BenosMediaServer.Server.exe' $serverOut)) {
            Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
        }
        Start-Sleep -Seconds 2
        foreach ($p in @(Get-ProjectProcesses 'qbittorrent.exe' $qbtDir)) {
            Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
        }
        Start-Sleep -Seconds 1
    }
}

function Start-BenosServer {
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $exe = Join-Path $serverOut 'BenosMediaServer.Server.exe'
    Start-Process -FilePath $exe -ArgumentList @('--contentRoot', "`"$serverDir`"") -WorkingDirectory $serverDir -WindowStyle Hidden | Out-Null
}

function Start-BenosTray {
    $exe = Join-Path $trayOut 'BenosMediaServer.Tray.exe'
    if (Test-Path -LiteralPath $exe) {
        Start-Process -FilePath $exe -ArgumentList '--background' -WorkingDirectory $trayOut -WindowStyle Hidden | Out-Null
    }
}

function Test-BenosHealth([int]$Seconds = 60) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        try {
            $health = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 3
            if ($health.status -eq 'ok') {
                $settings = Read-JsonFile (Join-Path $data 'qbittorrent\settings.json')
                if ($settings -and $settings.Enabled) {
                    $torrents = Invoke-RestMethod "$baseUrl/api/torrents" -Headers @{ 'X-Benos-Request' = '1' } -TimeoutSec 5
                    if (-not $torrents.status.running) { throw 'BitTorrent has not started yet.' }
                }
                return $true
            }
        }
        catch { }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}

function Copy-Directory([string]$Source, [string]$Destination) {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    & robocopy.exe $Source $Destination /E /COPY:DAT /DCOPY:DAT /R:2 /W:1 /NFL /NDL /NJH /NJS /NP /XJ | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying $Source to $Destination failed (robocopy $LASTEXITCODE)." }
}

function Restore-Directory([string]$Source, [string]$Destination) {
    & robocopy.exe $Source $Destination /MIR /COPY:DAT /DCOPY:DAT /R:2 /W:1 /NFL /NDL /NJH /NJS /NP /XJ | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Restoring $Destination failed (robocopy $LASTEXITCODE)." }
}

function Get-NuGetCandidate([string]$Id, [string]$Current) {
    $lower = $Id.ToLowerInvariant()
    $index = Get-Json "https://api.nuget.org/v3-flatcontainer/$lower/index.json"
    $currentVersion = Convert-Version $Current
    if (-not $currentVersion) { throw "Cannot automatically update $Id from version $Current." }
    $stable = @($index.versions | Where-Object { $_ -match '^\d+\.\d+\.\d+(\.\d+)?$' } |
        Sort-Object { Convert-Version $_ } -Descending)
    $compatible = @($stable | Where-Object {
        $v = Convert-Version $_
        $v -gt $currentVersion -and $v.Major -eq $currentVersion.Major
    })
    $major = @($stable | Where-Object { (Convert-Version $_).Major -gt $currentVersion.Major }) | Select-Object -First 1
    $selected = $null
    foreach ($candidate in $compatible) {
        $registration = Get-Json "https://api.nuget.org/v3/registration5-gz-semver2/$lower/$candidate.json"
        if (-not $registration.listed) { continue }
        $catalog = Get-Json $registration.catalogEntry
        if ($catalog.vulnerabilities -and @($catalog.vulnerabilities).Count -gt 0) { continue }
        if ($catalog.deprecation) { continue }
        $selected = $candidate
        break
    }
    [pscustomobject]@{ Selected = $selected; Major = $major }
}

function Get-FfmpegCurrent {
    $pointer = Get-Pointer $ffmpegDir
    $candidates = [Collections.Generic.List[string]]::new()
    if ($pointer) { $candidates.Add((Join-Path $ffmpegDir "$pointer\bin\ffmpeg.exe")) }
    $command = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
    if ($command) { $candidates.Add($command.Source) }
    $winget = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages\Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe'
    if (Test-Path -LiteralPath $winget) {
        Get-ChildItem -LiteralPath $winget -Directory | ForEach-Object { $candidates.Add((Join-Path $_.FullName 'bin\ffmpeg.exe')) }
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            $line = & $candidate -version | Select-Object -First 1
            if ($line -match 'ffmpeg version n?(\d+(?:\.\d+)+)') { return $Matches[1] }
        }
    }
    return $null
}

$oldHead = $null
$newHead = $null
$dependencyOriginal = @{}
$dependencyWritten = @{}
$changed = $false
$deploying = $false
$wasRunning = $false
$trayWasRunning = $false
$backupComplete = $false
$finalState = 'failed'
$deferred = $false
$previousFfmpeg = Get-Pointer $ffmpegDir
$previousDotnet = Get-Pointer $dotnetDir
$stagedFfmpeg = $null
$stagedDotnet = $null
$stagedQbt = $null
$exitCode = 0
$script:resumeRefresh = $false
$deferPath = Join-Path $updates 'deferred.json'

function Test-CanDefer {
    if (-not (Test-Path -LiteralPath $deferPath)) {
        Write-JsonFile $deferPath @{ sinceUtc = [DateTimeOffset]::UtcNow.ToString('o') }
        return $true
    }
    $since = (Get-Item -LiteralPath $deferPath).LastWriteTimeUtc
    return ([DateTime]::UtcNow - $since).TotalHours -lt 3
}

Push-Location $root
try {
    if ($CheckOnly) {
        if (Test-Path -LiteralPath $statusPath) {
            Copy-Item -LiteralPath $statusPath -Destination (Join-Path $work 'previous-status.json') -Force
        }
    }
    else { Save-Status 'running' }
    Log "Starting update for $root"

    # Prefer a newer system SDK if the system installation has since been updated.
    Use-Dotnet $null
    $systemSdk = Get-InstalledSdk
    if ($previousDotnet -and (-not $systemSdk -or [version]$previousDotnet -gt [version]$systemSdk)) {
        Use-Dotnet $previousDotnet
    }
    else {
        Use-Dotnet $null
    }

    Set-BenosPrivateDirectory -Path $data
    if (Test-Path -LiteralPath $config.DownloadDirectory) {
        Set-BenosPrivateDirectory -Path $config.DownloadDirectory
    }

    if (-not $CheckOnly) {
        try {
            $refresh = Invoke-RestMethod "$baseUrl/api/refresh" -TimeoutSec 5
            if ($refresh.state -in @('starting', 'scanning', 'matching')) {
                if (Test-CanDefer) { $deferred = $true }
                else {
                    $script:resumeRefresh = $true
                    Log 'The library refresh has postponed updates for several hours; continuing with the update.'
                }
            }
        }
        catch { Log "Could not read library refresh status: $($_.Exception.Message)" }
    }
    if ($deferred) {
        Note 'The library is being updated. The software update will be retried in one hour.'
        $finalState = 'deferred'
    }
    else {
        # 1. Project source from the configured GitHub repository.
        try {
            $branch = Invoke-Native 'git.exe' @('branch', '--show-current') -Quiet
            $remote = Invoke-Native 'git.exe' @('remote', 'get-url', 'origin') -Quiet
            if ($remote -notmatch '^(https://github\.com/|git@github\.com:)makdaddy8888/BenosMediaServer(\.git)?/?$') {
                throw 'The Git remote is not the expected BenosMediaServer repository.'
            }
            if ($branch -ne 'main') {
                Warn "Project source update skipped because the current branch is '$branch'."
            }
            else {
                Invoke-Native 'git.exe' @('fetch', '--no-tags', 'origin', 'refs/heads/main') | Out-Null
                $head = Invoke-Native 'git.exe' @('rev-parse', 'HEAD') -Quiet
                $target = Invoke-Native 'git.exe' @('rev-parse', 'FETCH_HEAD') -Quiet
                if ($head -eq $target) {
                    Note 'Project source is up to date.'
                }
                else {
                    $ancestor = Invoke-Native 'git.exe' @('merge-base', '--is-ancestor', $head, $target) -AllowFailure -Quiet
                    $ahead = Invoke-Native 'git.exe' @('merge-base', '--is-ancestor', $target, $head) -AllowFailure -Quiet
                    if ($ancestor.Code -ne 0) {
                        if ($ahead.Code -eq 0) { Note 'Local project commits are ahead of GitHub; keeping the local version.' }
                        else { Warn 'Project source update skipped because local and GitHub history have diverged.' }
                    }
                    else {
                        $incoming = @((Invoke-Native 'git.exe' @('-c', 'core.quotepath=false', 'diff', '--name-only', '--no-renames', $head, $target) -Quiet) -split "`n" | Where-Object { $_ })
                        $conflicts = @()
                        foreach ($file in $incoming) {
                            $file = $file.TrimEnd("`r")
                            $status = Invoke-Native 'git.exe' @('status', '--porcelain', '--ignored', '--untracked-files=all', '--', $file) -Quiet
                            if ($status) { $conflicts += $file }
                        }
                        if ($conflicts.Count -gt 0) {
                            Warn "Project source update skipped to preserve local files: $($conflicts -join ', ')"
                        }
                        elseif ($CheckOnly) {
                            Note "Project source update available: $($target.Substring(0, 8))."
                        }
                        else {
                            Invoke-Native 'git.exe' @('-c', 'core.hooksPath=NUL', 'merge', '--ff-only', '--no-overwrite-ignore', $target) | Out-Null
                            $oldHead = $head
                            $newHead = $target
                            $changed = $true
                            Note "Project source updated to $($target.Substring(0, 8))."
                        }
                    }
                }
            }
        }
        catch {
            Warn "Could not update project source: $($_.Exception.Message)"
        }

        # 2. NuGet dependencies.
        $projects = @(Get-ChildItem -Path (Join-Path $root 'src'), (Join-Path $root 'tests') -Filter '*.csproj' -Recurse -File |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj|data)[\\/]' })
        foreach ($project in $projects) {
            $path = $project.FullName
            $bytes = [IO.File]::ReadAllBytes($path)
            $text = [IO.File]::ReadAllText($path)
            $updated = $text
            $matchesFound = [regex]::Matches($text, '<PackageReference\s+Include="(?<id>[^"]+)"\s+Version="(?<version>[^"]+)"')
            foreach ($match in $matchesFound) {
                $id = $match.Groups['id'].Value
                $current = $match.Groups['version'].Value
                try {
                    $candidate = Get-NuGetCandidate $id $current
                    if ($candidate.Major) {
                        Warn "$id $($candidate.Major) is a new major version and requires a manual update."
                    }
                    if ($candidate.Selected) {
                        $replacement = $match.Value.Replace("Version=`"$current`"", "Version=`"$($candidate.Selected)`"")
                        $updated = $updated.Replace($match.Value, $replacement)
                        Note "$id $current -> $($candidate.Selected) ($($project.Name))"
                    }
                }
                catch { Warn "Could not check ${id}: $($_.Exception.Message)" }
            }
            if (-not $CheckOnly -and $updated -ne $text) {
                if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -ne [Convert]::ToBase64String($bytes)) {
                    throw "Project file changed while checking updates: $path"
                }
                $dependencyOriginal[$path] = $bytes
                $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191
                $encoding = [Text.UTF8Encoding]::new($hasBom)
                [IO.File]::WriteAllText($path, $updated, $encoding)
                $dependencyWritten[$path] = [IO.File]::ReadAllBytes($path)
                $changed = $true
            }
        }

        # 3. .NET SDK and runtime, installed for this project without administrator rights.
        try {
            $metadata = Get-Json 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json'
            $latest = [string]$metadata.'latest-sdk'
            $installed = Get-InstalledSdk
            if ($latest -notmatch '^11\.\d+\.\d+$') { throw "Unexpected .NET SDK version: $latest" }
            if (-not $installed -or [version]$latest -gt [version]$installed) {
                Note ".NET SDK $installed -> $latest"
                if (-not $CheckOnly) {
                    $sdk = @($metadata.releases | ForEach-Object { $_.sdks } | Where-Object { $_ -and $_.version -eq $latest }) | Select-Object -First 1
                    $file = @($sdk.files | Where-Object { $_.name -eq 'dotnet-sdk-win-x64.zip' }) | Select-Object -First 1
                    if (-not $file) { throw '.NET SDK download was not found.' }
                    if (([uri]$file.url).Host -notin @('builds.dotnet.microsoft.com', 'download.visualstudio.microsoft.com', 'dotnetcli.azureedge.net', 'dotnetcli.blob.core.windows.net')) {
                        throw 'Unexpected .NET download host.'
                    }
                    $archive = Join-Path $work 'dotnet.zip'
                    Save-VerifiedDownload -Url $file.url -Destination $archive -Hash $file.hash -Algorithm SHA512
                    $destination = Join-Path $dotnetDir $latest
                    if (Test-Path -LiteralPath $destination) { Remove-ManagedDirectory $destination }
                    New-Item -ItemType Directory -Force -Path $destination | Out-Null
                    Expand-Archive -LiteralPath $archive -DestinationPath $destination
                    $stagedDotnet = $latest
                    Use-Dotnet $latest
                    $changed = $true
                }
            }
            else { Note ".NET SDK $installed is up to date." }
        }
        catch {
            if ($stagedDotnet) { throw }
            Warn "Could not update .NET: $($_.Exception.Message)"
        }

        # 4. qBittorrent and FFmpeg.
        try {
            $qbtExe = Join-Path $qbtDir 'qbittorrent.exe'
            if ($config.TorrentExecutable -and [IO.Path]::GetFullPath($config.TorrentExecutable) -ne [IO.Path]::GetFullPath($qbtExe)) {
                Warn 'qBittorrent uses a custom executable path; update that installation separately.'
            }
            elseif (Test-Path -LiteralPath $qbtExe) {
                $release = Get-Json 'https://api.github.com/repos/qbittorrent/qBittorrent/releases/latest'
                $latest = ([string]$release.tag_name) -replace '^release-', ''
                $info = (Get-Item -LiteralPath $qbtExe).VersionInfo
                $current = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)"
                if (-not (Convert-Version $latest)) { throw "Unexpected qBittorrent version: $latest" }
                if ((Convert-Version $latest) -gt (Convert-Version $current)) {
                    if ((Convert-Version $latest).Major -ne (Convert-Version $current).Major) {
                        Warn "qBittorrent $latest is a new major version and requires a manual update."
                    }
                    else {
                        Note "qBittorrent $current -> $latest"
                        if (-not $CheckOnly) {
                            Get-SevenZip | Out-Null
                            $asset = @($release.assets | Where-Object name -eq "qbittorrent_${latest}_x64_setup.exe") | Select-Object -First 1
                            $archive = Join-Path $work 'qbittorrent.exe'
                            Save-GitHubAsset $asset $archive
                            $extract = Join-Path $work 'qbittorrent'
                            Expand-SevenZip $archive $extract
                            $newExe = Join-Path $extract 'qbittorrent.exe'
                            if (-not (Test-Path -LiteralPath $newExe)) { throw 'The qBittorrent archive does not contain qbittorrent.exe.' }
                            $newInfo = (Get-Item -LiteralPath $newExe).VersionInfo
                            if ((Convert-Version "$($newInfo.FileMajorPart).$($newInfo.FileMinorPart).$($newInfo.FileBuildPart)") -ne (Convert-Version $latest)) {
                                throw 'The extracted qBittorrent version does not match the release.'
                            }
                            $stagedQbt = $extract
                            $changed = $true
                        }
                    }
                }
                else { Note "qBittorrent $current is up to date." }
            }
            else { Warn 'The dedicated qBittorrent installation was not found.' }
        }
        catch { Warn "Could not update qBittorrent: $($_.Exception.Message)" }

        try {
            if ($config.FfprobePath -and [IO.Path]::IsPathRooted($config.FfprobePath)) {
                Warn 'FFprobe uses a custom path; update that FFmpeg installation separately.'
            }
            else {
                $latest = Get-Text 'https://www.gyan.dev/ffmpeg/builds/release-version'
                $current = Get-FfmpegCurrent
                if (-not (Convert-Version $latest)) { throw "Unexpected FFmpeg version: $latest" }
                if (-not $current -or (Convert-Version $latest) -gt (Convert-Version $current)) {
                    Note "FFmpeg $current -> $latest"
                    if (-not $CheckOnly) {
                        Get-SevenZip | Out-Null
                        $url = "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-$latest-full_build.7z"
                        $hash = Get-Text "$url.sha256"
                        $archive = Join-Path $work 'ffmpeg.7z'
                        Save-VerifiedDownload -Url $url -Destination $archive -Hash $hash
                        $destination = Join-Path $ffmpegDir $latest
                        if (Test-Path -LiteralPath $destination) { Remove-ManagedDirectory $destination }
                        $extract = Join-Path $work 'ffmpeg'
                        Expand-SevenZip $archive $extract
                        $source = Join-Path $extract "ffmpeg-$latest-full_build"
                        foreach ($name in 'ffmpeg.exe', 'ffprobe.exe') {
                            $exe = Join-Path $source "bin\$name"
                            if (-not (Test-Path -LiteralPath $exe)) { throw "The FFmpeg archive does not contain $name." }
                            $versionOutput = Invoke-Native $exe @('-version') -Quiet
                            if ($versionOutput -notmatch [regex]::Escape("version $latest")) { throw "Unexpected version in $name." }
                        }
                        New-Item -ItemType Directory -Force -Path $ffmpegDir | Out-Null
                        Move-Item -LiteralPath $source -Destination $destination
                        $stagedFfmpeg = $latest
                        $changed = $true
                    }
                }
                else { Note "FFmpeg $current is up to date." }
            }
        }
        catch { Warn "Could not update FFmpeg: $($_.Exception.Message)" }


    if ($CheckOnly) {
        $finalState = if ($warnings.Count) { 'completed-with-warnings' } else { 'checked' }
    }
    else {
        $artifacts = Join-Path $work 'artifacts'
        $solution = Join-Path $root 'BenosMediaServer.slnx'

        function Get-VulnerablePackages {
            $feed = Get-Json 'https://api.nuget.org/v3/vulnerabilities/index.json'
            $advisories = @{}
            foreach ($page in $feed) {
                $content = Get-Json $page.'@id'
                foreach ($property in $content.PSObject.Properties) {
                    $advisories[$property.Name.ToLowerInvariant()] = @($property.Value)
                }
            }
            $found = @{}
            $assetsFiles = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'obj') -Filter 'project.assets.json' -Recurse -File)
            foreach ($assetsFile in $assetsFiles) {
                $assets = Get-Content -LiteralPath $assetsFile.FullName -Raw | ConvertFrom-Json
                foreach ($library in $assets.libraries.PSObject.Properties) {
                    if ($library.Value.type -ne 'package') { continue }
                    $split = $library.Name.LastIndexOf('/')
                    $id = $library.Name.Substring(0, $split)
                    $version = $library.Name.Substring($split + 1)
                    $key = $id.ToLowerInvariant()
                    if (-not $advisories.ContainsKey($key)) { continue }
                    foreach ($advisory in $advisories[$key]) {
                        if (Test-VersionInRange $version ([string]$advisory.versions)) {
                            $projectFile = [string]$assets.project.restore.projectPath
                            $found["$projectFile|$id|$version"] = [pscustomobject]@{
                                Project = $projectFile; Id = $id; Version = $version
                            }
                        }
                    }
                }
            }
            return @($found.Values)
        }

        function Test-VersionInRange([string]$Version, [string]$Range) {
            # NuGet advisory ranges have the form [minimum, maximum).
            if ($Range -notmatch '^(?<lo>[\[(])(?<min>[^,]*),(?<max>[^\])]*)(?<hi>[\])])$') {
                if ($Range -match '^\[(?<exact>[^\]]+)\]$') { return $Version -eq $Matches['exact'] }
                throw "Unrecognized vulnerability version range: $Range"
            }
            $lo = $Matches['lo']; $hi = $Matches['hi']
            $min = $Matches['min'].Trim(); $max = $Matches['max'].Trim()
            if ($min) {
                $c = Compare-NuGetVersion $Version $min
                if ($c -lt 0 -or ($c -eq 0 -and $lo -eq '(')) { return $false }
            }
            if ($max) {
                $c = Compare-NuGetVersion $Version $max
                if ($c -gt 0 -or ($c -eq 0 -and $hi -eq ')')) { return $false }
            }
            return $true
        }

        function Compare-NuGetVersion([string]$A, [string]$B) {
            $aParts = ($A -split '\+', 2)[0] -split '-', 2
            $bParts = ($B -split '\+', 2)[0] -split '-', 2
            $av = Convert-Version $aParts[0]
            $bv = Convert-Version $bParts[0]
            if (-not $av -or -not $bv) { throw "Cannot compare package versions $A and $B." }
            $c = $av.CompareTo($bv)
            if ($c -ne 0) { return $c }
            if ($aParts.Count -eq 1 -and $bParts.Count -eq 1) { return 0 }
            if ($aParts.Count -eq 1) { return 1 }
            if ($bParts.Count -eq 1) { return -1 }
            return [string]::Compare($aParts[1], $bParts[1], [StringComparison]::OrdinalIgnoreCase)
        }

        function Restore-Packages {
            Invoke-Native $script:dotnet @('restore', $solution, '--source', 'https://api.nuget.org/v3/index.json',
                '--artifacts-path', $artifacts, '-p:NuGetAudit=true', '-p:NuGetAuditMode=all') | Out-Null
        }

        Restore-Packages
        $vulnerable = @()
        try { $vulnerable = @(Get-VulnerablePackages) }
        catch { Warn "Could not check packages for known vulnerabilities: $($_.Exception.Message)" }

        foreach ($package in $vulnerable) {
            try {
                $lower = $package.Id.ToLowerInvariant()
                $index = Get-Json "https://api.nuget.org/v3-flatcontainer/$lower/index.json"
                $current = Convert-Version (($package.Version -split '-', 2)[0])
                $candidates = @($index.versions | Where-Object { $_ -match '^\d+\.\d+\.\d+(\.\d+)?$' -and (Convert-Version $_) -gt $current } |
                    Sort-Object { Convert-Version $_ })
                $fixed = $null
                foreach ($candidate in $candidates) {
                    $registration = Get-Json "https://api.nuget.org/v3/registration5-gz-semver2/$lower/$candidate.json"
                    if (-not $registration.listed) { continue }
                    $catalog = Get-Json $registration.catalogEntry
                    if ($catalog.vulnerabilities -and @($catalog.vulnerabilities).Count -gt 0) { continue }
                    if ($catalog.deprecation) { continue }
                    $fixed = $candidate
                    break
                }
                if (-not $fixed) {
                    Warn "No fixed version was found for $($package.Id) $($package.Version)."
                    continue
                }
                $path = [IO.Path]::GetFullPath($package.Project)
                if (-not $dependencyOriginal.ContainsKey($path)) {
                    $dependencyOriginal[$path] = [IO.File]::ReadAllBytes($path)
                }
                $text = [IO.File]::ReadAllText($path)
                $escaped = [regex]::Escape($package.Id)
                $pattern = '<PackageReference\s+Include="' + $escaped + '"\s+Version="[^"]+"'
                if ([regex]::IsMatch($text, $pattern, 'IgnoreCase')) {
                    $text = [regex]::Replace($text, $pattern, "<PackageReference Include=`"$($package.Id)`" Version=`"$fixed`"", 'IgnoreCase')
                }
                else {
                    $newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
                    $entry = "  <ItemGroup>$newline    <PackageReference Include=`"$($package.Id)`" Version=`"$fixed`" />$newline  </ItemGroup>$newline"
                    $at = $text.LastIndexOf('</Project>')
                    if ($at -lt 0) { throw "Cannot edit $path" }
                    $text = $text.Insert($at, $entry)
                }
                [IO.File]::WriteAllText($path, $text, $utf8)
                $dependencyWritten[$path] = [IO.File]::ReadAllBytes($path)
                $changed = $true
                Note "Security update: $($package.Id) $($package.Version) -> $fixed"
            }
            catch { Warn "Could not fix vulnerable package $($package.Id): $($_.Exception.Message)" }
        }

        if ($changed -or $ForceDeploy) {
            Log 'Building and testing the update before restarting the server.'
            Invoke-Native $script:dotnet @('build', $solution, '--artifacts-path', $artifacts, '--nologo', '-v', 'q') | Out-Null

            $remaining = @()
            try { $remaining = @(Get-VulnerablePackages) }
            catch { Warn "Could not verify package vulnerabilities after updating: $($_.Exception.Message)" }
            foreach ($package in $remaining) {
                Warn "Known vulnerability remains in $($package.Id) $($package.Version)."
            }

            # Put staged media tools first on PATH for the test processes only.
            $testPath = $env:PATH
            if ($stagedFfmpeg) { $env:PATH = "$(Join-Path $ffmpegDir "$stagedFfmpeg\bin");$testPath" }
            try {
                Invoke-Native $script:dotnet @('test', (Join-Path $root 'tests\BenosMediaServer.Server.Tests\BenosMediaServer.Server.Tests.csproj'),
                    '--artifacts-path', $artifacts, '--no-build', '--no-restore', '--nologo', '-v', 'q') | Out-Null
            }
            finally {
                $env:PATH = $testPath
            }

            $wasRunning = @(Get-ProjectProcesses 'BenosMediaServer.Server.exe' $serverOut).Count -gt 0
            $trayWasRunning = @(Get-ProjectProcesses 'BenosMediaServer.Tray.exe' $trayOut).Count -gt 0

            if ($wasRunning) {
                $refresh = Invoke-RestMethod "$baseUrl/api/refresh" -TimeoutSec 10
                if ($refresh.state -in @('starting', 'scanning', 'matching')) {
                    if (Test-CanDefer) {
                        $deferred = $true
                        throw 'The library started updating; deployment will be retried.'
                    }
                    $script:resumeRefresh = $true
                }
            }

            # Stop gracefully before taking a consistent backup.
            $deploying = $true
            Stop-BenosServer
            foreach ($tray in @(Get-ProjectProcesses 'BenosMediaServer.Tray.exe' $trayOut)) {
                Stop-Process -Id $tray.ProcessId -Force
                $p = Get-Process -Id $tray.ProcessId -ErrorAction SilentlyContinue
                if ($p) { $p.WaitForExit(10000) | Out-Null }
            }

            New-Item -ItemType Directory -Force -Path $backup | Out-Null
            if (Test-Path -LiteralPath $serverOut) { Copy-Directory $serverOut (Join-Path $backup 'server') }
            if (Test-Path -LiteralPath $trayOut) { Copy-Directory $trayOut (Join-Path $backup 'tray') }
            foreach ($name in 'library.db', 'library.db-wal', 'library.db-shm') {
                $db = Join-Path $data $name
                if (Test-Path -LiteralPath $db) { Copy-Item -LiteralPath $db -Destination (Join-Path $backup $name) -Force }
            }
            if ($stagedQbt) {
                Copy-Directory $qbtDir (Join-Path $backup 'qbittorrent')
                $profile = Join-Path $data 'qbittorrent\profile'
                if (Test-Path -LiteralPath $profile) { Copy-Directory $profile (Join-Path $backup 'qbittorrent-profile') }
            }
            $backupComplete = $true

            if ($stagedFfmpeg) { Set-Pointer $ffmpegDir $stagedFfmpeg }
            if ($stagedDotnet) { Set-Pointer $dotnetDir $stagedDotnet }
            if ($stagedQbt) {
                $oldQbt = Join-Path $data "tools\qbittorrent-old-$runId"
                Move-Item -LiteralPath $qbtDir -Destination $oldQbt
                try { Move-Item -LiteralPath $stagedQbt -Destination $qbtDir }
                catch {
                    Move-Item -LiteralPath $oldQbt -Destination $qbtDir
                    throw
                }
            }

            # Build into the normal output folders used by the tray application.
            Invoke-Native $script:dotnet @('build', $solution, '--nologo', '-v', 'q') | Out-Null

            if ($wasRunning) {
                Start-BenosServer
                if (-not (Test-BenosHealth 90)) { throw 'The updated server did not pass its health check.' }
            }
            if ($trayWasRunning) { Start-BenosTray }
            $deploying = $false
            if ($wasRunning -and $script:resumeRefresh) {
                try {
                    Invoke-RestMethod "$baseUrl/api/refresh" -Method Post -TimeoutSec 10 | Out-Null
                    Note 'The interrupted library refresh was restarted.'
                }
                catch { Warn "Could not restart the library refresh: $($_.Exception.Message)" }
            }
            Note 'The update was built, tested, and installed.'
            $finalState = if ($warnings.Count) { 'completed-with-warnings' } else { 'updated' }
        }
        else {
            foreach ($package in $vulnerable) {
                Warn "Known vulnerability remains in $($package.Id) $($package.Version)."
            }
            $finalState = if ($warnings.Count) { 'completed-with-warnings' } else { 'up-to-date' }
        }
    }
    }
}
catch {
    $failure = $_.Exception.Message
    Log "Update failed: $failure"
    Log $_.ScriptStackTrace
    if ($deferred) {
        Note 'The library is being updated. The software update will be retried in one hour.'
        $finalState = 'deferred'
    }
    else {
        Warn $failure
        $finalState = 'failed'
        $exitCode = 1
    }

    $rollbackErrors = [Collections.Generic.List[string]]::new()
    if ($deploying) {
        try { Stop-ForRollback } catch { $rollbackErrors.Add($_.Exception.Message) }
        foreach ($tray in @(Get-ProjectProcesses 'BenosMediaServer.Tray.exe' $trayOut)) {
            Stop-Process -Id $tray.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }

    if ($deploying -and $backupComplete) {
        try {
            if (Test-Path -LiteralPath (Join-Path $backup 'server')) { Restore-Directory (Join-Path $backup 'server') $serverOut }
            if (Test-Path -LiteralPath (Join-Path $backup 'tray')) { Restore-Directory (Join-Path $backup 'tray') $trayOut }
            foreach ($name in 'library.db', 'library.db-wal', 'library.db-shm') {
                $saved = Join-Path $backup $name
                $db = Join-Path $data $name
                if (Test-Path -LiteralPath $saved) { Copy-Item -LiteralPath $saved -Destination $db -Force }
                elseif (Test-Path -LiteralPath $db) { Remove-Item -LiteralPath $db -Force }
            }
            if ($stagedQbt -and (Test-Path -LiteralPath (Join-Path $backup 'qbittorrent'))) {
                Restore-Directory (Join-Path $backup 'qbittorrent') $qbtDir
                $profileBackup = Join-Path $backup 'qbittorrent-profile'
                if (Test-Path -LiteralPath $profileBackup) {
                    Restore-Directory $profileBackup (Join-Path $data 'qbittorrent\profile')
                }
            }
            Set-Pointer $ffmpegDir $previousFfmpeg
            Set-Pointer $dotnetDir $previousDotnet
        }
        catch { $rollbackErrors.Add($_.Exception.Message) }
    }

    foreach ($path in @($dependencyOriginal.Keys)) {
        try {
            $currentBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($path))
            if ($dependencyWritten.ContainsKey($path) -and
                $currentBytes -eq [Convert]::ToBase64String($dependencyWritten[$path])) {
                [IO.File]::WriteAllBytes($path, $dependencyOriginal[$path])
            }
            elseif ($currentBytes -ne [Convert]::ToBase64String($dependencyOriginal[$path])) {
                throw "Preserved a project file that was edited during the update: $path"
            }
        }
        catch { $rollbackErrors.Add($_.Exception.Message) }
    }

    if ($oldHead -and $newHead) {
        try {
            $head = Invoke-Native 'git.exe' @('rev-parse', 'HEAD') -Quiet
            if ($head -ne $newHead) { throw 'Git history changed during the update; source rollback was skipped.' }
            Invoke-Native 'git.exe' @('reset', '--keep', $oldHead) | Out-Null
        }
        catch { $rollbackErrors.Add($_.Exception.Message) }
    }

    try {
        Use-Dotnet $null
        $systemSdk = Get-InstalledSdk
        if ($previousDotnet -and (-not $systemSdk -or [version]$previousDotnet -gt [version]$systemSdk)) {
            Use-Dotnet $previousDotnet
        }
        if ($deploying) {
            if ($wasRunning) {
                Start-BenosServer
                if (-not (Test-BenosHealth 90)) { throw 'The previous server did not restart successfully.' }
                if ($script:resumeRefresh) {
                    Invoke-RestMethod "$baseUrl/api/refresh" -Method Post -TimeoutSec 10 | Out-Null
                }
            }
            if ($trayWasRunning) { Start-BenosTray }
        }
    }
    catch { $rollbackErrors.Add($_.Exception.Message) }

    if ($rollbackErrors.Count) {
        foreach ($errorMessage in $rollbackErrors) { Warn "Rollback: $errorMessage" }
        $finalState = 'rollback-failed'
        $exitCode = 1
    }
    elseif ($changed) {
        Note 'The previous version of the project and its dependencies was restored.'
        if (-not $deferred) { $finalState = 'rolled-back' }
    }
}
finally {
    try {
        if (-not $CheckOnly) {
            $hours = if ($deferred) { 1 } else { 24 }
            if (-not $deferred -and (Test-Path -LiteralPath $deferPath)) { Remove-Item -LiteralPath $deferPath -Force }
            Write-JsonFile $statePath @{ nextRunUtc = [DateTimeOffset]::UtcNow.AddHours($hours).ToString('o') }
            Save-Status $finalState
        }
        else {
            # A manual check should not replace the status of the last installed update.
            if (Test-Path -LiteralPath (Join-Path $work 'previous-status.json')) {
                Copy-Item -LiteralPath (Join-Path $work 'previous-status.json') -Destination $statusPath -Force
            }
        }
    }
    catch { Write-Warning "Could not save update status: $($_.Exception.Message)" }

    $env:PATH = $originalPath
    $env:DOTNET_ROOT = $originalDotnetRoot
    Pop-Location

    try {
        Remove-ManagedDirectory $work
        if (-not $CheckOnly -and $finalState -ne 'rollback-failed') {
            $backups = @(Get-ChildItem -LiteralPath $updates -Directory -Filter 'backup-*' | Sort-Object Name -Descending)
            foreach ($old in @($backups | Select-Object -Skip 2)) { Remove-ManagedDirectory $old.FullName }
            foreach ($old in @(Get-ChildItem -LiteralPath (Join-Path $data 'tools') -Directory -Filter 'qbittorrent-old-*' -ErrorAction SilentlyContinue)) {
                # Keep the most recent previous qBittorrent installation.
                if ($old.Name -ne "qbittorrent-old-$runId") {
                    $latestOld = Get-ChildItem -LiteralPath (Join-Path $data 'tools') -Directory -Filter 'qbittorrent-old-*' |
                        Sort-Object Name -Descending | Select-Object -First 1
                    if ($old.FullName -ne $latestOld.FullName) { Remove-ManagedDirectory $old.FullName }
                }
            }
            foreach ($toolRoot in @($ffmpegDir, $dotnetDir)) {
                if (Test-Path -LiteralPath $toolRoot) {
                    $active = Get-Pointer $toolRoot
                    $versions = @(Get-ChildItem -LiteralPath $toolRoot -Directory | Sort-Object LastWriteTimeUtc -Descending)
                    $keep = @($active)
                    if ($toolRoot -eq $ffmpegDir) { $keep += $previousFfmpeg } else { $keep += $previousDotnet }
                    foreach ($versionDir in $versions) {
                        if ($versionDir.Name -notin $keep) { Remove-ManagedDirectory $versionDir.FullName }
                    }
                }
            }
            Get-ChildItem -LiteralPath $logDir -File -Filter '*.log' | Sort-Object Name -Descending |
                Select-Object -Skip 30 | Remove-Item -Force
        }
    }
    catch { Write-Warning "Could not clean up update files: $($_.Exception.Message)" }
    $lock.Dispose()
}
exit $exitCode
