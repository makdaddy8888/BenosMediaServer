# BenosMediaServer

A LAN-only home media server for Windows 11, with a dedicated Samsung TV experience, media-library management, FFmpeg-based conversion, NVIDIA NVENC acceleration, and optional AI restoration.

## Project goals

- Stream media from local storage to devices on the home LAN.
- Prefer Direct Play; use Direct Stream or transcoding only when required.
- Identify movies and TV shows and maintain locally cached metadata and artwork.
- Treat home videos as a separate library, identified by file and recording date.
- Provide a polished, remote-control-friendly Samsung Smart TV interface.
- Batch-convert legacy footage with quality-focused H.265/HEVC profiles.
- Use NVIDIA GPU decoding/encoding where supported, with CPU x265 as a quality-oriented alternative.
- Keep video streams local; do not expose the media server to the public internet.

## Confirmed product decisions

- Custom build. This is not a Jellyfin deployment.
- Runtime: .NET 11 / `net11.0`.
- Windows administration: browser-based web dashboard.
- Samsung TVs: dedicated Samsung Tizen application, not simply the TV's built-in browser.
- Server installation: install and run the backend as a Windows Service, starting automatically with Windows.
- First useful slice: configure folders, scan with FFprobe, expose a read-only library API, then browser Direct Play.

The web dashboard and Samsung TV application will use the same ASP.NET Core API. The TV interface will be optimised for directional remote navigation, focus states, playback controls, and the capabilities of the target TV models.

## Target televisions

| Room | Model | Year | Platform |
|---|---|---|---|
| Bedroom | QA65Q70TAWXXY | 2020 | Tizen 5.5 |
| Lounge | QA83S90FAEXXY | 2025 | Tizen 9.0 |

The 2020 bedroom TV is the compatibility floor. Details: [docs/TV-MATRIX.md](docs/TV-MATRIX.md).

## Primary development PC

- Windows 11 Pro
- Intel Core i7-8700
- MSI B360M Bazooka
- 16 GB RAM
- NVIDIA GeForce GTX 1070, 8 GB VRAM

The GTX 1070 supports H.264 and HEVC NVENC, including HEVC Main10 encoding. It does not provide AV1 hardware encoding. Actual performance and supported options must be detected at runtime rather than assumed.

## Architecture

| Area | Direction |
|---|---|
| Windows host / service | .NET 11 |
| Windows administration | Browser-based React / TypeScript dashboard |
| Server API | ASP.NET Core |
| TV client | Dedicated Samsung Tizen application, designed for remote navigation |
| Web dashboard | React / TypeScript |
| Media inspection | FFprobe |
| Media processing | FFmpeg as a child process |
| GPU acceleration | NVDEC / NVENC when available |
| Archival software encoding | x265 |
| Metadata | TMDB, subject to API key and terms |
| Artwork enrichment | Fanart.tv, subject to API key and terms |
| Initial database | SQLite |
| Automated tests | .NET test projects plus client tests |

Validate playback on both target TVs before locking Tizen player behaviour.

## LAN-only security requirements

- Bind listening services to localhost in development and to the selected private LAN interface in production where practical.
- Ship Windows Firewall guidance/rules limited to the user's private network.
- Do not configure router port forwarding, UPnP, public relays, or remote access.
- Require local authentication for household profiles and administrative functions.
- Store API keys outside source control.
- Cache metadata and artwork locally.
- Clearly distinguish metadata-provider internet requests from local media streaming.

## Development principles

1. Preserve original media; conversions write to a separate destination by default.
2. Never overwrite user-selected artwork automatically.
3. Probe source files before choosing conversion settings.
4. Keep Direct Play as the preferred streaming path.
5. Make transcoding and restoration jobs resumable, observable, and cancellable.
6. Compare representative samples before selecting final quality defaults.
7. Do not claim AI upscaling recreates genuine source detail.
8. Treat device codec support as model-specific.

## Documentation

- [REVIEW.md](REVIEW.md)
- [PREMORTEM.md](PREMORTEM.md)
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- [docs/PLAYBACK.md](docs/PLAYBACK.md)
- [docs/TV-MATRIX.md](docs/TV-MATRIX.md)
- [docs/WINDOWS-SERVICE.md](docs/WINDOWS-SERVICE.md)
- [docs/BACKUP.md](docs/BACKUP.md)

## Planned milestones

1. Repository foundation and architecture decisions.
2. Windows host, configuration, logging, and LAN binding.
3. Media-folder scanning and FFprobe inventory.
4. Library database and metadata/artwork matching.
5. Direct Play streaming and browser client.
6. Samsung Tizen client and physical-TV compatibility testing.
7. FFmpeg job queue and runtime NVENC detection.
8. Quality-controlled batch conversion and CPU x265 option.
9. Optional restoration/upscaling pipeline.
10. Packaging, installation, backup, and operational documentation.

Milestones 2 and 3 are the current implementation slice. Tizen, conversion, and AI stay later.

## Current status

The server can scan libraries, match movie and TV metadata, cache artwork, and serve a local dashboard. Tizen, conversion, and AI stay later.

Open a video in the dashboard to see its information. **Edit metadata** lets you change its title, date, description, and other details, upload an image or capture a video frame, and tag people and pets. These edits are stored separately in the database and survive library updates. The original video files are unchanged.

When viewing a movie in the dashboard, select **Update cover and details**, then choose the matching movie to download its cover, description, genres, director, cast, and other credits. This uses TMDB when an API key is configured and Wikipedia and Wikidata otherwise. Existing manual descriptions, genres, and custom covers are preserved unless you choose to replace them.

After choosing an online movie through **Update cover and details**, select **Rename file to match title** to preview and confirm renaming the video and its matching subtitle and artwork files on disk. **Undo rename** restores the previous filenames.

Move the pointer to an edge or corner of the video player until the resize cursor appears, then drag to resize the video. Drag beyond the edge of the browser to open the video in a separate window.

Use **Rewind 10s** and **Forward 10s** below the video, or press the left and right arrow keys, to move backward or forward by 10 seconds.

Select **Pop out** below the video player to watch in a separate, movable window while browsing the library. Resize that window by dragging its edges or select **Fill screen**. The separate window remembers its size. Close that window or select **Return to dashboard** to bring the video back.

The player saves your playback position every few seconds and when you pause or close a video. **Last played**, at the top of the library, lists unfinished videos with the most recent first. Select **Continue** to resume watching, **Start over** in the player to begin again, or **Remove** to clear a video's saved position. Finished videos are removed from this list.

Select **Subtitles** below any video to show English subtitles and change their font, size, and colour. The player reads embedded subtitles and matching subtitle files. When a movie or series episode has no English subtitles, enabling subtitles searches online and saves the result in the server's data directory. Home videos are excluded from online searches, and you can load a local subtitle file for any video.

The date field accepts a year, a month and year, a full date, or a date and time. Numeric dates are interpreted as day/month/year. The database stores the text exactly as entered, together with the start and end of the corresponding period, its precision, and any explicit time zone offset. Times without an offset remain local wall-clock times. Unrecognized text is retained and sorted after dated videos. Use **Sort** to view videos from oldest to newest or newest to oldest.

**Edit metadata** also includes a searchable **Location** field for where the video was recorded. The server reads embedded location information when available, and manual edits take priority. The preview screen separately shows the **File location** on disk.

The sidebar's **People & pets** section lists everyone you have added and shows the videos tagged with each person or pet.

No media files are uploaded to this repository. No credentials, API keys, or personal media should be committed.

### Run the server and dashboard

```powershell
dotnet run --project src/BenosMediaServer.Server
dotnet run --project src/BenosMediaServer.Tray
```

The development server binds to `http://127.0.0.1:8741`. The tray app starts the server if needed, opens the dashboard, and can update libraries. Copy [config.example.json](config.example.json) to `src/BenosMediaServer.Server/appsettings.Development.local.json` and replace the sample library paths. That local file is gitignored. Do not commit real media paths if you want them private.

Add a TMDB API key to `Server:TmdbApiKey` in the local config for preferred movie metadata. Without a key, movies use Wikipedia and TV episodes use TVMaze. Home videos stay local and are not sent to metadata providers.

FFprobe is resolved from `Server:FfprobePath`, then PATH, then the Gyan FFmpeg winget install on this PC. A Windows Service still needs an explicit executable path.

### Watch in a TV browser

A separate read-only gateway can serve the library to a TV without restarting the main server:

```powershell
python scripts/tv_gateway.py --bind <PC LAN address> --tv <TV LAN address> --port 8746
```

Open `http://<PC LAN address>:8746` in the TV browser. The gateway accepts connections only from the specified TV and this PC, and requires the PIN stored in `src/BenosMediaServer.Server/data/tv-gateway/pin.txt`. It provides browsing and playback for all libraries, including home videos. Editing, deletion, torrents, and updates remain available only through the local dashboard. The gateway process ID is stored in `src/BenosMediaServer.Server/data/tv-gateway/gateway.pid`.

```powershell
dotnet test
```

A project license has not been chosen yet. See [LICENSE.md](LICENSE.md).

## Initial deployment shape

The first production deployment should remain simple: one Windows Service hosting the ASP.NET Core API and modular background workers, a local SQLite database, and static web-dashboard assets served locally. The Tizen application is installed separately on the target Samsung TVs. Node.js is a frontend build-time dependency, not a permanent production server. Python is reserved for optional AI processing workers.
