/**
 * Where the 3D view should turn, -1 to 1 on each axis (+x: as if the viewer moved right, +y: up): from the mouse over the
 * picture, or from turning a phone or tablet relative to how it was held.
 */
export class TiltInput {
  x = 0;
  y = 0;
  /** Degrees of device rotation for full tilt. */
  range = 20;
  private baseline: [number, number] | null = null;
  private lastOrientation = 0;
  private orientationActive = false;
  private permissionAsked = false;

  constructor(private readonly host: HTMLElement, private readonly picture: () => DOMRect | null, private readonly changed: () => void) {}

  connect(): void {
    this.host.addEventListener("pointermove", this.pointerMove);
    this.host.addEventListener("pointerleave", this.pointerLeave);
    this.host.addEventListener("pointerup", this.askPermission);
    window.addEventListener("deviceorientation", this.orientation);
  }

  disconnect(): void {
    this.host.removeEventListener("pointermove", this.pointerMove);
    this.host.removeEventListener("pointerleave", this.pointerLeave);
    this.host.removeEventListener("pointerup", this.askPermission);
    window.removeEventListener("deviceorientation", this.orientation);
    this.baseline = null;
    this.x = this.y = 0;
  }

  private readonly pointerMove = (event: PointerEvent) => {
    // Touch moves scroll and seek; phones turn with the device instead.
    if (event.pointerType === "touch" || this.orientationActive) return;
    const rect = this.picture();
    if (!rect || rect.width <= 0 || rect.height <= 0) return;
    this.x = clamp(((event.clientX - rect.left) / rect.width) * 2 - 1);
    this.y = clamp(1 - ((event.clientY - rect.top) / rect.height) * 2);
    this.changed();
  };

  private readonly pointerLeave = (event: PointerEvent) => {
    if (event.pointerType === "touch" || this.orientationActive) return;
    this.x = this.y = 0;
    this.changed();
  };

  // iOS asks for motion access, and only from a gesture: the first tap on the player.
  private readonly askPermission = () => {
    const request = (DeviceOrientationEvent as unknown as { requestPermission?: () => Promise<string> }).requestPermission;
    if (this.permissionAsked || typeof request !== "function") return;
    this.permissionAsked = true;
    void request.call(DeviceOrientationEvent).catch(() => undefined);
  };

  private readonly orientation = (event: DeviceOrientationEvent) => {
    if (event.beta === null || event.gamma === null) return;
    const now = performance.now();
    const elapsed = Math.min(1, (now - this.lastOrientation) / 1000);
    this.lastOrientation = now;
    this.orientationActive = true;
    const beta = event.beta, gamma = event.gamma;
    // The neutral pose follows slowly how the device is held, so the view drifts back to straight on.
    if (!this.baseline || elapsed >= 1) this.baseline = [beta, gamma];
    else {
      const follow = 1 - Math.exp(-elapsed / 3);
      this.baseline[0] += (beta - this.baseline[0]) * follow;
      this.baseline[1] += (gamma - this.baseline[1]) * follow;
    }
    const forward = (beta - this.baseline[0]) / this.range, sideways = (gamma - this.baseline[1]) / this.range;
    // Portrait: turning about the vertical axis (gamma) is horizontal parallax. Rotated screens swap the axes.
    const angle = (screen.orientation?.angle ?? (window as unknown as { orientation?: number }).orientation ?? 0) as number;
    const [x, y] = angle === 90 ? [-forward, -sideways] : angle === 180 ? [sideways, -forward] : angle === 270 || angle === -90 ? [forward, sideways] : [-sideways, forward];
    this.x = clamp(x); this.y = clamp(y);
    this.changed();
  };
}

function clamp(value: number): number { return Math.max(-1, Math.min(1, value)); }
