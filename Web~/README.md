# &lt;depth-video&gt;

Plays [Native Runtime Recorder](https://github.com/TrevorSundberg/NativeRuntimeRecorder) recordings in 3D in the browser: with a recording's depth video (`Name.depth.webm`), the picture turns slightly with the pointer or with a phone's motion, like a 3D photo. Without one, it is an ordinary video. No dependencies; WebGL 1 and WebCodecs; about 48 KB minified.

```html
<script type="module" src="depth-video.js"></script>

<!-- Wrap your own video: it and its controls stay exactly as they are. -->
<depth-video depth-src="clip.depth.webm">
  <video controls playsinline src="clip.webm"></video>
</depth-video>

<!-- Or let the element make the video; depth-src="auto" looks for Name.depth.webm beside Name.webm. -->
<depth-video src="clip.webm" depth-src="auto" controls></depth-video>
```

Local files work the same way, from object URLs: pick a recording and its depth video together and pair them by name.

```js
input.onchange = () => {
  const files = [...input.files], depth = files.find(file => /\.depth\.webm$/i.test(file.name)), video = files.find(file => file !== depth);
  player.setAttribute("depth-src", depth ? URL.createObjectURL(depth) : "");
  player.querySelector("video").src = URL.createObjectURL(video);
};
```

Install from a release tarball (`npm install https://github.com/TrevorSundberg/NativeRuntimeRecorder/releases/download/v2.2.1/native-runtime-recorder-depth-video-2.2.1.tgz`), then `import "native-runtime-recorder-depth-video"`, which defines the element. The package also exports `DepthVideoElement`, `DepthTrack` (the depth decoder), `DepthRenderer` (the WebGL view), `readWebM` and the settings math, for players of your own.

## Behaviour

- **Straight on, the picture is the video itself.** Only while turned does a canvas behind the video draw the view, with the video's own picture moved out of sight, so its controls, events and styling are untouched. In the video's native fullscreen, it plays flat.
- **A 3D button** (top left of the picture, `::part(toggle)`), on by default, appears only when the depth video loaded. `no-toggle` hides it; `3d="off"` starts flat.
- **Exact sync.** The depth video is fetched whole (a few percent of the recording) and decoded with WebCodecs frame by frame as the video presents its frames, paired by each frame's exact media time (`requestVideoFrameCallback`). It has no clock of its own, so seeking, buffering, pausing and looping cannot put it out of step; a frame is drawn only with its own depth. When the 3D view lacks depth (the depth video still loading, or a frame's depth still decoding) playback is held, paused and then resumed, with a `waiting` attribute on the element meanwhile.
- **Fallbacks.** No depth video, an unknown depth format, no WebCodecs VP9 or no WebGL: a plain video, and the reason in the console (info level). So too when WebGL is drawn in software (SwiftShader, llvmpipe: no GPU), where the view costs tens of milliseconds a frame and playback would keep waiting for it; `software-3d` allows it anyway.
- **Input.** The mouse over the picture turns the view, and leaving returns it straight on. Phones and tablets turn with the device relative to how it is held (iOS asks for motion access on the first tap). `tiltTarget = [x, y]` (-1 to 1, +x right, +y up) takes over; `null` hands back.

## Settings

Attributes, or `element.configure({...})`. The same names, defaults and math as the Unity player's `DepthViewSettings`.

| Attribute | Default | |
| --- | --- | --- |
| `max-angle` | 10 | Degrees the picture turns at full tilt, around the point at the focus depth. |
| `field-of-view` | 40 | Vertical field of view, in degrees: wider turns with stronger perspective. |
| `depth-scale` | 0.5 | Thickness of the scene, in frame heights, between the nearest and farthest depth. 0 is flat. |
| `focus` | 0.5 | The depth that stays in place: 0 far, 1 near. |
| `smoothing` | 0.12 | Seconds to settle on the pointer. |
| `edge-blur` | 2 | Blur beyond the frame's edge, per distance outside it. |
| `filter-radius` | 1 | Spacing, in depth pixels, of the color-guided filter that cleans up depth compression. |
| `color-weight` | 50 | How strongly color edges keep depth from blending across them. |
| `edge-threshold` | 0.05 | Depth difference (0-1) within a few pixels, along a color edge, that separates a nearer surface from the one behind it: the nearer keeps a sharp edge and turning uncovers what is behind. Smaller steps and continuous slopes stretch smoothly. |
| `max-steps` | | Ignored (the view is a mesh now); kept so older markup still parses. |
| `tilt-range` | 20 | Degrees of device rotation for full tilt. |

Events: `depthchange` (the depth video loaded or went away; see `hasDepth`) and `depth3dchange` (`depth3D`). `waitingForDepth` is true while playback is held for depth.

## Develop

```sh
npm install
npm run build   # dist/depth-video.js, .min.js and types
npm test        # Chrome through playwright-core (CHROME=path to choose a browser, ONLY=text for the tests whose names contain it); test/make-fixtures.sh remakes the test videos with ffmpeg
```

Tested in Chrome on Windows with a GPU, and in Playwright's Chromium on Linux (Ubuntu 24.04, where WebGL is drawn in software: the tests then opt in with `software-3d` and leave out frame times and smooth playback). `BROWSER=webkit npm test` runs Playwright's WebKit (`npx playwright-core install webkit`). Its Linux build passes 13 of the 18, phone tilt included; it plays video through GStreamer, unlike Safari, and draws WebGL in software while reporting "Apple GPU". Of the other five, two need frame-exact seeking (a seek landing exactly on a frame's time shows the frame before it, while `requestVideoFrameCallback` reports the time asked for), two need a GPU's speed, and in one its download never runs dry.
