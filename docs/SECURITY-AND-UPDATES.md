# Security and automatic updates

## Security

The media server accepts only loopback connections and rejects requests from other websites. It has no user sign-in, so keep it on localhost.

The project folder, application data, and torrent download folder grant access only to the current Windows user, SYSTEM, and Administrators. To apply these permissions, run:

```powershell
pwsh -File .\scripts\Secure-Project.ps1
```

New torrents are checked before their files are downloaded. Only supported videos and subtitles are selected. The default limit is 100 GB per torrent and can be changed with `Torrents:MaxDownloadSizeGB` in the local configuration.

Restricting the Windows Firewall rules for qBittorrent requires an administrator PowerShell window:

```powershell
pwsh -File .\scripts\Restrict-TorrentFirewall.ps1
```

## Automatic updates

Install the scheduled task for the current Windows user:

```powershell
pwsh -File .\scripts\Install-AutomaticUpdates.ps1
```

The task checks every 15 minutes and at sign-in, and performs an update every 24 hours. It runs while the user is signed in and catches up if the computer was off.

Each update:

- Fast-forwards the `main` branch from the project's GitHub repository, preserving local changes.
- Installs stable NuGet package updates within the current major version and checks for known vulnerabilities, including in transitive packages.
- Updates .NET 11, FFmpeg, and qBittorrent, verifying downloaded files against published checksums.
- Builds the project and runs tests before restarting the server.
- Backs up the application and database and restores the previous version if installation fails.

New major versions of NuGet packages and qBittorrent are reported for manual review. Updates are postponed while the library is refreshing. The updater does not create commits or push changes.

The latest result is available under **Software updates** in the dashboard. Logs and backups are stored in `src\BenosMediaServer.Server\data\updates`.

To check for updates without installing them:

```powershell
pwsh -File .\scripts\Update-Project.ps1 -CheckOnly
```

To run an update immediately:

```powershell
pwsh -File .\scripts\Update-Project.ps1
```

To disable automatic updates:

```powershell
Disable-ScheduledTask -TaskName BenosMediaServer-AutomaticUpdates
```
