# Changelog

## 1.0.0

- Runtime screen and audio recording to VP9/Opus WebM, with GPU colour conversion, asynchronous readback, and background encoding, muxing and file IO.
- Rolling replay buffer (`AlwaysRecording`, `SaveRecent`) alongside manual recordings.
- Progressive recordings: sealed 8 MiB parts can upload before a recording ends.
- WebM metadata tags (`ScreenRecorder.Tags`).
- Overridable recording indicators drawn after capture (`IRecordingIndicator`, `ScreenIndicator`, `SceneViewIndicator`).
- Scene view recording and an Editor window.
- `RecordingPlayer`: native VP9/Opus playback to a texture, with Unity VideoPlayer fallback for other formats.
- Optional `NativeRuntimeRecorder.Upload` assembly: resumable, consent-gated uploads with per-app identity (`NRR_DISABLE_UPLOAD` removes it).
- Native plugins for Windows x64/ARM64, macOS (universal), Linux x64, Android (arm64-v8a, armeabi-v7a, x86_64) and iOS.
