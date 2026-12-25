# BenosMediaServer

A LAN-only home media server for Windows 11, with a dedicated Samsung TV experience, media-library management, FFmpeg-based conversion, NVIDIA NVENC acceleration, and optional AI restoration.

## Project goals

- Stream media from local storage to devices on the home LAN.
- Prefer Direct Play; use Direct Stream or transcoding only when required.
- Identify movies and TV shows and maintain locally cached metadata and artwork.
- Provide a polished, remote-control-friendly Samsung Smart TV interface.
- Batch-convert legacy footage with quality-focused H.265/HEVC profiles.
- Use NVIDIA GPU decoding/encoding where supported, with CPU x265 as a quality-oriented alternative.
- Keep video streams local; do not expose the media server to the public internet.

## Initial hardware target

- Windows 11
- NVIDIA GeForce GTX 1070 (8 GB VRAM, to be confirmed)
- 16 GB system RAM
- Intel platform / MSI B360M Bazooka (CPU model to be confirmed)

The GTX 1070 supports H.264 and HEVC NVENC, including HEVC Main10 encoding. It does not provide AV1 hardware encoding. Actual performance and supported options must be detected at runtime rather than assumed.

## Proposed architecture

| Area | Initial direction |
|---|---|
| Windows host / service | .NET (current supported LTS) |
| Windows administration | Browser-based React / TypeScript dashboard |
| Server API | ASP.NET Core |
| TV client | Dedicated Samsung Tizen application, designed for remote navigation |
| Web dashboard | React / TypeScript |
| Media inspection | FFprobe |
| Media processing | FFmpeg |
| GPU acceleration | NVDEC / NVENC when available |
| Archival software encoding | x265 |
| Metadata | TMDB, subject to API key and terms |
| Artwork enrichment | Fanart.tv, subject to API key and terms |
| Initial database | SQLite |
| Automated tests | .NET test projects plus client tests |

These are proposed choices, not yet implemented dependencies. Validate Samsung model/year codec support and Tizen APIs before locking playback design.

## LAN-only security requirements

- Bind listening services to the selected private LAN interface where practical.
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

## Planned milestones

1. Repository foundation and architecture decisions.
2. Windows host, configuration, logging, and LAN binding.
3. Media-folder scanning and FFprobe inventory.
4. Library database and metadata/artwork matching.
5. Direct Play streaming and browser client.
6. Samsung Tizen client and physical-TV compatibility testing.
7. FFmpeg job queue and GTX 1070 NVENC detection.
8. Quality-controlled batch conversion and CPU x265 option.
9. Optional restoration/upscaling pipeline.
10. Packaging, installation, backup, and operational documentation.

## Current status

Planning / foundation. No media files are uploaded to this repository. No credentials, API keys, or personal media should be committed.


## Confirmed product decisions

- **Windows administration:** browser-based web dashboard.
- **Samsung TVs:** dedicated Samsung Tizen application, not simply the TV's built-in browser.
- **Server installation:** install and run the backend as a Windows Service, starting automatically with Windows.
- **TV compatibility:** exact Samsung TV model numbers have not yet been supplied. Record model numbers and years before finalising Tizen SDK targets, playback formats, or device-specific workarounds.

The web dashboard and Samsung TV application will use the same ASP.NET Core API. The TV interface will be optimised for directional remote navigation, focus states, playback controls, and the capabilities of the target TV models.

## Initial deployment shape

The first production deployment should remain simple: one Windows Service hosting the ASP.NET Core API and modular background workers, a local SQLite database, and static web-dashboard assets served locally. The Tizen application is installed separately on supported Samsung TVs. Node.js is a frontend build-time dependency, not a permanent production server. Python is reserved for optional AI processing workers.
