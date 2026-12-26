# BenosMediaServer review

Review date: 25 December 2026.

This document records the planning review of the foundation docs. It is not a claim that the product is implemented.

## Locked decisions

- Custom BenosMediaServer. Jellyfin is not the product.
- Runtime: .NET 11 / `net11.0`.
- Stack: ASP.NET Core Windows Service, React dashboard, SQLite, FFmpeg/FFprobe as separate processes.
- First useful slice: scan folders, inventory with FFprobe, browse later, Direct Play in a browser before Tizen, conversion, or AI.

## Primary PC profile

- Windows 11 Pro, build 10.0.26300
- Intel Core i7-8700, 6 cores / 12 threads
- MSI B360M Bazooka
- 16 GB RAM
- NVIDIA GeForce GTX 1070, 8192 MiB
- NVIDIA driver 581.57, compute capability 6.1
- Storage: local NTFS volumes, including a large media-capable disk
- Pascal NVENC: H.264 and HEVC, including HEVC Main10. No AV1 encode. No HEVC B-frames.
- GeForce NVENC sessions are driver-limited and shared between playback transcodes and batch jobs.

Do not record serial numbers, usernames, private IP addresses, or media paths in this repository.

## Target televisions

Compatibility follows the older set.

| Room | Model | Year | Developer group | Platform |
|---|---|---|---|---|
| Bedroom | QA65Q70TAWXXY | 2020 | 20TV_PREMIUM | Tizen 5.5 |
| Lounge | QA83S90FAEXXY | 2025 | 25TV_PREMIUM3 | Tizen 9.0 |

See [docs/TV-MATRIX.md](docs/TV-MATRIX.md).

## Findings

### High

1. The original ten milestones are larger than the first useful product. Deliver scan, then browse, then play.
2. The two Samsung TVs are different platforms. Build and test against Tizen 5.5 first. Use AVPlay, not HTML5 `<video>`, for TV playback.
3. Custom build is the chosen path because this household needs home-video handling and later camcorder conversion, not only a generic movie server.
4. The library is not only movies and TV. Home videos need filename/date identity and must not be forced through TMDB matching.
5. A Windows Service will not see interactive mapped drives. Libraries must use explicit local or UNC paths.
6. Playback needs an explicit Direct Play / remux / audio-convert / transcode table. Both target TVs lack DTS and Dolby Vision.

### Medium

7. Repository foundation was incomplete: no ignore rules, license, solution, or operational docs.
8. .NET and FFmpeg were not available on the development PC at review time.
9. LAN authentication is required. Start with localhost bind, then a local admin account and TV pairing PIN.
10. TMDB use requires attribution and cache refresh within six months. API keys stay out of git.
11. Invoke FFmpeg as a child process. Do not link GPL FFmpeg into the application.
12. SQLite is appropriate, but migrations, backups, and preservation of user edits are required from the first schema.

### Later

- AI restoration stays last. 8 GB VRAM and 16 GB RAM are a poor fit for large models during playback.
- Python remains optional.
- Node.js is a dashboard build-time dependency only.

## Premortem exit criteria

- [x] Exact Samsung TV model codes and years collected.
- [ ] Tizen playback feasibility tested on at least one target TV.
- [x] Windows Service file and drive permissions understood and documented.
- [x] LAN binding and firewall approach reviewed and documented.
- [ ] Runtime GPU detection and CPU fallback strategy agreed in code.
- [x] Direct Play / remux / transcode decision approach documented.
- [x] Backup, migration, and recovery approach defined.
- [x] Premortem findings triaged.

Tizen implementation waits on a playback spike on both televisions.
