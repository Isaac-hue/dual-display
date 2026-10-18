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
4. Click **Connect** next to up to two screens. The preview shows what they display. Screens are found continuously, so a TV switched on later appears on its own within a few seconds. Dual Display also remembers the screens you last connected to and reconnects them automatically when they come back.
5. To send this PC's sound along with the picture, turn on **Send this PC's sound** under Audio. It applies to smart TVs and Chromecasts; browser viewers stay video-only for now. You can turn it on or off while mirroring (the TVs reconnect to pick up the change).

Closing the window keeps Dual Display running in the notification area. Use the icon there to reopen or quit.

| Receiver | How it connects | Delay |
|---|---|---|
| Browser (Safari, Chrome, Edge, Firefox, many TV browsers) | WebSocket stream played with Media Source Extensions | well under a second |
| DLNA smart TV | MPEG-TS over HTTP, started with UPnP AVTransport | 2 to 10 seconds (TVs buffer) |
| Chromecast / Google TV | Google's Default Media Receiver plays a live HLS stream from the PC | 3 to 6 seconds |

## How it works

```
Desktop Duplication ──► one H.264 encode ──┬──► browser viewer (fragmented MP4 over WebSocket)
   (any monitor, 30 fps)   (ffmpeg: NVIDIA,   ├──► DLNA TV (MPEG-TS: H.264 + AAC over HTTP)
                            Intel, AMD or      └──► Chromecast (live HLS: H.264 + AAC, Cast V2 control)
                            Media Foundation)
System audio (WASAPI loopback) ──► one AAC encode ──┘  (muxed into the TV streams)
```

The screen is captured and encoded once and shared by every receiver. Each receiver has its own queue, so a slow one drops frames and resumes at the next keyframe without holding back the other.

When **Send this PC's sound** is on, the system audio is captured with WASAPI loopback, encoded once to AAC, and muxed into the same MPEG-TS the TVs already receive (its own PID alongside the video). Loopback delivers nothing while the PC is silent, so a pacing thread fills those gaps with silence, keeping the audio timeline on the wall clock so it stays lined up with the picture. The video carries the stream clock (PCR) and both tracks share it. Lip-sync on a given TV still depends on how that TV buffers, so confirm it on your own screens.

Both screens are driven from that one encode and start at the same keyframe, so they stay in step at the source. Any visible difference between the two comes from the receivers themselves: a DLNA or Chromecast TV buffers a few seconds before it shows anything, and two TVs of the same make and model buffer by about the same amount. Mixing a fast receiver (the browser page, well under a second) with a buffering TV will show them a few seconds apart.

| Project | What it is |
|---|---|
| `src/DualDisplay.App` | WPF app: AirParrot-style window, tray icon, live preview |
| `src/DualDisplay.Core` | `MirrorEngine` fan-out, ffmpeg video + AAC audio encoders, MPEG-TS muxer (H.264 + AAC), DLNA sender, Cast sender (Cast V2 channel, HLS server), browser receiver (HTTP + WebSocket server, fMP4 muxer, viewer page) |
| `src/DualDisplay.Capture` | DXGI Desktop Duplication capture, monitor list, WASAPI loopback system-audio capture |
| `tests/DualDisplay.Core.Tests` | xUnit tests, including end-to-end DLNA, Cast (against a fake Chromecast) and browser streams checked with ffprobe |
| `installer/` | Inno Setup script; CI builds `DualDisplay-Setup.exe` |

## Build from source

```powershell
dotnet build DualDisplay.sln
dotnet test
dotnet run --project src/DualDisplay.App
```

Needs the .NET 8 SDK. When running from source, put `ffmpeg.exe` on PATH (`winget install Gyan.FFmpeg`).

## Not done yet

- **Extend mode** (using a TV as an extra screen rather than a copy). This needs a virtual display driver.
- **Audio to browser viewers.** The sound reaches smart TVs and Chromecasts; the browser receiver is still video-only.
- **AirPlay.** In progress. AirPlay screen mirroring encrypts the stream key with Apple's FairPlay. No open-source project implements the sending side, and doing it means reverse-engineering Apple's protection. That carries legal risk (anti-circumvention law such as the DMCA) and can break with any Apple update. Until then, Macs and iPhones work through the browser receiver.
- **Low-delay Chromecast.** Chromecasts currently play a live HLS stream, which adds a few seconds of delay. Cast's own screen-mirroring protocol (Google's Open Screen library) would cut that to under a second.

Research notes on protocols and libraries: [docs/research.md](docs/research.md).
