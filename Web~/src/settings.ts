// How the 3D view looks and moves. The same settings, defaults and math as the Unity player's DepthViewSettings
// (Runtime/DepthViewSettings.cs): change both together.

export interface DepthViewSettings {
  /** Degrees the view turns at full tilt (the pointer at the picture's edge). */
  maxAngle: number;
  /** Thickness of the scene, in frame heights, between the nearest and farthest recorded depth. 0 is flat. */
  depthScale: number;
  /** The depth that stays still while turning: 0 is the far distance, 1 the near one. */
  focus: number;
  /** Seconds the view takes to settle on the pointer (an exponential time constant). 0 follows instantly. */
  smoothing: number;
  /** Blur beyond the frame's edge, as a multiple of the distance outside it. */
  edgeBlur: number;
  /** Spacing, in depth video pixels, of the color-guided filter that cleans up depth compression. 0 turns it off. */
  filterRadius: number;
  /** How strongly color differences keep depth from blending across edges. 0 blurs depth evenly. */
  colorWeight: number;
  /** Most depth steps searched for each pixel; more is sharper at large angles and costs more. */
  maxSteps: number;
  /** Web only: degrees a phone or tablet turns, from where it was held, for full tilt. */
  tiltRange: number;
}

export const defaults: Readonly<DepthViewSettings> = Object.freeze({
  maxAngle: 4, depthScale: 0.5, focus: 0.5, smoothing: 0.12, edgeBlur: 2, filterRadius: 1, colorWeight: 50, maxSteps: 24, tiltRange: 20,
});

/** Attribute names, such as max-angle for maxAngle. */
export const attributes: Record<string, keyof DepthViewSettings> = {
  "max-angle": "maxAngle", "depth-scale": "depthScale", "focus": "focus", "smoothing": "smoothing", "edge-blur": "edgeBlur",
  "filter-radius": "filterRadius", "color-weight": "colorWeight", "max-steps": "maxSteps", "tilt-range": "tiltRange",
};

/**
 * The texture coordinate movement (top-left origin) of a point one unit of depth in front of the focus, for a tilt from -1
 * to 1 on each axis (+x: as if the viewer moved right, +y: up). Nearer points move against the viewer.
 */
export function offset(settings: DepthViewSettings, tiltX: number, tiltY: number, aspect: number): [number, number] {
  const radians = settings.maxAngle * Math.PI / 180;
  return [-settings.depthScale * Math.sin(tiltX * radians) / aspect, settings.depthScale * Math.sin(tiltY * radians)];
}

/** Enough steps to move at most about two pixels per step, the hit between steps being interpolated. */
export function steps(settings: DepthViewSettings, offsetX: number, offsetY: number, width: number, height: number): number {
  const wanted = Math.ceil(Math.max(Math.abs(offsetX) * width, Math.abs(offsetY) * height) / 2) + 2;
  return Math.min(Math.max(wanted, 2), Math.max(2, Math.round(settings.maxSteps)));
}
