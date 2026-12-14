// How the 3D view looks and moves. The same settings, defaults and math as the Unity player's DepthViewSettings
// (Runtime/DepthViewSettings.cs): change both together.

export interface DepthViewSettings {
  /** Degrees the picture turns at full tilt (the pointer at the picture's edge), around the point at the focus depth. */
  maxAngle: number;
  /** Vertical field of view, in degrees, the picture is seen with: wider turns with stronger perspective. */
  fieldOfView: number;
  /** Thickness of the scene, in frame heights, between the nearest and farthest recorded depth. 0 is flat. */
  depthScale: number;
  /** The depth that stays in place while turning: 0 is the far distance, 1 the near one. */
  focus: number;
  /** Seconds the view takes to settle on the pointer (an exponential time constant). 0 follows instantly. */
  smoothing: number;
  /** Blur beyond the frame's edge, as a multiple of the distance outside it. */
  edgeBlur: number;
  /** Spacing, in depth video pixels, of the color-guided filter that cleans up depth compression. 0 turns it off. */
  filterRadius: number;
  /** How strongly color differences keep depth from blending across edges. 0 blurs depth evenly. */
  colorWeight: number;
  /**
   * Depth difference (0-1) within a few pixels that separates a nearer surface from the one behind it. The nearer one keeps
   * a sharp edge, and what it uncovers when turned is filled from the surface behind. Smaller differences (a few pixels of
   * movement at full tilt) stretch smoothly, as do steep but continuous surfaces.
   */
  edgeThreshold: number;
  /** Web only: degrees a phone or tablet turns, from where it was held, for full tilt. */
  tiltRange: number;
  /** @deprecated Ignored: the view is drawn as a mesh, with no steps to search. */
  maxSteps: number;
}

export const defaults: Readonly<DepthViewSettings> = Object.freeze({
  maxAngle: 10, fieldOfView: 40, depthScale: 0.5, focus: 0.5, smoothing: 0.12, edgeBlur: 2, filterRadius: 1, colorWeight: 50,
  edgeThreshold: 0.05, tiltRange: 20, maxSteps: 24,
});

/** Attribute names, such as max-angle for maxAngle. */
export const attributes: Record<string, keyof DepthViewSettings> = {
  "max-angle": "maxAngle", "field-of-view": "fieldOfView", "depth-scale": "depthScale", "focus": "focus", "smoothing": "smoothing",
  "edge-blur": "edgeBlur", "filter-radius": "filterRadius", "color-weight": "colorWeight", "edge-threshold": "edgeThreshold",
  "tilt-range": "tiltRange", "max-steps": "maxSteps",
};

/**
 * The camera the picture is seen through, turned by a tilt from -1 to 1 on each axis (+x: as if the viewer moved right, +y:
 * up). Each pixel is a point at its recorded distance along its own ray, so straight on every point lands on its own pixel;
 * turning orbits the camera around the point at the focus depth in the middle of the picture, so the whole picture turns
 * in perspective and nearer points move against the viewer.
 */
export interface Camera {
  /** Width over height of the picture. */
  aspect: number;
  /** Distance to the focus depth, in frame heights: the frame there is exactly one high. */
  focal: number;
  depthScale: number;
  focus: number;
  cosYaw: number; sinYaw: number; cosPitch: number; sinPitch: number;
}

export function camera(settings: DepthViewSettings, tiltX: number, tiltY: number, aspect: number): Camera {
  const radians = settings.maxAngle * Math.PI / 180, fov = Math.min(Math.max(settings.fieldOfView, 1), 150) * Math.PI / 180;
  return {
    aspect, focal: 0.5 / Math.tan(fov / 2), depthScale: settings.depthScale, focus: settings.focus,
    cosYaw: Math.cos(tiltX * radians), sinYaw: Math.sin(tiltX * radians), cosPitch: Math.cos(tiltY * radians), sinPitch: Math.sin(tiltY * radians),
  };
}

/**
 * Where a point of the picture appears when turned: u and v are its texture coordinates (top-left origin) and depth its
 * recorded depth (0 far, 1 near). Returns its texture coordinates on screen and its distance from the camera. The shaders
 * do the same.
 */
export function project(view: Camera, u: number, v: number, depth: number): [number, number, number] {
  const f = view.focal, z = Math.max(f + (view.focus - depth) * view.depthScale, 0.1 * f);
  let x = (u - 0.5) * view.aspect * z / f, y = (0.5 - v) * z / f, w = z - f;
  [x, w] = [x * view.cosYaw + w * view.sinYaw, w * view.cosYaw - x * view.sinYaw];
  [y, w] = [y * view.cosPitch + w * view.sinPitch, w * view.cosPitch - y * view.sinPitch];
  const distance = Math.max(w + f, 0.05 * f);
  return [x * f / distance / view.aspect + 0.5, 0.5 - y * f / distance, distance];
}

/** The most any point of the picture moves, in frame heights, for a tilt: below a fraction of a pixel it is straight on. */
export function motion(settings: DepthViewSettings, tiltX: number, tiltY: number, aspect: number): number {
  const view = camera(settings, tiltX, tiltY, aspect);
  let most = 0;
  for (const [u, v] of [[0, 0], [1, 0], [0, 1], [1, 1], [0.5, 0.5]]) for (const depth of [0, 1]) {
    const [x, y] = project(view, u, v, depth);
    most = Math.max(most, Math.abs(x - u) * aspect, Math.abs(y - v));
  }
  return most;
}

/** How far, in frame heights, a surface may uncover what is behind it at full tilt: how far to look for it. */
export function reach(settings: DepthViewSettings, aspect: number): number {
  const view = camera(settings, 1, 1, aspect);
  const [nearX, nearY] = project(view, 0.5, 0.5, 1), [farX, farY] = project(view, 0.5, 0.5, 0);
  return Math.hypot((nearX - farX) * aspect, nearY - farY);
}

/**
 * @deprecated The view turns in perspective (see camera and project). The texture coordinate movement of a point one unit
 * of depth in front of the focus, in the middle of the picture.
 */
export function offset(settings: DepthViewSettings, tiltX: number, tiltY: number, aspect: number): [number, number] {
  const [x, y] = project(camera(settings, tiltX, tiltY, aspect), 0.5, 0.5, settings.focus + 1);
  return [x - 0.5, y - 0.5];
}

/** @deprecated The view is drawn as a mesh, with no steps to search: maxSteps, unused. */
export function steps(settings: DepthViewSettings): number {
  return Math.max(2, Math.round(settings.maxSteps));
}
