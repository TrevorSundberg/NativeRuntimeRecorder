import { DepthVideoElement } from "./element.js";

export { DepthVideoElement } from "./element.js";
export { DepthTrack, depthFormat } from "./depth-track.js";
export { DepthRenderer } from "./renderer.js";
export { camera, defaults, motion, offset, project, reach, steps, type Camera, type DepthViewSettings } from "./settings.js";
export { readWebM, type WebMFrame, type WebMVideo } from "./webm.js";

/** Registers <depth-video> (once; importing this module does it). */
export function define(name = "depth-video"): void {
  if (!customElements.get(name)) customElements.define(name, name === "depth-video" ? DepthVideoElement : class extends DepthVideoElement {});
}

if (typeof customElements !== "undefined") define();

declare global {
  interface HTMLElementTagNameMap { "depth-video": DepthVideoElement }
}
