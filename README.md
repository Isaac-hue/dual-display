# Dual Display

A Windows app that mirrors your screen to **two smart TVs at the same time**, in the spirit of AirParrot 3.

## How it works

```
Desktop Duplication capture ──► one H.264 encode ──┬──► sink for TV 1 (DLNA / Google Cast / AirPlay)
        (GPU texture)             (hardware)       └──► sink for TV 2
```

The screen is captured and encoded once. Each TV gets its own queue, so a slow TV drops frames (and asks for a keyframe) without holding back the other.

## Projects

| Project | What it is | Target |
|---|---|---|
| `src/DualDisplay.Core` | Receiver model, SSDP (DLNA) and mDNS (Google Cast, AirPlay) discovery, two-receiver selection, `MirrorSession` fan-out pipeline, ffmpeg H.264 encoder, DLNA sender (MPEG-TS muxer, HTTP stream server, AVTransport control) | `net8.0` |
| `src/DualDisplay.Capture` | DXGI Desktop Duplication screen capture at a steady 30 fps (Vortice) | `net8.0-windows` |
| `src/DualDisplay.App` | WPF window: lists TVs, pick two, Start/Stop, live frame counts | `net8.0-windows` |
| `tests/DualDisplay.Core.Tests` | xUnit tests for discovery parsing, selection and fan-out | `net8.0` |

## Build and run (Windows 10 1809+ / 11)

```powershell
dotnet build DualDisplay.sln
dotnet test
dotnet run --project src/DualDisplay.App
```

Requires the .NET 8 SDK and **ffmpeg** (`winget install Gyan.FFmpeg`, or put `ffmpeg.exe` next to the app). The app picks the fastest H.264 encoder that works on your PC: NVIDIA NVENC, Intel Quick Sync, AMD AMF, Media Foundation, or libx264 as a fallback.

The PC and TVs must be on the same network. Allow the app through Windows Firewall on first run: TVs connect back to the PC to pull the stream.

## Status

- **DLNA TVs (most Samsung, LG, Sony):** implemented. Expect a few seconds of delay; TVs buffer DLNA streams.
- **Google Cast and AirPlay:** discovered and selectable, but not sent to yet (`CountingSink` placeholder).
- Tests cover discovery parsing, the fan-out pipeline, the encoder, and a full DLNA run against a simulated TV whose received stream is checked with ffprobe. Tests needing ffmpeg are skipped when it isn't installed.
- Not yet verified on real Windows hardware or a real TV.

Next: test against real TVs, recover capture after resolution changes, then a Google Cast sender.

Research notes on protocols, libraries and risks: see `docs/research.md`.
