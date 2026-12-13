# Changelog

## 1.1.0

- Recordings are always at the actual resolution, with no scaling or letterboxing, in players, in Play Mode and in the Scene view. The `Width`/`Height` options are removed; `ScreenRecorder.Width`/`Height` and `SceneViewRecorder.Width`/`Height` report the recording's size. Any size from 16 to 16384 works, including odd sizes. After a window resize the rolling buffer restarts at the new size.
- `VideoKbps` is the rate at 1920×1080 and scales with the recorded pixel count.
- Native plugin version 4: frames are padded to whole conversion tiles, and only the visible rectangle is encoded.

## 1.0.1

- Scene view recording in the built-in render pipeline (`Camera.onPostRender`). Built-in, URP and HDRP are covered by a Scene view test.

## 1.0.0

- Runtime screen and audio recording to VP9/Opus WebM, with GPU colour conversion, asynchronous readback, and background encoding, muxing and file IO.
- Rolling replay buffer (`AlwaysRecording`, `SaveRecent`) alongside manual recordings.
- `RecorderOptions`: capture size and rate, minimum frame rate, compression (rate control, quality, quantizers, speed, keyframe interval, Opus bitrate and complexity) and opt-in frame pacing. Exposed through Inspector components (`ScreenRecorderComponent`, `RecordingUploaderComponent`, `RecordingPlayer`) over plain C# APIs.
- Hotkeys and cursor input through Rewired (`NRR_REWIRED`), the Input System or the legacy Input Manager.
- Progressive recordings: sealed 8 MiB parts can upload before a recording ends.
- WebM metadata tags (`ScreenRecorder.Tags`).
- Overridable recording indicators drawn after capture (`IRecordingIndicator`, `ScreenIndicator`, `SceneViewIndicator`).
- Scene view recording and an Editor window.
- `RecordingPlayer`: native VP9/Opus playback to a texture, with Unity VideoPlayer fallback for other formats.
- Optional `NativeRuntimeRecorder.Upload` assembly: resumable, consent-gated uploads with per-app identity (`NRR_DISABLE_UPLOAD` removes it).
- Native plugins for Windows x64/ARM64, macOS (universal), Linux x64, Android (arm64-v8a, armeabi-v7a, x86_64) and iOS.
