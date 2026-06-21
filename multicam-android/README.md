MultiCam Android app (scaffold)

This is an Android Studio project scaffold for MultiCam MVP.

Features included in scaffold:
- Foreground Service (`MulticamService`) that:
  - sends `announce` over UDP broadcast every 3s
  - listens and responds to `probe` and `time_request`
- Minimal `MainActivity` to start/stop the service
- CameraX dependencies ready for later integration of Preview/Program streams

Notes on FFmpeg and encoding (aligned with MVP.md):
- The app uses CameraX + MediaCodec for capture and hardware encoding (recommended).
- FFmpeg is NOT bundled in the app for real-time encoding; FFmpeg should be used on the desktop server for muxing, recording and offline processing as specified in `MVP.md`.
- If you need FFmpeg on Android for post-processing, use a mobile FFmpeg binary carefully (adds large native libraries).

Build & Run

1. Open the project in Android Studio (Arctic Fox or newer recommended).
2. Sync Gradle and run on a device (requires minSdk 29).
3. Grant Camera and Internet permissions when prompted.

Testing with `multicam-server` prototype

- Start the `multicam-server` on your PC (see multicam-server/README).
- Install and run this app on an Android device connected to the same LAN.
- Start the service; the server should list the device when receiving `announce` messages.

Next steps

- Implement CameraX preview + encode to MediaCodec and send preview stream (360p) via RTP/UDP or WebRTC.
- Implement request_stream handling to start program stream when server asks.
- Optionally integrate an FFmpeg bridge on the desktop to receive RTP and mux to MP4.
