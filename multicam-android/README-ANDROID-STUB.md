Android app skeleton (notes)

This folder will contain an Android Studio project using Kotlin with a Foreground Service to: 
- Send UDP `announce` periodically
- Respond to `time_request` messages
- Expose a simple HTTP endpoint locally for debugging

Next steps to generate a full Android project:
- Create Android Studio project with minSdk 29 (Android 10+)
- Add `ForegroundService` implementation for network tasks
- Use `CameraX` and `MediaCodec` later for streaming

I can scaffold a full Android Studio project if you want (will create many files).