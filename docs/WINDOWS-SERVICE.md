# Windows Service and media paths

The production host runs as a Windows Service and starts with Windows.

## Path rules

- Configure library folders as explicit local paths or UNC paths.
- Do not rely on mapped drive letters from an interactive user session.
- Set `Server:FfprobePath` to the full FFprobe executable path. The service account typically does not inherit the interactive user's PATH.
- The service identity must have read access to every library folder.
- Conversion destinations and the data directory must be writable by the service identity.
- If a disk is missing, scanning should mark the library unavailable and leave existing database rows in place.

## Bind and firewall

- Default development bind address is localhost.
- Production bind address should be the selected private LAN interface.
- Do not bind public interfaces by default.
- Firewall rules, when added, should allow only the private profile and the chosen port.
- Do not add router port forwarding, UPnP, or public relay features.

## Secrets and data

- API keys and household credentials live outside source control.
- Suggested production data root: `%ProgramData%\BenosMediaServer\`
- That directory holds configuration overrides, the SQLite database, artwork cache, and logs.
- Logs must not contain API keys, tokens, or passwords.

## Backup

Back up:

- SQLite database
- configuration
- artwork cache
- user match overrides and watch history

A missing backup must not put original media at risk, because originals stay on the library disks and are not rewritten by the server.
