**English** · [Português](README.pt-BR.md)

# MultiCam Studio

A multi-camera production platform that uses Android phones, webcams and computers,
running entirely on the local network (LAN): no internet, no login, no QR codes.

> **Core idea:** "Turn it on, it finds the cameras automatically and starts streaming."

The full technical documentation (REST API, UDP protocol messages, ports, clock sync and
acceptance criteria) is in the [Portuguese README](README.pt-BR.md), [SPEC.md](SPEC.md)
and [MVP.md](MVP.md).

---

## Overview

| Component | Technology | Status |
|---|---|---|
| Desktop server (Windows) | C# / .NET 9 | Working MVP |
| Android client | Kotlin / Camera2 / MediaCodec | Working MVP |
| Desktop app (preview tiles) | WPF / .NET 9 | Working MVP |
| Discovery | UDP unicast subnet scan + broadcast (port 54321) | Implemented |
| Control channel | WebSocket + REST (port 8080) | Implemented |
| Clock sync | NTP-like over UDP | Implemented |
| Video sync | RTT-based buffer (compensates for different latency per camera) | Implemented |
| MJPEG preview | FFmpeg → HTTP multipart | Implemented |
| Program stream (Android) | RTP/H.264 → FFmpeg → OBS port 7000 | Implemented |
| Program stream (USB/webcam) | dshow → FFmpeg → OBS port 7000 | Implemented |
| SRT output | Separate FFmpeg → SRT port 7002 | Implemented |
| Smooth cuts (OBS) | `force_idr` when switching the live camera | Implemented |
| Tally | UDP unicast | Implemented |
| Automatic failover | Next camera takes over if the live one drops | Implemented |
| Adaptive bitrate | Android encoder adjusted by Wi-Fi RSSI | Implemented |
| White balance / focus | Camera2 controls, driven from the server | Implemented |
| Recording | FFmpeg / MP4 | Implemented |
| Virtual camera / OBS WebSocket | | Planned for v1.0 |

---

## How it works

```
1. Start the server on the PC
2. Open the app on the phones and tap Start
3. The server finds the cameras automatically (unicast subnet scan)
4. The first camera to stream becomes PROGRAM automatically
5. Live previews show up in the desktop tiles (real-time updates over WebSocket)
6. OBS receives the program stream on UDP port 7000 (or SRT 7002)
7. When switching cameras, force_idr is sent to reduce freezing in OBS
8. If the program camera drops, the next available camera takes over (failover)
```

No login · no account · no QR code · no sign-up · no internet

---

## Architecture

```
Desktop server (Windows)
        │
        ├─ UDP  :54321 ── Discovery / clock sync / tally / commands
        ├─ WS   :8080  ── WebSocket hub (real-time updates)
        ├─ HTTP :8080  ── REST API + MJPEG HTTP tiles
        └─ UDP  :5100+ ── RTP ingest per camera (one port per device)
                │
                ├── Relay  :6100+ ── local forward → OBS / VLC
                ├── MJPEG  :7100+ ── FFmpeg → JPEG frames → HTTP preview
                ├── Program:7000  ── FFmpeg MPEG-TS → OBS (live camera)
                ├── Live   :7001  ── MPEG-TS → browser /live-stream
                └── SRT    :7002  ── FFmpeg SRT → OBS (alternative, if libsrt is available)

Webcam / PTZ / USB camera (PC)
        └── dshow → FFmpeg → UDP 7000 + 7001 (same pipeline as the Android program feed)

Android clients
        ├─ Broadcast announce + unicast reply to discover (every 3 s)
        ├─ Continuous RTP preview (1080p / 30 fps / H.264)
        ├─ force_idr on command (smooth cut in OBS)
        ├─ White balance and focus via Camera2 (controlled by the server)
        ├─ Real-time bitrate changes via MediaCodec (set_bitrate command)
        └─ Tally overlay (red = LIVE / green = PREVIEW)
```

### Notable engineering details

- **Subnet scan discovery** works around routers that block broadcast traffic between
  Wi-Fi clients.
- **Clock sync + RTT buffer** aligns frames from cameras with different latencies.
- **SPS/PPS sniffing** (STAP-A, AVCC, Annex B) on the RTP relay makes Samsung encoders
  play nicely with FFmpeg.
- **Self-healing**: stalled streams are restarted automatically, dead devices are
  removed, and the live feed fails over to the next camera.

---

## Repository structure

```
multicam/
├── multicam-server/          # .NET 9 server
│   ├── Program.cs            # Core logic (UDP + REST + WebSocket + MJPEG)
│   └── multicam-server.csproj
├── multicam-android/         # Android app (Kotlin)
│   └── app/src/main/
│       ├── java/com/multicam/android/
│       │   ├── MainActivity.kt       # UI + tally overlay
│       │   └── MulticamService.kt    # Foreground service (camera + network)
│       └── res/
├── multicam-desktop/         # WPF desktop app (preview tiles + webcam)
├── MVP.md                    # MVP scope and requirements
├── SPEC.md                   # Detailed technical specification
└── README.md                 # This file
```

---

## Getting started

### Server (.NET 9)

Requirements: .NET 9 SDK and `ffmpeg` on the PATH.

```powershell
cd multicam-server
dotnet run
# or (release):
dotnet publish -c Release
.\bin\Release\net9.0\multicam-server.exe
```

### Android client

Requirements: Android 10+ (API 29), Android Studio, Gradle 8+.

```bash
cd multicam-android
./gradlew installDebug
# or download the APK from http://<server-ip>:8080/apk
```

Open the app, tap **Iniciar Serviço** (Start service) and the server will pick the
device up automatically. The app UI is currently in Portuguese.

### Receiving the program feed in OBS

Add a **Media Source** in OBS pointing to:

```
udp://@127.0.0.1:7000
```

or, if FFmpeg was built with `libsrt`, `srt://127.0.0.1:7002` for lower latency.

---

## Roadmap

**v1.0 (MVP, in progress):** discovery, clock sync, 1080p/30 H.264 streams, tally,
MJPEG tiles, program feed to OBS, auto-program, failover, recording, WebSocket hub,
REST API, WPF desktop app, video sync, smooth cuts, camera controls, adaptive bitrate,
SRT output and USB/webcam sources are done. Still open: switcher UI (CUT/AUTO), OBS
WebSocket control and a Windows virtual camera.

**v1.5:** relay mode (Android → desktop → YouTube/Twitch), network diagnostics,
automatic download of on-device recordings, operator/technician UI modes.

**v2.0:** 16+ cameras, WebRTC ingest, iOS/Linux/macOS clients, NDI/SRT, public API and
plugins (OBS, Stream Deck, ATEM, MIDI), AI person tracking.

---

## Tech stack

| Layer | Technology |
|---|---|
| Server language | C# / .NET 9 |
| Server video | FFmpeg (MJPEG, MPEG-TS, SRT, recording) |
| Server DB | SQLite (Microsoft.Data.Sqlite) |
| Desktop UI | WPF / .NET 9 |
| Desktop webcam | LibVLCSharp + FFmpeg dshow |
| Android language | Kotlin |
| Android camera | Camera2 API |
| Android encoder | MediaCodec (hardware H.264) |
| Android lifecycle | Foreground Service |
| Video protocol | RTP/H.264 (RFC 6184, FU-A, STAP-A) |
| Discovery | UDP broadcast + unicast subnet scan |
| Control | WebSocket + UDP / JSON |

---

## License

Proprietary project. All rights reserved.
