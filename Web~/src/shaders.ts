// WebGL 1 (GLSL ES 1.00) shaders for the 3D view. Kept identical to the Unity player's shader
// (Runtime/Resources/NativeRuntimeRecorderDepthView.shader): change both together. Texture coordinates here start at the
// picture's top-left; the Unity shader's start at its bottom-left, so its Y offsets have the opposite sign.

/** Draws one full-viewport quad. flip: 1 for the screen, -1 for textures read back by later passes (rows top-down). */
export const vertex = `
attribute vec2 a_position;
uniform float u_flip;
varying vec2 v_uv;
void main() {
  v_uv = vec2(a_position.x * 0.5 + 0.5, 0.5 - a_position.y * 0.5 * u_flip);
  gl_Position = vec4(a_position, 0.0, 1.0);
}`;

const precision = `
#ifdef GL_FRAGMENT_PRECISION_HIGH
precision highp float;
#else
precision mediump float;
#endif
`;

/**
 * Once per video frame: the depth video is smaller and lossy, so each depth sample is rebuilt at color resolution as a joint
 * bilateral filter of its neighbours, weighted by how close their color is to the pixel's. Depth edges snap to color edges
 * and compression noise smooths out. Output: depth (0 far, 1 near) = R + B / 255, G = 1 where depth is known.
 */
export const refine = precision + `
uniform sampler2D u_color, u_depth;
uniform vec2 u_depthTexel;
uniform float u_filterRadius, u_colorWeight, u_focus;
varying vec2 v_uv;
void main() {
  vec3 center = texture2D(u_color, v_uv).rgb;
  float sum = 0.0, weight = 0.0;
  for (int y = -1; y <= 1; ++y)
  for (int x = -1; x <= 1; ++x) {
    vec2 tap = v_uv + vec2(float(x), float(y)) * u_depthTexel * u_filterRadius;
    float luma = (texture2D(u_depth, tap).r * 255.0 - 16.0) / 219.0;
    vec3 difference = texture2D(u_color, tap).rgb - center;
    float w = (x == 0 ? 1.0 : 0.6) * (y == 0 ? 1.0 : 0.6) * exp(-dot(difference, difference) * u_colorWeight) * step(8.0 / 219.0, luma);
    sum += w * clamp((luma * 219.0 - 16.0) / 203.0, 0.0, 1.0);
    weight += w;
  }
  float depth = weight > 1e-4 ? sum / weight : u_focus, high = floor(depth * 255.0) / 255.0;
  gl_FragColor = vec4(high, weight > 1e-4 ? 1.0 : 0.0, (depth - high) * 255.0, 1.0);
}`;

/**
 * Each displayed frame: the picture is a relief whose height is (depth - focus) * depthScale frame heights, turned by small
 * angles. A point at depth v moves by (v - focus) * offset on screen, so each output pixel searches its ray, nearest depth
 * first, for the surface that lands on it. Samples beyond the frame mirror back inside and blur with their distance
 * outside, so turning never reveals an empty edge.
 */
export const view = precision + `
uniform sampler2D u_color, u_refined;
uniform vec2 u_offset;
uniform float u_focus, u_steps, u_edgeBlur, u_aspect;
varying vec2 v_uv;
vec2 mirror(vec2 uv) { vec2 t = uv + 1.0; return abs(t - 2.0 * floor(t * 0.5) - 1.0); }
float depthAt(vec2 uv) {
  vec3 refined = texture2D(u_refined, mirror(uv)).rgb;
  return mix(u_focus, refined.r + refined.b / 255.0, refined.g);
}
vec4 colorAt(vec2 uv) { return texture2D(u_color, mirror(uv)); }
void main() {
  vec2 p = v_uv, hit = p;
  float previousHeight = 0.0, previousDepth = 1.0;
  for (int i = 0; i < 64; ++i) {
    if (float(i) >= u_steps) break;
    float depth = 1.0 - float(i) / (u_steps - 1.0);
    vec2 s = p - (depth - u_focus) * u_offset;
    float height = depthAt(s) - depth;
    if (height >= 0.0) {
      float t = i == 0 ? 0.0 : previousHeight / (previousHeight - height);
      hit = p - (mix(previousDepth, depth, t) - u_focus) * u_offset;
      break;
    }
    previousHeight = height; previousDepth = depth;
    hit = s;
  }
  vec2 outside = max(max(-hit, hit - 1.0), 0.0) * vec2(u_aspect, 1.0);
  float radius = length(outside) * u_edgeBlur;
  vec4 color = colorAt(hit);
  if (radius > 1e-4) {
    vec2 r = radius * vec2(1.0 / u_aspect, 1.0);
    color += colorAt(hit + r * vec2(0.5, 0.0)) + colorAt(hit - r * vec2(0.5, 0.0))
      + colorAt(hit + r * vec2(0.0, 0.5)) + colorAt(hit - r * vec2(0.0, 0.5))
      + colorAt(hit + r * vec2(0.7071, 0.7071)) + colorAt(hit - r * vec2(0.7071, 0.7071))
      + colorAt(hit + r * vec2(0.7071, -0.7071)) + colorAt(hit - r * vec2(0.7071, -0.7071));
    color /= 9.0;
  }
  gl_FragColor = vec4(color.rgb, 1.0);
}`;
