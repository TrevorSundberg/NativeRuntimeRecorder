# Changelog

## 2.2.1

Fixes to the turned 3D view, in `RecordingPlayer` and `<depth-video>` alike, from a DroneFlight recording (a radio's antenna against the sky, a hand over a gridded floor, a horizon):

- A pixel along an edge that mixes the nearer surface's color with what is behind it now turns with the nearer surface from a tenth of its color, where before it took about a third. The softer edge pixels stayed behind when turned, outlining the nearer object (an antenna, a hand) on what it had uncovered; and darkened what was filled in there.
- An edge is a step of more than the edge threshold between neighbouring depths. A steep but continuous surface, such as a floor near the horizon, changes in smaller steps; before, a noisy depth sample on one could make a cell an edge, and turning tore small holes in the floor that showed the sky.
- In a cell on an edge, what is uncovered is that cell's own farther surface. Before, it looked further for anything farther still, and on a floor took the floor farther up: the uncovered background then sat at the wrong depth, a sawtooth band beside a turned hand.
- Where a cell on an edge pulls a corner to the nearer surface, a cell beside it on that same surface moves the corner alike, so the two meet without a gap (seen along the horizon).
- Beyond the frame, the mirrored picture's depth is blurred as its color is, so the coarse mesh there does not zigzag along the edges mirrored into it.

## 2.2.0

- **The 3D view turns in perspective**, in `RecordingPlayer` and `<depth-video>` alike: the whole picture turns like a card around the focus depth, where before it only slid nearer points across a fixed frame. It is drawn as a mesh of the picture over a mesh of what is behind it, in place of the per-pixel depth search that left ghost copies of thin objects (antennas, hands) and kinked slopes into steps when turned. Edges between a nearer surface and what is behind it stay crisp and uncover a filled-in background; continuous surfaces, such as a floor running to the horizon, bend smoothly. Beyond the frame the mirrored picture is blurred from a small pyramid instead of nine copies. Straight on the picture is still exactly the video (tested byte for byte, across depth edges).
- New settings `FieldOfView` / `field-of-view` (40°) and `EdgeThreshold` / `edge-threshold` (0.05). `MaxAngle` / `max-angle` defaults to 10° (from 4°), since the turn is now a real rotation. `MaxSteps` / `max-steps` is obsolete and ignored.
- Where a frame records no depth only in places, those places sit as far as the farthest depth it records, so they turn with the scene; a frame without depth at all (`DepthBlanked`) turns as a flat picture.
- `RecordingPlayer`'s 3D view needs shader model 3.5; below it recordings play flat. `<depth-video>` needs WebGL with textures in vertex shaders, or plays flat with the reason in the console.
- `<depth-video>` pairs each presented frame with its depth by the frame's own timestamp (a `VideoFrame` taken from the video), so the two cannot come apart when the page is busy. Before, uploading the video element could take a newer frame than `requestVideoFrameCallback` reported, which split near objects from their depth for a frame (seen in Chromium drawing WebGL in software).
- `<depth-video>` starts compiling its shaders when the depth video arrives, in the background where the browser can (`KHR_parallel_shader_compile`), and shows the video itself until they are ready. Before, the first turned frame blocked the page while they compiled (0.4 s in Chrome on an integrated AMD GPU), so playback that started turned was held once. The first turned frame now takes about 30 ms, from 90: the picture's mesh is float vertex data, which ANGLE on Direct3D draws without compiling again.
- Turned while playing at 1080p, a frame costs 0.44 ms in `RecordingPlayer` (RTX 3070 laptop, Direct3D 11) and 3 ms in `<depth-video>` (Chrome, AMD Radeon integrated); a new video frame adds 0.9 ms and 2 ms for its depth analysis.
- A recording and its depth video upload as one: the depth video's parts go in the recording's own upload session, after the recording's, and one completion names both (`{hash, size, depth: {hash, size}}`). The service validates them in one job and publishes both or rejects both, so a recording can no longer be shared without the depth video it was recorded with because the depth upload failed or was refused separately (as happened with 2.1.3). Progress covers both files. The separate depth upload by its own hash with `depthOf` is gone, and the Kinmen service refuses it from older versions (`depth_unpaired`).

## 2.1.5

- Depth follows the picture when the screen is resized during a recording. The picture is fitted into the recording size (letterboxed) and the depth now is too, where before the depth was stretched over the whole frame, out of line with the picture: in a game whose window changed size after a manual recording started, the 3D view split objects from their depth.
- `<depth-video>` plays flat (reason in the console, info level) where WebGL is drawn in software (SwiftShader, llvmpipe, a machine without a GPU). There the view costs tens of milliseconds a frame and playback kept pausing for it. The `software-3d` attribute allows it anyway.
- `<depth-video>` no longer warns when it is removed after the browser already lost its WebGL context.
- The web tests run in Chromium on Linux (software WebGL) as well as Chrome on Windows. `BROWSER=webkit` runs them in Playwright's WebKit.

## 2.1.4

- `<depth-video>`: turning the view during playback starts at once. Straight on, the depth decoder now keeps following the presented frames (only the small depth video is decoded), where before it stopped, so the first turn paused playback while the depth caught up from the last keyframe.
- `<depth-video>`: playing a recording and its depth video from local files (object URLs) is documented and tested.

## 2.1.3

- A new recording replaces a depth video left at its name by an earlier recording that was deleted without it. Before, that depth video made saving the new recording fail ("Cannot create a file when that file already exists"), or, for a recording without depth, would have been taken for its depth. An existing recording is still never overwritten.

## 2.1.2

- Every video frame is timed on the frame-rate grid. A game stall is still cut to one frame at `MinimumFrameRate` on average, but rounded to whole frames: before, a cut of 50 ms at 30 fps left every later frame half a frame off the grid, and FFmpeg's strict decode (with the nominal frame rate) reported two frames in one slot as non-monotonic timestamps. A service validating uploads that way rejected such recordings, and their depth videos.

## 2.1.1

- `<depth-video>` holds playback (pauses the video, then resumes it) while the 3D view lacks depth: until the depth video has loaded, and while the presented frame's depth is still decoding. The element has a `waiting` attribute meanwhile (`waitingForDepth`). After a seek it shows the video's own picture until the new frame's depth is ready, never the view of the frame before the seek.
- A recording with depth no longer opens on a frame without depth when its session became ready between the depth camera's rendering and the first capture (seen in the built-in pipeline): the first capture waits for the camera's first depth conversion, two frames at most.

## 2.1.0

- **Depth recording.** `RecordDepth` (off by default) also records the depth camera's depth as `Name.depth.webm` beside each recording: same frames, timestamps and keyframes, luma-only log distance (`DepthVideo`), at half size and a small bitrate. One compute dispatch per captured frame converts the camera's existing depth texture into the color frame's readback; no extra render pass. Works in the built-in pipeline, URP 17+ (render graph; the optional `NativeRuntimeRecorder.URP` assembly) and HDRP. `DepthBlanked` records frames without depth mid-recording; `DepthRemap` follows a picture distorted after rendering, such as a lens effect. Settings: `DepthResolutionScale`, `DepthBitsPerPixel`, `DepthNear`, `DepthFar`, `DepthCamera`.
- **3D playback.** `RecordingPlayer` opens a recording's depth video with it and shows it in 3D, turning toward `TiltTarget` (`HasDepth`, `Depth3D`, `DepthView`: `DepthViewSettings`). The video library has a 3D button, on by default, shown only for recordings with depth, and turns the view with the pointer. Straight on, the picture is exactly the video.
- **`<depth-video>` web component** (`Web~`, released as a tarball with each GitHub release): the same 3D view in browsers (WebGL 1, WebCodecs), wrapping an ordinary `<video>` and its controls.
- The library lists a recording and its depth video as one (`RecordingFile.DepthPath`). The uploader sends the depth video after its recording (`depthOf` in the upload body) and reports both as one entry, Synced only when both are.
- The native plugins' interface version is 5.
## 2.0.1

- Recordings the uploader found in the folder, rather than recorded itself (for example, ones made before uploads were set up), upload by hash after the game restarts. Before, their saved state read back as an empty progressive upload: each such file first failed against the progressive route, and that turned progressive uploads off for new recordings for the rest of the session.

## 2.0.0

- **Breaking:** nothing assumes a 1920×1080 screen any more. `VideoBitsPerPixel` (default 0.21) replaces `VideoKbps` in `RecorderOptions` and `ScreenRecorder`: the bitrate is bits per pixel × width × height × frame rate, so quality is the same at any resolution and frame rate. `ScreenRecorder.VideoKbps` is now read-only and reports the current recording's bitrate. Serialized `VideoKbps` values are not carried over.
- **Breaking:** `RecordingPlayer.Texture` is at the video's own resolution (resized in place when a video of another size opens) instead of being letterboxed into a fixed 1280×720 output; the output size setting is removed. Fit the texture with your image's aspect ratio.
- The reminder to define `NRR_REWIRED` appears only when the recorder's own hotkeys are used in Play Mode, not in every project that has Rewired.
- The in-game video library sizes itself like the system's own UI, following the display's scaling, instead of scaling from a 1920×1080 reference resolution.
- `RecordingTags.Read(path)` reads a recording's WebM tags from its header.
- `RecordingUploader.Uploadable` decides from a recording's tags whether it can be uploaded, so a game can accept tags of its own (for example, those of recordings it made before it used this uploader). `HasUploadTags` is the default check.
- Hotkeys report each press exactly once in every input update mode. Before, with the Input System processing events in FixedUpdate, one press could toggle recording several times when frames outran fixed steps, and with Rewired updating only in FixedUpdate or OnGUI, or manually, hotkeys could be missed. Presses are now read where each source updates. A disabled Rewired keyboard falls back to the Input System or Input Manager, and the cursor position no longer comes from Rewired.
- No compiler warning on Unity 6000.4 and newer, where `FindObjectsByType` with a sort mode is obsolete.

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
