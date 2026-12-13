import { readWebM, type WebMFrame } from "./webm.js";

/** The depth encoding written by Native Runtime Recorder (see DepthVideo in the Unity package). */
export const depthFormat = "log-distance-v1";

const lookahead = 4;

/**
 * A recording's depth video, decoded with WebCodecs frame by frame as the color video presents its frames: it has no clock
 * of its own, so it cannot drift from the picture. The whole file (a small fraction of the recording's size) is read
 * first, so it never waits on the network while playing.
 */
export class DepthTrack {
  readonly width: number;
  readonly height: number;
  readonly near: number;
  readonly far: number;
  /** Called when a requested frame finished decoding. */
  onframe: (() => void) | null = null;
  private readonly frames: WebMFrame[];
  private readonly index = new Map<number, number>();
  private readonly config: VideoDecoderConfig;
  private decoder: VideoDecoder;
  private readonly planes = new Map<number, Uint8Array>();
  private readonly pending = new Set<number>();
  private nextToSend = 0;
  private wanted = -1;
  private scratch = new Uint8Array(0);
  private closed = false;
  private failures = 0;

  private constructor(width: number, height: number, near: number, far: number, frames: WebMFrame[], config: VideoDecoderConfig) {
    this.width = width; this.height = height; this.near = near; this.far = far; this.frames = frames; this.config = config;
    frames.forEach((frame, i) => this.index.set(frame.timestamp, i));
    this.decoder = this.createDecoder();
    // The opening frames are decoded now and kept: playback starts, and a loop returns, without waiting for them.
    this.request(0);
  }

  /** Whether this browser can decode depth videos (WebCodecs with VP9). */
  static async supported(width = 640, height = 360): Promise<boolean> {
    if (typeof VideoDecoder === "undefined" || typeof EncodedVideoChunk === "undefined") return false;
    try { return (await VideoDecoder.isConfigSupported(DepthTrack.configFor(width, height))).supported === true; }
    catch { return false; }
  }

  /** Loads and checks a depth video. Rejects when it is missing, unreadable or undecodable here. */
  static async load(url: string, signal?: AbortSignal): Promise<DepthTrack> {
    const response = await fetch(url, { signal, credentials: "same-origin" });
    if (!response.ok) throw new Error(`Depth video unavailable (HTTP ${response.status}).`);
    return DepthTrack.from(await response.arrayBuffer());
  }

  static async from(bytes: ArrayBuffer | Uint8Array): Promise<DepthTrack> {
    const video = readWebM(bytes);
    if (video.codec !== "V_VP9") throw new Error("The depth video is not VP9.");
    const format = video.tags.get("DEPTH_FORMAT");
    if (format !== depthFormat) throw new Error(`Unknown depth format: ${format ?? "none"}.`);
    const config = DepthTrack.configFor(video.width, video.height);
    if (!(await DepthTrack.supported(video.width, video.height))) throw new Error("This browser cannot decode VP9 with WebCodecs.");
    return new DepthTrack(video.width, video.height, Number(video.tags.get("DEPTH_NEAR")), Number(video.tags.get("DEPTH_FAR")), video.frames, config);
  }

  private static configFor(width: number, height: number): VideoDecoderConfig {
    // Profile 0, level 4.1, 8-bit. Software decoding keeps frames readable on every platform, and depth frames are small.
    return { codec: "vp09.00.41.08", codedWidth: width, codedHeight: height, hardwareAcceleration: "prefer-software", optimizeForLatency: true };
  }

  get frameCount(): number { return this.frames.length; }

  /** The frame shown at a time (seconds) of the recording: the last that starts at or before it. */
  indexAt(time: number): number {
    const frames = this.frames;
    let low = 0, high = frames.length - 1;
    // Half a millisecond of tolerance: media times are rounded differently by different browsers.
    const target = time + 0.0005;
    if (target < frames[0].time) return 0;
    while (low < high) {
      const middle = (low + high + 1) >> 1;
      if (frames[middle].time <= target) low = middle; else high = middle - 1;
    }
    return low;
  }

  /** The decoded luma plane of a frame (width x height bytes, rows top-down), or undefined until it is decoded. */
  plane(index: number): Uint8Array | undefined { return this.planes.get(index); }

  /** Starts decoding a frame (and the few after it) unless it is decoded or on its way; onframe tells when it is. */
  request(index: number): void {
    if (this.closed) return;
    index = Math.max(0, Math.min(this.frames.length - 1, index));
    this.wanted = index;
    // Keep the wanted frame and those ahead of it, and the opening frames.
    for (const kept of this.planes.keys()) if (kept > lookahead && (kept < index - 1 || kept > index + lookahead + 2)) this.planes.delete(kept);
    if (this.decoder.state === "closed") this.restart();
    let start = this.nextToSend;
    const key = this.keyAtOrBefore(index);
    // Back to a frame sent earlier (a seek or a loop; a kept opening frame still needs the decoder back there for the frames
    // after it), or past a keyframe beyond what was sent: decode from that frame's keyframe.
    const back = index < this.nextToSend - lookahead - 2 || (index < this.nextToSend && !this.planes.has(index) && !this.pending.has(index));
    if (back || key > this.nextToSend) { this.restart(); start = key; }
    const end = Math.min(this.frames.length - 1, index + lookahead);
    for (let i = start; i <= end; ++i) {
      const frame = this.frames[i];
      this.pending.add(i);
      this.decoder.decode(new EncodedVideoChunk({ type: frame.key ? "key" : "delta", timestamp: frame.timestamp, data: frame.data }));
    }
    this.nextToSend = Math.max(this.nextToSend, end + 1);
  }

  close(): void {
    this.closed = true;
    this.planes.clear();
    if (this.decoder.state !== "closed") this.decoder.close();
  }

  private keyAtOrBefore(index: number): number {
    while (index > 0 && !this.frames[index].key) --index;
    return index;
  }

  private restart(): void {
    if (this.decoder.state !== "closed") this.decoder.close();
    this.pending.clear();
    this.decoder = this.createDecoder();
    this.nextToSend = 0;
  }

  private createDecoder(): VideoDecoder {
    const decoder = new VideoDecoder({
      output: frame => void this.receive(frame, decoder),
      error: error => {
        // A decoder that failed is closed; the next request starts a new one from a keyframe, a few times at most.
        if (++this.failures > 3) { console.warn("Depth video decoding failed:", error); this.close(); }
      },
    });
    decoder.configure(this.config);
    return decoder;
  }

  private async receive(frame: VideoFrame, decoder: VideoDecoder): Promise<void> {
    try {
      const index = this.index.get(frame.timestamp);
      if (index === undefined || decoder !== this.decoder || this.closed) return;
      this.pending.delete(index);
      if (index < this.wanted - 1 || index > this.wanted + lookahead + 2) return;
      const size = frame.allocationSize();
      if (this.scratch.length < size) this.scratch = new Uint8Array(size);
      const layout = await frame.copyTo(this.scratch);
      if (decoder !== this.decoder || this.closed) return;
      // The first plane is luma in every 8-bit layout (I420, NV12 and their alpha forms).
      const { offset, stride } = layout[0];
      const plane = new Uint8Array(this.width * this.height);
      for (let row = 0; row < this.height; ++row) plane.set(this.scratch.subarray(offset + row * stride, offset + row * stride + this.width), row * this.width);
      this.planes.set(index, plane);
      this.failures = 0;
      if (index === this.wanted) this.onframe?.();
    } finally {
      frame.close();
    }
  }
}
