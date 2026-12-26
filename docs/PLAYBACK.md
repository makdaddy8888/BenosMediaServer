# Playback decisions

Direct Play is preferred. Conversion is a fallback.

## Decision order

1. Probe the file with FFprobe.
2. If the client can decode the container, video, audio, and selected subtitles, Direct Play the original file with HTTP range requests.
3. If only the container is incompatible, remux without re-encoding video.
4. If only audio is incompatible, copy video and convert audio.
5. Transcode video only when the client cannot decode it, or when image subtitles must be burned in.

## Target Samsung rules

These rules follow the intersection of the 2020 Q70T and 2025 S90F:

- Prefer H.264 or HEVC in MP4, MKV, or TS.
- Prefer AAC, AC-3, or E-AC-3 / DD+.
- DTS and TrueHD are not Direct Play audio on these TVs.
- Dolby Vision is not used. HDR10 or HDR10+ is the HDR path.
- Prefer SRT or WebVTT subtitles. PGS or VobSub may require burn-in.
- Interlaced camcorder footage should be played from a progressive archive copy, or deinterlaced before TV playback.
- Treat TV Ethernet as typically 100 Mbps. High-bitrate 4K remuxes need a real-file test.

## Browser playback

When the dashboard opens an MTS, M2TS, or TS file, the server prepares a cached MP4 in the data directory's `playback-cache` folder. Compatible H.264 video is copied, and incompatible audio is converted to AAC. Other video codecs are transcoded to H.264. The cache is limited to approximately 5 GB, removing the least recently used files first. The original `/stream` endpoint continues to serve the original file.

The first playback client is a desktop browser on the LAN. Browser support is not assumed to match the televisions. The later Tizen app uses AVPlay and the TV capability matrix.

## Safety

Playback and scanning never modify original media. Any remux, audio conversion, or transcode writes to a cache or separate destination.
