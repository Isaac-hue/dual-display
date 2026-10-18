# Casting one Windows screen to two smart TVs: research notes

Scope: Windows sender, smart-TV receivers, both TVs mirror the same screen. Researched 2026-10-18 from public sources. Statements marked *(inferred)* are my judgement rather than something I verified in a source.

## Summary

Capture the screen once and encode it once. Then send that one stream to each TV in whatever protocol the TV speaks. Smart TVs differ in what they accept. **DLNA** works on most Samsung, LG and Sony sets and is simple and legal, but it lags by 2 to 10 seconds. **Google Cast** works only on Google TV and Android TV sets (Sony, TCL, Hisense, some Philips). Real low-latency mirroring to those sets needs Google's Openscreen C++ library. **AirPlay 2** is built into most 2019+ Samsung, LG, Sony and Vizio TVs, but Apple does not license AirPlay senders. A sender would rely on a reverse-engineered protocol, which is a legal risk. **Miracast** is built into Windows, but Windows connects to only one Miracast TV at a time, and your app can't feed it its own stream. My recommendation for v1 is a C++ core (capture, encode, fan-out) with a C# UI. Ship DLNA and Google Cast first, offer Windows' own Miracast as an optional path for one of the two TVs, and only add AirPlay after a legal review.

## 1. Protocols reachable from Windows

| Protocol | Which smart TVs have it | What the sender needs | Limits |
|---|---|---|---|
| **DLNA / UPnP AV** | Most Samsung, LG, Sony and Panasonic sets | Find the TV with SSDP. Serve a live MPEG-TS (or HLS) stream over HTTP. Send `SetAVTransportURI` and `Play` over SOAP. | No license needed. The TV buffers the stream, so expect 2 to 10 s of lag. Codec and container support varies by model. |
| **Google Cast** | Chromecast, Google TV and Android TV sets. Not Samsung Tizen or LG webOS. | Mirroring: Cast Streaming (RTP, AES-encrypted, H.264/VP8) through [Openscreen](https://chromium.googlesource.com/openscreen/+/HEAD/cast/README.md). Simpler: start the Default Media Receiver with an HLS URL. | Openscreen is BSD-licensed C++. Its [standalone sender](https://chromium.googlesource.com/openscreen/+/HEAD/cast/docs/USING.md) is documented for Linux and macOS, so a Windows port is extra work *(inferred)*. HLS through the Default Media Receiver adds seconds of lag. A custom receiver app requires Cast developer registration. |
| **AirPlay 2 mirroring** | Apple TV, plus most 2019+ Samsung, LG, Sony and Vizio sets | H.264 over an encrypted TCP stream, with HomeKit-style pairing and FairPlay key exchange | Apple does not license third-party senders; AirParrot built its sender itself. Every open project I found is a **receiver** ([UxPlay](https://newreleases.io/project/github/FDH2/UxPlay/release/v1.66), [RPiPlay](https://github.com/fd-/rpiplay)), which documents the protocol but doesn't send. TVs may ask for a PIN. Highest legal risk. |
| **Miracast** | Many Samsung, LG and Android TVs (support varies by model) | Windows' own stack: Win+K, the `ProjectionManager` API, or `ms-settings-connectabledevices:` ([Microsoft docs](https://learn.microsoft.com/en-us/windows-hardware/design/device-experiences/wireless-projection-implementing-over-miracast)) | The OS captures and encodes, so your app can't send its own stream. One Miracast sink at a time *(inferred from Windows' single Wi-Fi Direct projection session)*. Pairing is often unreliable. |

## 2. Sender libraries

- **DLNA:** C#: [Rssdp](https://github.com/Yortw/RSSDP) for discovery, plus hand-written AVTransport SOAP (about 200 lines). Node: `dlnacasts`, `upnp-mediarenderer-client`. Rust: `rupnp`. Python: `async-upnp-client`. For the HTTP stream, mux MPEG-TS with FFmpeg's libavformat.
- **Google Cast:** C++: [Openscreen](https://chromium.googlesource.com/openscreen/+/HEAD/cast/README.md) (`cast/sender`, mirroring and remoting). C#: SharpCaster / GoogleCast NuGet packages handle control and media URLs only, not mirroring. Node: `castv2-client` (control only). Rust: the [`cast-sender`](https://rust-digger.code-maven.com/crates/cast-sender) crate (control only).
- **AirPlay:** no maintained open-source mirroring **sender** found. For protocol references, see UxPlay and RPiPlay (C, receivers) and pyatv (Python, which handles control and audio/URL playback but not screen mirroring).
- **Miracast:** WinRT `Windows.Devices.Enumeration` + `Windows.Graphics.Display` / `ProjectionManager`, callable from C# or C++/WinRT.

## 3. Capture and encode once, then fan out

- **Capture:** DXGI Desktop Duplication (`IDXGIOutputDuplication`) gives the lowest latency. It delivers GPU textures with dirty rectangles and works on Windows 8+. The alternative, `Windows.Graphics.Capture`, is simpler and can capture a single window. Its yellow border can be turned off on Windows 11 (`IsBorderRequired = false`). Either way, keep frames on the GPU.
- **Encode:** use hardware H.264 through FFmpeg's libavcodec (`h264_nvenc`, `h264_amf`, `h264_qsv`, `h264_mf`) or a Media Foundation hardware encoder (MFT) directly. Use 1080p30 at about 6 to 10 Mbps, low-latency tuning, no B-frames, and short GOPs. H.264 is the one codec all four protocols accept.
- **Fan-out:** each H.264 access unit goes into a queue for each TV. Each TV's sink then packages it in its own format: MPEG-TS over HTTP for DLNA, RTP via Openscreen for Cast, and the AirPlay framing later. If one TV asks for a new keyframe, the encoder forces one for both, which is acceptable. If the TVs need very different bitrates, run a second hardware encode session; GPUs allow several *(inferred)*.
- **Audio** (optional for v1): WASAPI loopback, encoded once to AAC. Each sink muxes it alongside the video.

## 4. Recommendation for v1

- **Stack:** a C++20 core (DXGI capture, FFmpeg/NVENC/AMF/QSV encode, Openscreen for Cast, FFmpeg muxer + small HTTP server for DLNA), with a C# / WinUI 3 (or WPF) shell for discovery UI and settings. C++ is needed because Openscreen is C++ and the hot path should stay on the GPU. Rust is viable for the core but Openscreen bindings would be manual.
- **v1 targets:** DLNA (widest smart-TV coverage) + Google Cast. Offer "use Windows Miracast for one TV" as a shortcut button. Add AirPlay only after a legal review.
- **Main risks:**
  - **AirPlay legality:** sending relies on reverse-engineered FairPlay/pairing; Apple may change it, and distribution could draw legal action.
  - **Latency mismatch:** DLNA (2 to 10 s) next to Cast mirroring (~0.2 to 0.5 s) means the two TVs visibly disagree. One option is to delay the faster TV to match *(inferred)*.
  - **DLNA compatibility:** some TVs reject live streams with no length set, or a particular codec profile. Test on real Samsung and LG sets early.
  - **Openscreen on Windows:** it builds with GN/Ninja and Chromium tooling; expect porting effort.
  - **Miracast reliability:** Wi-Fi Direct conflicts, driver quality, one session at a time.
  - **DRM content:** Netflix and other protected windows capture as black. This is expected, not a bug.

## 5. Projects worth studying

- **Sunshine** (C++, Windows capture plus hardware encode for game streaming): the best reference for a low-latency DXGI → NVENC/AMF/QSV pipeline.
- **OBS Studio** (C/C++): both capture APIs and every hardware encoder on Windows.
- **Openscreen** (C++): `cast/standalone_sender` is a working Cast mirroring sender ([usage](https://chromium.googlesource.com/openscreen/+/HEAD/cast/docs/USING.md)).
- **UxPlay / RPiPlay** (C): AirPlay mirroring receivers. Read them to understand the protocol a sender must speak.
- **mkchromecast** (Python, Linux/macOS): sends the desktop to a Chromecast through FFmpeg. A simple model of the URL-based approach.
- **Deskreen** (Electron): mirrors to any device with a web browser over WebRTC. That makes it a fallback for TVs with a browser.
- **Virtual Display Driver** ([VirtualDrivers](https://github.com/VirtualDrivers/Virtual-Display-Driver), IddCx): not needed for mirroring, but this is the route if you later want the TVs to act as extended screens.
- Smaller DLNA casters to skim: [tv-cast](https://github.com/debugging-in-prod/tv-cast), [fluxcast](https://github.com/IlyaP358/fluxcast), [dlna-cast](https://pypi.org/project/dlna-cast) (quality not checked).
