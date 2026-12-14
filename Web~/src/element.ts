import { DepthTrack } from "./depth-track.js";
import { DepthRenderer } from "./renderer.js";
import { attributes, defaults, motion, type DepthViewSettings } from "./settings.js";
import { TiltInput } from "./tilt.js";

const style = `
:host { display: block; position: relative; }
:host([hidden]) { display: none; }
canvas { position: absolute; z-index: 0; pointer-events: none; display: none; }
::slotted(video), video { position: relative; z-index: 1; }
video { display: block; width: 100%; height: 100%; }
button {
  position: absolute; z-index: 2; display: none; margin: 0; padding: 0 9px; height: 28px; min-width: 36px;
  font: 600 13px/28px system-ui, sans-serif; letter-spacing: .02em; color: rgba(255, 255, 255, .72);
  background: rgba(16, 18, 22, .55); border: 1px solid rgba(255, 255, 255, .22); border-radius: 7px; cursor: pointer;
  backdrop-filter: blur(4px); transition: opacity .2s, color .2s, border-color .2s; opacity: .8;
}
button:hover, button:focus-visible { opacity: 1; }
button[aria-pressed="true"] { color: #fff; border-color: rgba(96, 165, 250, .95); }
`;

/** Picture rectangles and sizes are in CSS pixels relative to the element unless noted. */
type Rect = { left: number; top: number; width: number; height: number };

/**
 * &lt;depth-video&gt;: a video that turns in 3D with the pointer (or with a phone's motion), using the depth video a Native
 * Runtime Recorder recording was saved with. Wrap a &lt;video&gt; to keep it and its controls as they are:
 *
 *   &lt;depth-video depth-src="clip.depth.webm"&gt;&lt;video controls src="clip.webm"&gt;&lt;/video&gt;&lt;/depth-video&gt;
 *
 * or give src (and controls, autoplay, muted, loop, playsinline, poster, preload) to the element for a video of its own.
 * depth-src="auto" looks for Name.depth.webm beside Name.webm. Without a depth video (or WebCodecs), it is a plain video.
 * A 3D button, on by default, appears only when there is depth. Straight on, the picture is the video itself, untouched;
 * while turned, a WebGL canvas behind the video draws the view and the video's own picture is moved out of sight, so its
 * controls stay. Settings are attributes (max-angle, field-of-view, depth-scale, focus, smoothing, edge-blur, filter-radius,
 * color-weight, edge-threshold, tilt-range) or the settings property; see DepthViewSettings.
 */
export class DepthVideoElement extends HTMLElement {
  static get observedAttributes(): string[] {
    return ["depth-src", "src", "3d", "no-toggle", "software-3d", ...Object.keys(attributes), ...mirrored];
  }

  /** Current settings; assign a partial object to change some. */
  readonly settings: DepthViewSettings = { ...defaults };
  private readonly root: ShadowRoot;
  private readonly canvas: HTMLCanvasElement;
  private readonly toggle: HTMLButtonElement;
  private ownVideo: HTMLVideoElement | null = null;
  private videoElement: HTMLVideoElement | null = null;
  private track: DepthTrack | null = null;
  private renderer: DepthRenderer | null = null;
  private listening = false;
  private loading: AbortController | null = null;
  private loadedFrom = "";
  private enabled = true;
  private readonly tiltInput: TiltInput;
  private tilt = [0, 0];
  private targetOverride: [number, number] | null = null;
  private frameHandle = 0;
  private videoFrameHandle = 0;
  private lastTick = 0;

  private uploadedTime = -1;
  // The video's currentTime when its picture was last uploaded outside the presented-frame callback.
  private uploadedAt = -1;
  private colorReady = false;
  private depthIndex = -1;
  private active = false;
  private savedStyle: { objectPosition: string; background: string } | null = null;
  private background: [number, number, number] = [0, 0, 0];
  private readonly resize = new ResizeObserver(() => this.layout());
  private readonly childObserver = new MutationObserver(() => this.attachVideo());
  private stats = { frames: 0, drawMs: 0 };
  private depthPending = false;
  private held = false;
  private missingSince = 0;

  constructor() {
    super();
    this.root = this.attachShadow({ mode: "open" });
    this.root.innerHTML = `<style>${style}</style><canvas part="canvas"></canvas><slot></slot><button part="toggle" type="button" aria-pressed="true" title="3D view">3D</button>`;
    this.canvas = this.root.querySelector("canvas")!;
    this.toggle = this.root.querySelector("button")!;
    this.toggle.addEventListener("click", event => { event.stopPropagation(); this.depth3D = !this.depth3D; });
    this.tiltInput = new TiltInput(this, () => this.pictureClientRect(), () => this.wake());
  }

  /** The video shown: the wrapped one, or the element's own. */
  get video(): HTMLVideoElement | null { return this.videoElement; }
  /** A depth video is loaded and decodable, so the 3D view is available. */
  get hasDepth(): boolean { return this.track !== null; }
  /** Show the 3D view when there is depth (the default; the 3D button toggles it). */
  get depth3D(): boolean { return this.enabled; }
  set depth3D(value: boolean) {
    if (this.enabled === value) return;
    this.enabled = value;
    this.toggle.setAttribute("aria-pressed", String(value));
    if (!value) this.release();
    else if (this.depthPending) this.hold();
    else {
      if (this.track) this.prepare();
      if (this.videoElement) this.requestVideoFrames(this.videoElement);
    }
    this.dispatchEvent(new Event("depth3dchange"));
    this.wake();
  }
  /** Overrides the pointer and motion: where to turn, -1 to 1 on each axis (+x right, +y up); null returns control to them. */
  get tiltTarget(): [number, number] | null { return this.targetOverride; }
  set tiltTarget(value: [number, number] | null) { this.targetOverride = value; this.wake(); }
  /**
   * Playback is held (paused here, resumed when it arrives) because the 3D view lacks the depth it needs: the depth video is
   * still loading, or the presented frame's depth is still decoding. The element has a `waiting` attribute meanwhile.
   */
  get waitingForDepth(): boolean { return this.held; }
  /** The current, smoothed turn. At zero the picture is the video itself. */
  get currentTilt(): [number, number] { return [this.tilt[0], this.tilt[1]]; }
  /** Frames drawn in 3D and the average time to issue each (milliseconds of main-thread work). */
  get renderStats(): { frames: number; averageMs: number } {
    return { frames: this.stats.frames, averageMs: this.stats.frames ? this.stats.drawMs / this.stats.frames : 0 };
  }

  configure(settings: Partial<DepthViewSettings>): void { Object.assign(this.settings, settings); this.wake(); }

  connectedCallback(): void {
    this.childObserver.observe(this, { childList: true });
    this.tiltInput.connect();
    this.attachVideo();
    document.addEventListener("fullscreenchange", this.fullscreenChanged);
    document.addEventListener("webkitfullscreenchange", this.fullscreenChanged);
  }

  disconnectedCallback(): void {
    this.childObserver.disconnect();
    this.tiltInput.disconnect();
    document.removeEventListener("fullscreenchange", this.fullscreenChanged);
    document.removeEventListener("webkitfullscreenchange", this.fullscreenChanged);
    this.detachVideo();
    this.unload();
    this.renderer?.dispose();
    this.renderer = null;
  }

  attributeChangedCallback(name: string, _old: string | null, value: string | null): void {
    const setting = attributes[name];
    if (setting) {
      const number = value === null ? defaults[setting] : Number(value);
      this.settings[setting] = Number.isFinite(number) ? number : defaults[setting];
      this.tiltInput.range = this.settings.tiltRange;
      this.wake();
    } else if (name === "3d") this.depth3D = value !== "off" && value !== "false";
    else if (name === "no-toggle") this.updateToggle();
    else if (name === "software-3d") { this.unload(); this.loadDepth(); }
    else if (name === "depth-src" || name === "src") { this.syncOwnVideo(); this.loadDepth(); }
    else if (mirrored.includes(name)) this.syncOwnVideo();
  }

  // The wrapped <video> (a direct child), or one of the element's own from its src attribute.
  private attachVideo(): void {
    const wrapped = Array.from(this.children).find((node): node is HTMLVideoElement => node instanceof HTMLVideoElement) ?? null;
    if (!wrapped && this.hasAttribute("src") && !this.ownVideo) {
      this.ownVideo = document.createElement("video");
      this.root.insertBefore(this.ownVideo, this.toggle);
      this.syncOwnVideo();
    }
    if (wrapped && this.ownVideo) { this.ownVideo.remove(); this.ownVideo = null; }
    const video = wrapped ?? this.ownVideo;
    if (video === this.videoElement) return;
    this.detachVideo();
    this.videoElement = video;
    if (!video) return;
    video.addEventListener("loadedmetadata", this.videoChanged);
    video.addEventListener("emptied", this.videoChanged);
    video.addEventListener("seeked", this.wakeForFrame);
    video.addEventListener("play", this.played);
    this.resize.observe(video);
    this.resize.observe(this);
    this.loadDepth();
    this.layout();
  }


  private detachVideo(): void {
    const video = this.videoElement;
    if (!video) return;
    this.show(false);
    video.removeEventListener("loadedmetadata", this.videoChanged);
    video.removeEventListener("emptied", this.videoChanged);
    video.removeEventListener("seeked", this.wakeForFrame);
    video.removeEventListener("play", this.played);
    this.release();
    if (this.videoFrameHandle && "cancelVideoFrameCallback" in video) video.cancelVideoFrameCallback(this.videoFrameHandle);
    this.videoFrameHandle = 0;
    this.resize.disconnect();
    this.videoElement = null;
  }

  private syncOwnVideo(): void {
    const video = this.ownVideo;
    if (!video) return;
    for (const name of mirrored) {
      const value = this.getAttribute(name);
      if (value === null) video.removeAttribute(name); else video.setAttribute(name, value);
    }
    if (this.hasAttribute("muted")) video.muted = true;
  }

  private readonly videoChanged = () => { this.uploadedTime = this.uploadedAt = -1; this.colorReady = false; this.loadDepth(); this.layout(); this.wake(); };
  private readonly wakeForFrame = () => this.wake();
  // Playing before the depth video arrived: wait for it, so the 3D view never starts late or out of step.
  private readonly played = () => {
    if (this.depthPending && this.enabled) this.hold();
    else if (this.videoElement) this.requestVideoFrames(this.videoElement);
    this.wake();
  };
  private readonly fullscreenChanged = () => this.wake();

  private depthUrl(): string | null {
    const value = this.getAttribute("depth-src");
    if (!value) return null;
    if (value !== "auto") return new URL(value, document.baseURI).href;
    const source = this.videoElement?.currentSrc || this.videoElement?.src || this.getAttribute("src");
    if (!source) return null;
    const url = new URL(source, document.baseURI);
    if (!/\.webm$/i.test(url.pathname)) return null;
    url.pathname = url.pathname.replace(/\.webm$/i, ".depth.webm");
    return url.href;
  }

  private loadDepth(): void {
    const url = this.depthUrl();
    if (url === this.loadedFrom) return;
    this.unload();
    this.loadedFrom = url ?? "";
    if (!url) return;
    // Without a GPU to draw it, the 3D view is not offered: a plain video, as without WebGL.
    const unsupported = DepthRenderer.unsupported(this.hasAttribute("software-3d"));
    if (unsupported) { console.info("<depth-video>: playing without 3D:", unsupported); return; }
    const loading = this.loading = new AbortController();
    this.depthPending = true;
    if (this.enabled) this.hold();
    DepthTrack.load(url, loading.signal).then(track => {
      if (loading.signal.aborted) { track.close(); return; }
      this.depthPending = false;
      this.track = track;
      track.onframe = () => this.wake();
      this.depthIndex = -1;
      if (this.enabled) this.prepare();
      if (this.videoElement) this.requestVideoFrames(this.videoElement);
      this.updateToggle();
      this.dispatchEvent(new Event("depthchange"));
      this.release();
      this.wake();
    }, error => {
      if (loading.signal.aborted) return;
      this.depthPending = false;
      this.release();
      console.info("<depth-video>: playing without 3D:", error instanceof Error ? error.message : error);
    });
  }

  private unload(): void {
    this.loading?.abort();
    this.loading = null;
    this.depthPending = false;
    this.release();
    this.loadedFrom = "";
    const had = this.track !== null;
    this.track?.close();
    this.track = null;
    this.show(false);
    this.updateToggle();
    if (had) this.dispatchEvent(new Event("depthchange"));
  }

  private updateToggle(): void {
    this.toggle.style.display = this.track && !this.hasAttribute("no-toggle") ? "block" : "none";
  }

  // The picture's rectangle in the video element (object-fit: contain, the default), in CSS pixels relative to this element.
  private picture(): Rect | null {
    const video = this.videoElement;
    if (!video || !video.videoWidth || !video.videoHeight) return null;
    const box: Rect = { left: video.offsetLeft, top: video.offsetTop, width: video.clientWidth, height: video.clientHeight };
    if (video.offsetParent !== this && video.parentNode !== this.root) {
      const host = this.getBoundingClientRect(), own = video.getBoundingClientRect();
      box.left = own.left - host.left + video.clientLeft; box.top = own.top - host.top + video.clientTop;
    }
    const scale = Math.min(box.width / video.videoWidth, box.height / video.videoHeight);
    const width = video.videoWidth * scale, height = video.videoHeight * scale;
    return { left: box.left + (box.width - width) / 2, top: box.top + (box.height - height) / 2, width, height };
  }

  private pictureClientRect(): DOMRect | null {
    const picture = this.picture();
    if (!picture) return null;
    const host = this.getBoundingClientRect();
    return new DOMRect(host.left + picture.left, host.top + picture.top, picture.width, picture.height);
  }

  private layout(): void {
    const video = this.videoElement;
    if (!video) return;
    const style = this.canvas.style;
    const box = video.getBoundingClientRect(), host = this.getBoundingClientRect();
    style.left = `${box.left - host.left}px`; style.top = `${box.top - host.top}px`;
    style.width = `${box.width}px`; style.height = `${box.height}px`;
    const picture = this.picture();
    this.toggle.style.left = `${(picture?.left ?? 0) + 10}px`;
    this.toggle.style.top = `${(picture?.top ?? 0) + 10}px`;
    this.wake();
  }

  /** Runs the animation loop until the view is straight on and still. */
  private wake(): void {
    if (!this.frameHandle && this.isConnected) { this.lastTick = performance.now(); this.frameHandle = requestAnimationFrame(this.tick); }
  }

  private readonly tick = (now: number) => {
    this.frameHandle = 0;
    const video = this.videoElement, track = this.track;
    const elapsed = Math.min(0.1, (now - this.lastTick) / 1000);
    this.lastTick = now;
    const fullscreen = (document.fullscreenElement ?? (document as unknown as { webkitFullscreenElement?: Element }).webkitFullscreenElement) === video
      || (video as unknown as { webkitDisplayingFullscreen?: boolean } | null)?.webkitDisplayingFullscreen === true;
    const available = !!video && !!track && this.enabled && !fullscreen && video.videoWidth > 0 && !(this.renderer?.contextLost ?? false);
    const target = available ? this.targetOverride ?? [this.tiltInput.x, this.tiltInput.y] : [0, 0];
    const follow = this.settings.smoothing > 0 ? 1 - Math.exp(-elapsed / this.settings.smoothing) : 1;
    for (let i = 0; i < 2; ++i) {
      this.tilt[i] += (target[i] - this.tilt[i]) * follow;
      if (Math.abs(this.tilt[i] - target[i]) < 1e-4) this.tilt[i] = target[i];
    }
    const settled = this.tilt[0] === target[0] && this.tilt[1] === target[1];
    const picture = this.picture();
    // Nothing moving by a quarter of a displayed pixel: straight on, the video itself.
    const turned = available && !!picture && motion(this.settings, this.tilt[0], this.tilt[1], video!.videoWidth / video!.videoHeight) * picture.height >= 0.25;
    if (turned) this.show(this.draw(video!, track!, picture!));
    else this.show(false);
    // Keep running while turning, and while turned during playback (new frames).
    if (!settled || (this.active && !video!.paused) || (turned && !this.active)) this.wake();
  };

  // The WebGL view, created when the depth video arrives so its shaders compile in the background before the first turn
  // (where the browser can). Null, after unloading, when WebGL fails.
  private prepare(): DepthRenderer | null {
    if (!this.renderer) {
      try { this.renderer = new DepthRenderer(this.canvas); }
      catch (error) { console.info("<depth-video>: playing without 3D:", error); this.unload(); return null; }
      if (!this.listening) {
        this.listening = true;
        this.canvas.addEventListener("webglcontextlost", event => event.preventDefault());
        this.canvas.addEventListener("webglcontextrestored", () => { this.renderer = null; this.colorReady = false; this.depthIndex = -1; this.prepare(); this.wake(); });
      }
    }
    return this.renderer;
  }

  private draw(video: HTMLVideoElement, track: DepthTrack, picture: Rect): boolean {
    const renderer = this.prepare();
    if (!renderer) return false;
    // Until its shaders are compiled the picture itself shows, and playback goes on: it is not waiting for depth.
    let ready: boolean;
    try { ready = renderer.ready; }
    catch (error) { console.info("<depth-video>: playing without 3D:", error); this.unload(); return false; }
    if (!ready) { this.wake(); return false; }
    this.requestVideoFrames(video);
    // The color frame normally arrives with its exact media time from the presented-frame callback. Until then (and in
    // browsers without one), the current frame at the current time.
    if (!this.colorReady || (!this.videoFrameHandle && video.currentTime !== this.uploadedAt)) {
      if (video.readyState < 2) return this.active;
      this.uploadColor(renderer, video, video.currentTime);
      this.uploadedAt = video.currentTime;
    }
    // Drawn only with the matching depth frame. Until it is decoded playback is held; a frame behind, the last view stays,
    // and further (after a seek) the video shows its own picture.
    const index = track.indexAt(this.uploadedTime);
    const plane = track.plane(index);
    if (!plane) {
      track.request(index);
      // A frame after the one drawn keeps that view (whole, a frame behind) for a moment before playback is held; anything
      // else shows the video's own picture, held until its depth is ready.
      const next = this.active && this.depthIndex >= 0 && index >= this.depthIndex && index - this.depthIndex <= 1;
      const now = performance.now();
      if (!this.missingSince) this.missingSince = now;
      if (!next || now - this.missingSince > 100) this.hold(); else this.wake();
      return next;
    }
    this.missingSince = 0;
    this.release();
    if (index !== this.depthIndex) { renderer.setDepth(plane, track.width, track.height); this.depthIndex = index; track.request(index); }
    const ratio = window.devicePixelRatio || 1;
    const box = video.getBoundingClientRect();
    const width = Math.max(1, Math.round(box.width * ratio)), height = Math.max(1, Math.round(box.height * ratio));
    if (this.canvas.width !== width || this.canvas.height !== height) { this.canvas.width = width; this.canvas.height = height; }
    const host = this.getBoundingClientRect();
    const left = (picture.left - (box.left - host.left)) * ratio, top = (picture.top - (box.top - host.top)) * ratio;
    const rect: [number, number, number, number] = [Math.round(left), Math.round(height - top - picture.height * ratio), Math.round(picture.width * ratio), Math.round(picture.height * ratio)];
    const started = performance.now();
    renderer.draw(this.settings, [this.tilt[0], this.tilt[1]], rect, this.background);
    this.stats.frames++; this.stats.drawMs += performance.now() - started;
    return true;
  }

  // Holds playback while the 3D view lacks depth (see waitingForDepth), and resumes it once it has.
  private hold(): void {
    const video = this.videoElement;
    if (this.held || !video || video.paused || video.ended) return;
    this.held = true;
    this.setAttribute("waiting", "");
    video.pause();
  }

  private release(): void {
    if (!this.held) return;
    this.held = false;
    this.removeAttribute("waiting");
    const video = this.videoElement;
    if (video?.paused) void video.play().catch(() => undefined);
  }

  // Follows the presented frames: during this callback the video shows exactly the frame at metadata.mediaTime, so the
  // color is taken here and paired with the depth frame for that time. Straight on, the depth decoder still follows (only
  // the small depth video is decoded), so turning during playback starts with the frame's depth instead of waiting for it.
  private requestVideoFrames(video: HTMLVideoElement): void {
    if (this.videoFrameHandle || !this.track || !this.enabled || !("requestVideoFrameCallback" in video)) return;
    const next = (_now: number, metadata: VideoFrameCallbackMetadata) => {
      this.videoFrameHandle = 0;
      const track = this.track;
      if (video !== this.videoElement || !track || !this.enabled) return;
      track.request(track.indexAt(metadata.mediaTime));
      if (this.active && this.renderer && !this.renderer.contextLost) {
        this.uploadColor(this.renderer, video, metadata.mediaTime);
        this.wake();
      }
      this.videoFrameHandle = video.requestVideoFrameCallback(next);
    };
    this.videoFrameHandle = video.requestVideoFrameCallback(next);
  }

  // Uploads the video's current picture and the media time it shows. A snapshot of the frame (VideoFrame) carries its own
  // time, so the picture is paired with its own depth even when the video presented a later frame after that time was
  // reported (a busy page); without one, the time given.
  private uploadColor(renderer: DepthRenderer, video: HTMLVideoElement, time: number): void {
    let frame: VideoFrame | undefined;
    try { frame = typeof VideoFrame === "function" ? new VideoFrame(video) : undefined; } catch { frame = undefined; }
    try {
      if (frame) { renderer.setColor(frame, video.videoWidth, video.videoHeight); time = frame.timestamp / 1e6; }
      else renderer.setColor(video, video.videoWidth, video.videoHeight);
    } catch {
      // WebGL that cannot take a VideoFrame: the video itself.
      renderer.setColor(video, video.videoWidth, video.videoHeight);
    } finally { frame?.close(); }
    this.uploadedTime = time; this.colorReady = true;
  }

  // Shows the 3D canvas in place of the video's picture, or the video's own picture.
  private show(turned: boolean): void {
    const video = this.videoElement;
    if (turned === this.active || !video) { if (!video) this.active = false; return; }
    this.active = turned;
    if (turned) {
      const computed = getComputedStyle(video);
      this.background = parseColor(computed.backgroundColor) ?? [0, 0, 0];
      this.savedStyle = { objectPosition: video.style.getPropertyValue("object-position"), background: video.style.getPropertyValue("background") };
      // The picture moves out of sight; the controls stay. The canvas behind shows through the transparent video.
      video.style.setProperty("object-position", "-100000px 0", "important");
      video.style.setProperty("background", "transparent", "important");
      this.canvas.style.display = "block";
    } else {
      this.canvas.style.display = "none";
      // The video moves on while shown flat; the next turn starts from its current frame.
      this.colorReady = false;
      const saved = this.savedStyle;
      video.style.removeProperty("object-position");
      video.style.removeProperty("background");
      if (saved?.objectPosition) video.style.setProperty("object-position", saved.objectPosition);
      if (saved?.background) video.style.setProperty("background", saved.background);
      this.savedStyle = null;
    }
  }
}

// Attributes passed to the element's own video.
const mirrored = ["src", "poster", "controls", "autoplay", "muted", "loop", "playsinline", "preload", "crossorigin"];

function parseColor(value: string): [number, number, number] | null {
  const match = /rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,\s/]+([\d.]+))?/.exec(value);
  if (!match || match[4] === "0") return null;
  return [Number(match[1]) / 255, Number(match[2]) / 255, Number(match[3]) / 255];
}
