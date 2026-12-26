# Architecture

BenosMediaServer is a custom LAN-only media server for one Windows PC and the household Samsung televisions.

## Runtime

- .NET 11 (`net11.0`)
- ASP.NET Core hosted as a Windows Service in production
- SQLite for the library database
- React / TypeScript dashboard, built ahead of time and served as static files
- Samsung Tizen client using the same HTTP API
- FFmpeg and FFprobe invoked as child processes
- Python only if optional AI restoration is added later

## First slices

1. Host, configuration, logging, LAN bind address
2. Folder scan and FFprobe inventory
3. Read-only library API
4. Dashboard, library update, metadata, and artwork
5. Browser Direct Play
6. Tizen AVPlay spike on both target TVs
7. Conversion job queue
8. Optional AI restoration

## Libraries

- Movies
- TV
- Home videos

Home videos are identified by file path, filename, and recording date. They are not forced through movie metadata matching.

## Process layout

```text
Media disks -> scanner / FFprobe -> SQLite -> ASP.NET Core API
                                              |-> React dashboard
                                              |-> browser playback
                                              |-> Tizen app later
                         FFmpeg jobs later ---/
```

Original files are never overwritten by scanning or conversion.
