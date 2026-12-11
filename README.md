# Dual Display

A Windows app that mirrors your screen to **two screens at the same time**: smart TVs, Chromecasts and Google TVs, Macs, phones and anything else with a modern web browser. It is modeled on AirParrot 3.

## Install

Download **DualDisplay-Setup.exe** from the [preview release](../../releases/tag/preview) and double-click it. The installer puts Dual Display in Program Files with a Start Menu shortcut. It includes everything the app needs (the .NET runtime and ffmpeg) and allows the app through Windows Firewall for your local network only.

The installer isn't code-signed yet, so Windows may show "Windows protected your PC". Click **More info**, then **Run anyway**.

## Use it

1. Open **Dual Display**. The window lists the screens it can mirror to.
2. **Smart TVs (DLNA)**: most Samsung, LG and Sony TVs on the same network show up on their own.
   **Chromecast and Google TV**: Chromecasts and TVs with Google TV or Android TV built in show up on their own too.
3. **A Mac, another PC, a phone, or a TV with a web browser**: open the address shown under "Add a Mac, TV or phone" (for example `http://192.168.0.12:7210`) in its browser. You can also scan the QR code. It then appears in the list. Click anywhere on that page to make it full screen.
4. Choose **Mirror** (a copy of your screen — or a single app window under **What to share**) or **Extend** (a separate desktop on the TVs, using a second monitor or the optional virtual screen bundled in the installer), then click **Connect** next to up to two screens. Screens are found continuously, and Dual Display remembers the screens you last connected to so you can reconnect them in one click with **Start service** (or automatically as they appear).
5. During a live session, use **Freeze** to hold the current frame while working on the PC, **Black screen** (with an optional centred logo) to blank the TVs cleanly without disconnecting, and **Lock mode** to keep the PC and display awake.
6. To send this PC's sound along with the picture, turn on **Send this PC's sound** under Audio. It works with smart TVs, Chromecasts, and browser viewers (on a browser viewer, tap the page once to unmute). You can toggle sound, quality, or source live while mirroring.

Closing the window stops mirroring cleanly and quits Dual Display. While running, the notification-area icon provides shortcuts to bring the window forward, stop mirroring, open the diagnostic logs folder, or quit.

| Receiver | How it connects | Delay |
|---|---|---|
| Browser (Safari, Chrome, Edge, Firefox, iPad/iPhone, many TV browsers) | WebSocket stream (video + AAC audio) played with Media Source Extensions | well under a second |
| DLNA smart TV | MPEG-TS over HTTP, started with UPnP AVTransport | 2 to 10 seconds (TVs buffer) |
| Chromecast / Google TV | Google's Default Media Receiver plays a live HLS stream from the PC | 1 to 4 seconds |

## How it works

```
Desktop Duplication / WGC ──► one H.264 encode ──┬──► browser viewer (fragmented MP4 over WebSocket)
  (display or window,         (ffmpeg: NVIDIA,   ├──► DLNA TV (MPEG-TS: H.264 + AAC over HTTP)
   60 fps HW / 30 fps SW)      Intel, AMD, MF    └──► Chromecast (live HLS: H.264 + AAC, Cast V2 control)
                               or libx264)
System audio (WASAPI loopback) ──► one AAC encode ──┘  (shared across browser, DLNA and Cast)
```

The screen (or selected window) is captured and encoded once and shared by every receiver. Hardware encoders (NVIDIA NVENC, Intel Quick Sync, AMD AMF) run at 60 fps; Media Foundation and software fallback run at 30 fps. Each receiver has its own queue, so a slow one drops frames and resumes at the next keyframe without holding back the other.

When **Send this PC's sound** is on, the system audio is captured with WASAPI loopback, encoded once to AAC, and sent alongside the video to DLNA TVs, Chromecasts, and browser viewers on a shared media timeline. Loopback delivers nothing while the PC is silent (and Freeze/Black modes mute room sound), so a pacing thread fills silent intervals with zeroed PCM to keep the audio timeline aligned with the wall clock and prevent receiver buffers from stalling.

Both screens are driven from that one encode and start at the same keyframe, so they stay in step at the source. Any visible difference between the two comes from the receivers themselves: a DLNA or Chromecast TV buffers before it shows anything, and two TVs of the same make and model buffer by about the same amount. Mixing a fast receiver (the browser page, well under a second) with a buffering TV will show them a couple of seconds apart.

| Project | What it is |
|---|---|
| `src/DualDisplay.App` | WPF app: AirParrot-style window, live controls (Freeze, Black/logo, Lock mode), persisted settings, tray icon, live preview |
| `src/DualDisplay.Core` | `MirrorEngine` fan-out, ffmpeg video + AAC audio encoders, MPEG-TS muxer (H.264 + AAC), DLNA sender, Cast sender (Cast V2 channel, HLS server), browser receiver (HTTP + WebSocket server, fMP4 muxer, viewer page), rolling `DiagnosticLog` |
| `src/DualDisplay.Capture` | DXGI Desktop Duplication display capture, `Windows.Graphics.Capture` single-window capture, WASAPI loopback system-audio capture |
| `tests/DualDisplay.Core.Tests` | xUnit tests, including end-to-end DLNA, Cast (against a fake Chromecast) and browser streams checked with ffprobe |
| `installer/` | Inno Setup script + optional signed Virtual Display Driver for Extend mode; CI builds `DualDisplay-Setup.exe` |

## Build from source

```powershell
dotnet build DualDisplay.sln
dotnet test
dotnet run --project src/DualDisplay.App
```

Needs the .NET 8 SDK. When running from source, put `ffmpeg.exe` (and `ffprobe.exe` for tests) on PATH (`winget install Gyan.FFmpeg`).

## Not done yet

- **AirPlay.** AirPlay screen mirroring encrypts the stream key with Apple's FairPlay. No open-source project implements the sending side, and doing it means reverse-engineering Apple's protection. That carries legal risk (anti-circumvention law such as the DMCA) and can break with any Apple update. Until then, Macs, iPads and iPhones work through the browser receiver (with video and sound).
- **Sub-second Chromecast mirroring.** Chromecasts currently play a live HLS stream, which adds 1 to 4 seconds of delay. Cast's own RTP screen-mirroring protocol (Google's Open Screen library) would cut that to under a second.

Research notes on protocols and libraries: [docs/research.md](docs/research.md).
