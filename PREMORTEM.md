# BenosMediaServer - Project Premortem

## Purpose

This document is a review checklist for identifying how BenosMediaServer could fail before major implementation work begins. Contributors are invited to challenge the architecture, identify hidden assumptions, and propose practical mitigations.

This is a planning document, not a claim that the risks listed below have already occurred.

## Product constraints

- The server is hosted on Windows 11 and installed as a Windows Service.
- Administration is through a browser-based web dashboard.
- Samsung televisions use a dedicated Samsung Tizen application.
- The TV application and web dashboard use the same ASP.NET Core API.
- Media playback remains on the private home LAN. No public exposure, router port forwarding, UPnP mapping, public relay, or cloud playback path is planned.
- Internet access may be used for metadata and artwork lookups.
- Original media must remain untouched by default.
- Hardware capabilities must be detected at runtime; the application must not be tied to one GPU or PC.

## Proposed technology direction

- C# / .NET 11 and ASP.NET Core for the Windows host, API, and background workers.
- React / TypeScript for the browser dashboard.
- A dedicated JavaScript / TypeScript Samsung Tizen client, with compatibility verified against the actual target TV models.
- SQLite initially, accessed through Microsoft.Data.Sqlite.
- FFmpeg / FFprobe for media inspection, remuxing, transcoding, and conversion.
- NVIDIA NVDEC / NVENC when available, with CPU encoding fallbacks.
- Python as an optional, separately managed worker for AI restoration and computer-vision workloads.
- Node.js for frontend development and build tooling, not as a permanent production server.

These are proposed choices and should be challenged where there is a demonstrably better fit.

## Premortem scenario

Imagine that six to twelve months after starting development, the project is unreliable, difficult to install, cannot play media consistently on the target TVs, or has become too complicated to maintain.

For each risk below, reviewers should describe:
1. How the failure could happen.
2. How likely and damaging it would be.
3. How we could detect it early.
4. What design or test would reduce the risk.
5. Whether the architecture should change before implementation.

## Risks to review

### 1. Samsung Tizen compatibility

- Target models are now known: bedroom QA65Q70TAWXXY (2020, Tizen 5.5) and lounge QA83S90FAEXXY (2025, Tizen 9.0).
- Tizen web engines and media capabilities vary by TV generation. The 2020 set is the compatibility floor.
- Codec, container, subtitle, audio, DRM, and playback API support may differ.
- A modern browser-based UI may perform poorly on older TVs.
- App signing, developer mode, distribution, and Samsung certification may add friction.

**Mitigations to assess:** collect exact model codes and years; build a small Tizen playback spike early; maintain a device capability matrix; use remote-friendly focus navigation; test real hardware before committing to player abstractions.

### 2. Direct Play and transcoding reliability

- Container and codec support varies between client devices.
- Subtitle formats may force video transcoding.
- Audio codecs may be unsupported even when video is compatible.
- Seeking, resume, range requests, and concurrent playback may expose server bugs.
- A GTX 1070 may not support every modern codec or AI workload.

**Mitigations to assess:** probe every media file; implement Direct Play first, remuxing second, and full transcoding only when needed; build a compatibility decision engine; test representative media samples and multiple simultaneous clients.

### 3. GPU and hardware diversity

- Users may have NVIDIA, AMD, Intel, or no supported discrete GPU.
- Driver versions and FFmpeg builds expose different capabilities.
- NVENC session limits, VRAM pressure, and concurrent jobs may affect performance.
- AI models may require more VRAM or RAM than available.

**Mitigations to assess:** runtime hardware and encoder detection; CPU fallback; configurable job concurrency; separate playback and batch-job priorities; publish tested hardware profiles; never assume a specific GPU.

### 4. Windows Service and file-system behaviour

- A Windows Service runs under a service identity that may not see mapped network drives or user profile paths.
- Drive letters, removable disks, permissions, sleep/resume, and drive disconnection can interrupt scanning and playback.
- Installation and upgrades may leave stale processes or configuration behind.

**Mitigations to assess:** support explicit local paths and UNC paths; document service account permissions; avoid relying on interactive-user mapped drives; handle unavailable paths gracefully; test service restart, upgrade, and recovery.

### 5. LAN-only security and privacy

- A service bound to all network interfaces may unintentionally listen beyond the intended LAN.
- Firewall rules can be broader than intended.
- Metadata API keys or household credentials could leak into logs or source control.
- Untrusted clients on the LAN may attempt unauthorised access.

**Mitigations to assess:** explicit bind-address configuration; private-network firewall rules; authentication and authorisation; secret storage outside the repository; safe logging; no public ingress features by default; security tests.

### 6. Media library and metadata matching

- Automatic matching can select the wrong film, episode, person, or artwork.
- Large libraries can make rescans slow.
- Provider rate limits, API changes, and unavailable internet can interrupt metadata retrieval.
- User corrections may be overwritten by later scans.

**Mitigations to assess:** confidence scores and manual matching; local metadata cache; incremental scans; rate limiting and retry policies; preserve user overrides; clear separation between file identity and metadata identity.

### 7. Database and library growth

- SQLite may eventually face write contention from scans, playback history, and job updates.
- Poor schema choices may make migration difficult.
- Database corruption or disk failure could lose watch history and user edits.

**Mitigations to assess:** use migrations from the beginning; keep transactions short; back up the database; define recovery procedures; load-test realistic library sizes; retain a path to a server database only if evidence requires it.

### 8. AI restoration scope and quality

- AI restoration may be slow on the target GPU.
- AI models may introduce artefacts or invent apparent detail.
- Model downloads, licences, and dependencies may complicate installation.
- Restoration jobs may compete with live playback.

**Mitigations to assess:** make AI optional; preserve source files; offer before/after previews; use sample-based quality evaluation; document model licences; make restoration jobs cancellable and lower priority than playback.

### 9. Deployment and maintenance complexity

- A mixed .NET, React, Tizen, FFmpeg, and optional Python stack can become difficult to package.
- Node.js or Python may accidentally become runtime requirements on the production server.
- Updates may break configuration or database compatibility.

**Mitigations to assess:** one documented build pipeline; pin and record tool versions; package frontend assets; keep Python worker optional; version configuration and database migrations; test clean installation and upgrades on a second PC.

### 10. Scope and delivery risk

- Attempting the full Netflix-style TV experience, metadata automation, AI restoration, and conversion engine at once could delay a working product.
- UI polish may hide missing playback fundamentals.
- Testing only on the developer's own media and PC may miss common cases.

**Mitigations to assess:** deliver in vertical slices; prioritise scan -> browse -> play; add conversion after reliable playback; add AI last; maintain a representative test-media set and a second-PC test plan.

## Hardware profile template

Contributors may optionally add a hardware profile for compatibility testing. Do not include serial numbers, usernames, private network addresses, or other personal identifiers.

- PC profile name: primary-dev
- Windows edition and version: Windows 11 Pro, 10.0.26300
- CPU: Intel Core i7-8700
- Motherboard: MSI B360M Bazooka
- RAM capacity: 16 GB
- GPU: NVIDIA GeForce GTX 1070
- GPU VRAM: 8 GB
- GPU driver version: 581.57
- Available storage types: local NTFS
- FFmpeg version/build: Gyan.FFmpeg 9.1 full build
- Intended role: development, playback test, conversion test
- Notes: Pascal NVENC, no AV1 encode, no HEVC B-frames.

A second contributor may optionally provide their own profile and test the same build on their hardware. The application itself should remain hardware-independent.

## Review outcome template

For each finding, record:

| Field | Details |
|---|---|
| Risk | Short description |
| Severity | Critical / High / Medium / Low |
| Likelihood | High / Medium / Low |
| Evidence | Reproduction, documentation, or reasoning |
| Proposed mitigation | Concrete action |
| Decision | Accept / Mitigate / Investigate / Defer |
| Owner | Contributor or maintainer |
| Status | Open / In progress / Resolved |

## Exit criteria before substantial implementation

- [x] Exact Samsung TV model codes and years collected.
- [ ] Tizen playback feasibility tested on at least one target TV.
- [x] Windows Service file and drive permissions understood.
- [x] LAN binding and firewall approach reviewed.
- [ ] Runtime GPU detection and CPU fallback strategy agreed.
- [x] Direct Play / remux / transcode decision approach documented.
- [x] Backup, migration, and recovery approach defined.
- [x] Premortem findings triaged and high-severity items addressed.

## Current status

Review findings are recorded in [REVIEW.md](REVIEW.md). TV playback on real hardware is still untested.
