# Changelog

## 1.2.0

- **Video library UI.** `VideoLibraryComponent` opens an in-game library with Ctrl+F9: recordings, playback with a seek bar, upload status and progress, and the upload consent question. **Window › Native Runtime Recorder › Video Library** (also Ctrl+F9) shows it in the Editor, including saved upload status outside Play Mode. The UI is separate from the APIs it uses (`RecordingLibrary`, `RecordingPlayer`, `RecordingLibrary.Sharing`), lives in the `NativeRuntimeRecorder.UI` assemblies, and is removed by `NRR_DISABLE_UI`.
- `ScreenRecorderComponent` and `VideoLibraryComponent` have an **Availability** setting (Always, or Unity Editor only), and hotkeys take exact modifier keys (`HotkeyModifiers`). The components and `ScreenIndicator` moved to the UI assembly. Their GUIDs are unchanged, so scenes and prefabs keep working; assembly definitions that use them from code need a reference to `NativeRuntimeRecorder.UI`.
- Upload status is a typed `SharingStatus` with the same labels everywhere: Waiting to sync, Uploading 42%, Validating, Synced, Rejected, Not uploadable…
- Uploads write a `RECORDING_KEY` tag (a fingerprint of the API key) next to `RECORDING_APP`. Files without the tags are never sent (Not uploadable). Rejections keep the service's reason (`RecordingUpload.Detail`). Retries after network errors log information instead of warnings.
- `ScreenRecorder.ApplyTags()` restarts the rolling buffer with changed tags, so an uploader configured after the buffer started still tags every saved recording.
- Fixed: stopping a recording before its first frame was encoded (a quick double press) failed with "No encoded frames are ready to save"; it now saves a playable file. Save Recent on a just-started buffer waits for its first audio.
- Fixed: `RecordingPlayer` could show a black picture after its material was reset (for example by an asset refresh in Play Mode).
- Fixed: a shader compiler warning in the colour conversion compute shader.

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
