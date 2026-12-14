# Native Runtime Recorder

Record gameplay video and audio to VP9/Opus WebM files at runtime, in players and the Editor, on Windows, macOS, Linux, Android and iOS.

- **Off the main thread.** Each frame, the main thread issues one GPU colour conversion (compute shader, BT.709 I420) and an `AsyncGPUReadback`. Encoding (libvpx VP9 realtime, Opus), muxing (libwebm) and file IO run on background threads.
- **Any render pipeline.** Captures the final back buffer after rendering, so it works with URP, HDRP and the built-in pipeline. The Scene view recorder supports all three.
- **Always-on replay buffer.** Optionally keep the last N seconds encoded on disk and save them at any time, without interrupting a manual recording.
- **Progressive files.** Manual recordings are written while recording. Fixed 8 MiB parts are sealed as they fill, so they can be uploaded before the recording ends.
- **Playback.** `RecordingPlayer` plays recordings (VP9/Opus decoded natively on a worker thread) or any format Unity supports into a texture.
- **Depth and 3D playback (optional).** Record the camera's depth as a small second video beside each recording, and play recordings in 3D: the view turns slightly with the pointer (or a phone's motion), in Unity and in browsers with the `<depth-video>` web component.
- **Video library.** An optional in-game screen (Ctrl+F9) to watch recordings and see their upload status, also available as an Editor window. It is built on public APIs, so a game can replace it with its own screen.
- **Optional uploads.** A separate assembly provides resumable, consent-gated uploads to a compatible video service. It is compiled out with one define and does nothing without an API key.

## Install

In **Window › Package Manager › + › Add package from git URL**:

```
https://github.com/TrevorSundberg/NativeRuntimeRecorder.git
```

or add it to `Packages/manifest.json`:

```json
"com.trevorsundberg.native-runtime-recorder": "https://github.com/TrevorSundberg/NativeRuntimeRecorder.git#v2.0.1"
```

Requires Unity 2022.3 or newer, compute shaders and asynchronous GPU readback (all desktop and modern mobile graphics APIs). On platforms without a plugin (WebGL, consoles, UWP) everything compiles, and `ScreenRecorder.IsSupported` returns false with a reason.

## Components and code

Every feature is a plain C# API, plus a component that exposes the same settings in the Inspector:

| Component (Add Component › Native Runtime Recorder) | Wraps | Settings |
| --- | --- | --- |
| **Screen Recorder** (`ScreenRecorderComponent`) | `ScreenRecorder` | Availability, `RecorderOptions`, hotkeys and modifiers, indicator font |
| **Video Library** (`VideoLibraryComponent`) | `VideoLibraryView` over `RecordingLibrary` and `RecordingPlayer` | Availability, hotkey (Ctrl+F9), font, sorting order, cursor unlock |
| **Recording Uploader** (`RecordingUploaderComponent`) | `RecordingUploader` | Endpoint, API key, app ID, consent and its message |
| **Recording Player** (`RecordingPlayer`) | the native decoder | Autoplay, loop, volume |

Put a **Screen Recorder** and a **Video Library** on a GameObject in your first scene (or a persistent prefab) and you have F9 to record, F10 to save recent history and Ctrl+F9 to watch recordings, with no code. Components apply their settings in `OnEnable`. From code, `ScreenRecorder.Instance.Apply(options)` does the same.

The UI components have an **Availability** setting: **Always** (the default: in the Editor and in player builds) or **Unity Editor only** (inert in player builds). To turn one off, disable or remove the component. The default UI lives in its own assemblies (`NativeRuntimeRecorder.UI`, `NativeRuntimeRecorder.UI.Editor`); the scripting define `NRR_DISABLE_UI` removes them, leaving the recording, playback and upload APIs.

## Record in game

```csharp
using NativeRuntimeRecorder;

var recorder = ScreenRecorder.Instance;   // Created on first use; persists across scenes.
recorder.ToggleRecording();               // Start/stop a recording in recorder.OutputDirectory.
recorder.AlwaysRecording = true;          // Keep a rolling buffer of recorder.RecentSeconds...
recorder.SaveRecent();                    // ...and save it on demand.
recorder.Saved += path => Debug.Log(path);
recorder.Failed += error => Debug.LogWarning(error);
```

Files go to the user's Videos folder (`<Videos>/<productName>`), or `persistentDataPath` on mobile. The active `AudioListener` is found automatically, or call `AttachAudioListener`. The audio tap is an `OnAudioFilterRead` component, so the listener's GameObject must not also hold an `AudioSource`.

`recorder.Tags["NAME"] = "value"` writes metadata into the recordings' WebM tags. Tags are fixed when a buffer starts; after changing them while always recording, call `recorder.ApplyTags()` to restart the rolling buffer with them (a manual recording in progress keeps its tags). `RecordingTags.Read(path)` reads a recording's tags back from its header.

### Settings

Each `RecorderOptions` field is also a `ScreenRecorder` property. Encoder settings apply when the next buffer starts.

| Group | Settings | Defaults |
| --- | --- | --- |
| Capture | `FrameRate`, `MinimumFrameRate`, `RecentSeconds`, `OutputDirectory`, `FilePrefix`, `RecordCursor`, `CursorSize` | 30 fps. A stall longer than one frame at 20 fps is cut from the video and audio. 120 s of history. |
| Video | `VideoRateControl` (constant bitrate, variable bitrate, constrained quality), `VideoBitsPerPixel`, `VideoQuality` (0–63, constrained quality only), `VideoMinQuantizer`, `VideoMaxQuantizer`, `EncoderSpeed` (5–9), `EncoderThreads`, `KeyframeIntervalSeconds` | Constant bitrate at 0.21 bits per pixel, speed 9 (fastest), a quarter of the CPU cores, a keyframe every 2 s |
| Audio | `AudioKbps`, `AudioComplexity` (0–10) | 128 kbps, complexity 3 |
| Frame pacing | `TargetFrameRate`, `DisableVSync`, `RunInBackground` | **Off.** The project's own settings are untouched. |

There is no size setting. Recordings are always at the actual resolution, with no scaling and no bars, in players, in Play Mode and in the Scene view: the screen's (`Screen.width` × `Screen.height`, readable as `ScreenRecorder.Width`/`Height`) or the Scene view's own pixel size. Any size from 16 to 16384 works, odd sizes included. The bitrate is `VideoBitsPerPixel` × width × height × `FrameRate`, so quality is the same at every resolution: 0.21 is about 13 Mbit/s for a two-megapixel screen at 30 fps, and 52 Mbit/s for an eight-megapixel one. `ScreenRecorder.VideoKbps` reports the current recording's bitrate. When the window is resized, the rolling buffer restarts at the new size once it has settled for half a second. A manual recording in progress keeps the size it started with and fits the resized screen into it until it ends.

Frame pacing is opt-in, because games usually set `Application.targetFrameRate` and vSync themselves. When it is on, each value is set while the recorder is buffering. Afterwards it is restored, but only if the game has not changed it since.

### Input

Each hotkey has a key and exact modifier keys (`HotkeyModifiers`: Control, Shift, Alt, Command). Hotkeys use Rewired when `NRR_REWIRED` (or `REWIRED`) is defined and Rewired's keyboard is enabled, then the Input System package when it is enabled, and then the legacy Input Manager. Each press is reported exactly once in every update mode: with the Input System processing events in Update, in FixedUpdate or manually, and with Rewired updating in Update, FixedUpdate or OnGUI (in any combination), or manually (call `ReInput.Update()` before Update reads input, as Rewired requires). The recorded cursor position comes from the Input System or the Input Manager. Rewired ships as DLLs, so the package cannot detect it automatically. When the recorder's hotkeys are used in Play Mode in a project with Rewired but without the define, the Editor logs a reminder. Games that call the API from their own input never see it. To use your own input, set the component's keys to None and call `ToggleRecording`/`SaveRecent`, or set `ScreenRecorder.CursorPosition`.

### Recording indicator

`ScreenRecorder.Indicator` is drawn every frame **after** capture, so it never appears in the video. The default `ScreenIndicator` shows a small red dot and the elapsed time, then the saved file or an error. Restyle it, or replace it with anything that implements `IRecordingIndicator`:

```csharp
recorder.Indicator = new ScreenIndicator { Font = myFont };
recorder.Indicator = new MyIndicator();   // void Present(RecordingStatus status)
recorder.Indicator = null;                // No indicator; read recorder.Status from your own UI.
```

`RecordingStatus` provides `State`, `Seconds`, `Text` and `Opacity` (for a fade after saving). UI drawn by cameras or canvases is part of the frame and *is* recorded. Use the indicator hook for anything that must stay out of the video.

## Record the Scene view (Editor)

The **Native Runtime Recorder** shortcuts (rebindable in Edit › Shortcuts) apply when a Scene view has focus:

| Shortcut | Action |
| --- | --- |
| F9 | Start/stop recording the Scene view |
| F10 | Save the recent history (when always recording) |

**Window › Native Runtime Recorder** has buttons for these, the play mode recorder and the output folder. It also holds the Scene view's `RecorderOptions`, which are saved per user (`SceneViewRecorder.Options`). **Always refresh while recording** (on by default) turns on the Scene view's Always Refresh while recording, so animated materials and effects move, then turns it back off. `SceneViewRecorder.Indicator` can be replaced in the same way as the game indicator.

## Play recordings

```csharp
var player = gameObject.AddComponent<RecordingPlayer>();
player.Open(path);                 // File path or http(s) URL.
rawImage.texture = player.Texture; // At the video's own resolution; fit it with the image's aspect ratio.
player.Changed += () => UpdateUi(player.Playing, player.Position, player.Duration);
player.Seek(0.5f); player.Pause(); player.Play();
```

The audio plays through an `AudioSource` added to the same GameObject.

## Depth and 3D playback

**Recording.** `RecordDepth` (off by default; in `RecorderOptions` and on `ScreenRecorder`) also records the depth camera's depth as `Name.depth.webm` beside each `Name.webm`: the same frames, timestamps and keyframes, so the two always cut together and stay in step. The depth camera is `ScreenRecorder.DepthCamera`, or `Camera.main`; it should fill the screen.

- **Cheap.** One small compute dispatch per captured frame converts the depth texture the camera already made, in the same buffer and readback as the color: no extra render pass. URP and the built-in pipeline are asked for the camera's depth texture if nothing else uses it. A second VP9 encoder encodes the depth at `DepthResolutionScale` (0.5) of the screen and `DepthBitsPerPixel` (0.08, at its own size). The depth video is typically a few percent of the recording's size.
- **Format** (`DepthVideo`): luma only (chroma is constant). 16 means no depth; 32 to 235 is `log(Far / distance) / log(Far / Near)`, so nearer is brighter and every doubling of distance gets the same precision. Distance is the camera's eye depth, clamped to `DepthNear` (0.5) and `DepthFar` (1000) world units, which the depth video's tags record (`DEPTH_FORMAT`, `DEPTH_NEAR`, `DEPTH_FAR`) along with the recording's own tags. Each output pixel keeps the nearest of its samples, so thin foreground edges survive the smaller size.
- **Views that don't match the camera.** `DepthBlanked = true` records frames without depth (they play flat) without interrupting the recording, for example while a full-screen menu or a differently processed camera view is shown. `DepthRemap` handles a picture distorted after rendering, such as a fisheye lens effect: a small two-channel texture that maps each picture UV to the camera UV it shows, sampled once per depth pixel.
- **Pipelines.** Built-in (a camera command buffer), URP 17+ with the render graph (a render pass added by the optional `NativeRuntimeRecorder.URP` assembly, which compiles only when URP is installed) and HDRP (after each camera renders).

**Playing in 3D.** `RecordingPlayer` opens a recording's depth video with it (`Open(path)` finds `Name.depth.webm`; `Open(path, depthPath)` takes any path or URL). `HasDepth` tells whether there is one; `Depth3D` (on by default) shows it in 3D; `TiltTarget` is where to turn, -1 to 1 on each axis, such as the pointer over the picture. The video library does this with a **3D** button, shown only for recordings with depth. Straight on, the picture is exactly the video; recordings without depth play as before.

The view turns the picture in perspective, the way Facebook's 3D photos move: each pixel is a point at its recorded distance (`DepthScale` frame heights between the nearest and farthest), and the camera orbits the point at the `Focus` depth by up to `MaxAngle` degrees, seen with a `FieldOfView`. The whole picture turns like a card, and nearer points move against the viewer. It is drawn as two meshes:
- **The picture**, a mesh of cells of a few pixels, each corner at its depth, so smooth surfaces (a floor running to the horizon) bend smoothly. A cell holding an edge between a nearer surface and one behind it (a depth step of more than `EdgeThreshold` within a few pixels, along a color edge) keeps only its nearer pixels, so the edge stays crisp and turning uncovers what was behind instead of smearing the edge across it.
- **What is behind**, filled in from the nearest farther surface around each edge, and reaching beyond the frame, where the picture mirrors and blurs (`EdgeBlur`, from a small blur pyramid), so turning never reveals empty space.

A color-guided filter first rebuilds the smaller, compressed depth at the picture's resolution, so depth edges land on color edges. Straight on every point lands on its own pixel: the picture is exactly the video. All of it is in `DepthViewSettings` (`RecordingPlayer.DepthView`), with the same names, defaults and math as the web component. It needs shader model 3.5 (vertex IDs); without it recordings play flat. Screen-space UI recorded over the scene has the depth of what is behind it, so text over a depth edge splits when turned; `DepthBlanked` keeps full-screen menus flat.

**Cost**, measured in an HDRP game on an RTX 3070 Laptop GPU (Direct3D 12), recording 1280x800 color with 640x400 depth at 30 fps, depth off and on in alternating runs:
- Recording depth added 0.1-0.2 ms of GPU and render-thread time per frame, through a fisheye `DepthRemap` too, and the main thread's capture stayed at 0.007 ms with no allocations or dropped frames. The encoder thread spent 0.8-1.5 ms more per frame.
- Playing in 3D: `DepthViewCostAt1080p` in the tests logs the GPU time of a new video frame's analysis and of each turned frame. At 1080p on the RTX 3070 Laptop GPU (Direct3D 11), `RecordingPlayer` took 0.44 ms a turned frame and 0.85 ms for a new video frame (its analysis and draw). In Chrome on an AMD Radeon integrated GPU, the web component's 1080p view took 3 ms a frame while turning and 2 ms more for each new video frame, and played at 60 fps. Straight on, the player only copies the frame.

**In browsers.** `Web~` is the `<depth-video>` web component (TypeScript, no dependencies, about 48 KB minified, 16 KB compressed), released as `native-runtime-recorder-depth-video-<version>.tgz` with each [GitHub release](https://github.com/TrevorSundberg/NativeRuntimeRecorder/releases):

```html
<script type="module" src="depth-video.js"></script>
<depth-video depth-src="clip.depth.webm"><video controls src="clip.webm"></video></depth-video>
```

It keeps the wrapped video and its controls as they are, and draws the same view with WebGL 1. The depth video is read whole (it is small), decoded with WebCodecs, and paired with each frame the video presents, at that frame's exact time, so the two cannot drift through seeking, buffering, pausing or looping. Without WebCodecs VP9 or a depth video, it is a plain video. See `Web~/README.md`.

## Video library

**In game:** add **Native Runtime Recorder › Video Library** (`VideoLibraryComponent`). Ctrl+F9 (configurable) opens a full-screen overlay listing the recordings in `ScreenRecorder.OutputDirectory`, newest first, with a player, seek bar, upload status and progress, the upload consent question, **Refresh** and **Open folder**. Escape, the close button or a click outside closes it. While it is open the cursor is unlocked and shown, then restored. `Open()`, `Close()`, `Toggle()`, `IsOpen` and the `Opened`/`Closed` events let a game pause its input. The overlay is a UI Toolkit panel drawn after your game's UI; like any on-screen UI, it is in the video if you record while it is open.

**In the Editor:** **Window › Native Runtime Recorder › Video Library**, or Ctrl+F9 (Cmd+F9 on macOS; rebindable in Edit › Shortcuts). In Play Mode the same shortcut toggles the game's own library, when it has one. Outside Play Mode the window shows each recording's last saved upload status; uploads themselves run in the game.

Upload status uses the same words everywhere (`SharingStatus.Label`): Recording, Waiting to sync, Preparing, Uploading 42%, Validating, Synced, Rejected (with the service's reason), Waiting to retry, Paused and Not uploadable.

**Your own screen:** the default view uses only public APIs:

```csharp
var library = new RecordingLibrary();          // ScreenRecorder.OutputDirectory unless you pass a folder.
library.Changed += () => Show(library.Recordings); // Path, Name, Size, Modified, InProgress; call library.Refresh() to rescan.
var sharing = RecordingLibrary.Sharing;        // Null without the upload module; RecordingLibrary.SharingChanged when it changes.
SharingStatus status = sharing?.GetStatus(file.Path) ?? default; // State, Progress, Detail, Label.
if (sharing is { ConsentPending: true }) AskPlayer(sharing.ConsentMessage); // Then sharing.SetConsent(bool).
player.Open(file.Path);                        // A RecordingPlayer, as above.
```

`VideoLibraryView` is a plain `VisualElement`: add it to your own UI Toolkit hierarchy with `new VideoLibraryView(library, player)`. Its USS classes all start with `nrr-` (see `UI/Resources/NativeRuntimeRecorderLibrary.uss`), so a style sheet of your own can restyle it.

## Upload recordings (optional)

The `NativeRuntimeRecorder.Upload` assembly uploads recordings to a service that implements the progressive upload protocol below. To remove it from a project entirely, add the scripting define `NRR_DISABLE_UPLOAD`.

1. Add **Native Runtime Recorder › Recording Uploader** to a GameObject in your first scene.
2. Set the **Endpoint** and the **API Key** issued by the service. Without both, nothing is uploaded.
3. Set the **App ID** with **Generate App ID** or **Use Unity Project ID**. It is sent with each upload and written into each recording as the `RECORDING_APP` tag, so the service can attribute videos to your game.

Each recording also carries a `RECORDING_KEY` tag: a fingerprint of the API key (lowercase hex SHA-256 of `recording-key-v1\n` + key; `RecordingUploader.KeyFingerprint`), never the key itself, because uploaded originals can be public. The service checks both tags. Files without them (for example, ones saved before uploads were set up) are marked **Not uploadable** and never sent. If your service also accepts tags of your own, such as those of recordings your game made before it used this uploader, set `uploads.Uploadable = tags => uploads.HasUploadTags(tags) || IsMine(tags)`.

Uploads start once the player consents. The uploader then retries with backoff, resumes after restarts, and pauses while `UploadAllowed` returns false:

```csharp
using NativeRuntimeRecorder.Upload;

var uploads = RecordingUploader.Instance;            // Configured by the component, or call Configure.
uploads.ConsentRequested += recording => ShowConsentDialog(); // Then call uploads.SetConsent(bool).
uploads.UploadAllowed = () => !InOnlineMatch;
uploads.Changed += () => Refresh(uploads.Recordings); // Name, Path, Size, State, Progress, Hash.
```

`RecordingUploader.Configure(endpoint, apiKey, appId)` sets the same values from code. The key ships inside your build: it identifies a build and can be revoked, and it is not user authentication.

### Service protocol

All requests send `Authorization: Bearer <api key>` and receive JSON.

- `POST /api/videos/uploads/<32 hex>/upload` with `{name, size: 0, clientId, consentVersion: 1, app?}` starts or resumes a recording that is still growing. The response is `{complete, chunkSize: 8388608, nextPart, parallelParts, uploadedParts, depthParts}`.
- `POST /api/videos/<sha256>/upload` with `{name, size, clientId, consentVersion: 1, app?}` does the same for a finished file.
- `PUT …/parts/<n>` uploads an 8 MiB part. Every part except the last is full, and part one is sent last because its headers change until the file is finalized.
- `PUT …/depth/parts/<n>` uploads an 8 MiB part of the recording's depth video (`Name.depth.webm`), in the recording's own session. Every part except the last is full. The uploader sends them once the recording is finished, after the recording's parts; `depthParts` lists the ones the service already holds.
- `POST …/complete` with `{hash, size}` finishes the upload; with `{hash, size, depth: {hash, size}}` it finishes the recording and its depth video together. The service validates the two in one job and publishes both or rejects both (a depth video's reasons start with `depth_`, and `depth_mismatch` means it is not this recording's), so a recording is never shared without the depth video it was uploaded with. A completion that declares no depth video discards any depth parts sent before it. The response is `{validating: true}` (HTTP 202), and the client polls `POST /api/videos/<sha256>/upload` until it returns `{complete: true, size}`. HTTP 415 means rejected; its body `{error, reason, detail}` gives a reason code and a readable explanation, which the uploader keeps and shows.
- A service must accept `depth/parts` and the `depth` completion: a recording with a depth video keeps retrying until it does. Native Runtime Recorder 2.1 uploaded a depth video separately, by its own hash with `depthOf`; the Kinmen service now refuses that with HTTP 415 `depth_unpaired`.

## Platforms

| Platform | Plugin |
| --- | --- |
| Windows x64, ARM64 | `native_runtime_recorder.dll` (Editor and players; depends only on the Universal CRT) |
| macOS | Universal `libnative_runtime_recorder.dylib` (x86_64 and arm64, macOS 11+) |
| Linux x64 | `libnative_runtime_recorder.so` (glibc 2.34+) |
| Android | `arm64-v8a`, `armeabi-v7a`, `x86_64` (API 21+, 16 KB pages) |
| iOS | Static `libnative_runtime_recorder.a` (arm64, iOS 13+) |

## Building the native plugins

The plugins are built from source by the **Native plugins** GitHub workflow (`Native~/build.sh <target>`, run on Ubuntu and macOS). Download its artifacts into `Runtime/Plugins`. To build locally on Linux or WSL with CMake, Ninja, NASM and a MinGW, Android NDK or Apple toolchain:

```sh
bash Native~/build.sh linux-x64        # windows-x64, windows-arm64, android-arm64-v8a, android-armeabi-v7a, android-x86_64, macos, ios-arm64
```

The script downloads pinned libvpx 1.15.2, Opus 1.5.2 and libwebm sources and links them statically.

## Tests

The web component's tests (`cd Web~ && npm install && npm run build && npm test`) drive Chrome with Playwright; `test/make-fixtures.sh` (ffmpeg) remakes their videos.

Add the package to `testables` in `Packages/manifest.json`, then run the `NativeRuntimeRecorder.Tests.Editor` (EditMode) and `NativeRuntimeRecorder.Tests.Runtime` / `NativeRuntimeRecorder.Tests.Upload` / `NativeRuntimeRecorder.Tests.UI` (PlayMode) assemblies. Every test fails if it logs a warning or error. The PlayMode tests and the Scene view test need a rendering Editor, so run them without `-batchmode`. In batch mode `WaitForEndOfFrame` never resumes and Scene views never draw, and the Scene view test reports itself as ignored.

## License

MIT. The native plugins include libvpx, Opus and libwebm under their BSD licenses (see `Licenses/`). VP9 and Opus are royalty-free; their patent grants are in `Licenses/`.
