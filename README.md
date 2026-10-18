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
| `src/DualDisplay.Core` | Receiver model, SSDP (DLNA) and mDNS (Google Cast, AirPlay) discovery, two-receiver selection, `MirrorSession` fan-out pipeline | `net8.0` |
| `src/DualDisplay.Capture` | DXGI Desktop Duplication screen capture (Vortice) | `net8.0-windows` |
| `src/DualDisplay.App` | WPF window: lists TVs, pick two, Start/Stop, live frame counts | `net8.0-windows` |
| `tests/DualDisplay.Core.Tests` | xUnit tests for discovery parsing, selection and fan-out | `net8.0` |

## Build and run (Windows 10 1809+ / 11)

```powershell
dotnet build DualDisplay.sln
dotnet test
dotnet run --project src/DualDisplay.App
```

Requires the .NET 8 SDK. The PC and TVs must be on the same network; allow the app through Windows Firewall on first run so discovery replies get in.

## Status

- Working: discovery, receiver picker, capture loop, fan-out pipeline (tested with fakes).
- Placeholders: `PlaceholderEncoder` (no real H.264 yet) and `CountingSink` (counts packets, sends nothing).
- Next: hardware H.264 encoder (Media Foundation), then `DlnaSink` (MPEG-TS over HTTP + AVTransport), then `CastSink`.

Research notes on protocols, libraries and risks: see `docs/research.md`.
