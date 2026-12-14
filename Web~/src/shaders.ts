// WebGL 1 (GLSL ES 1.00) shaders for the 3D view. Kept identical to the Unity player's shader
// (Runtime/Resources/NativeRuntimeRecorderDepthView.shader): change both together. Texture coordinates here start at the
// picture's top-left; the Unity shader's start at its bottom-left, so its vertical coordinates are flipped.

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
 * bilateral filter of its neighbours, weighted by how close their color is to the pixel's: compression noise smooths out.
 * Where the neighbours span an edge (a step of more than the edge threshold between two of them: a steep but continuous
 * surface, a floor toward the horizon, changes in smaller steps and stays smooth), the pixel takes the side, nearer or
 * farther, whose colors are like its own, so depth edges land exactly on color edges. A pixel mixing both (an antialiased
 * edge) goes with the nearer side once it holds a tenth of its color, which then keeps its soft edge instead of leaving an
 * outline behind when turned. Where none was recorded (the sky) the depth is u_none: the farthest the frame records, or
 * the focus when it records none at all (blanked), so that it turns in place as a flat picture. Output: depth (0 far,
 * 1 near) = R + B / 255.
 */
export const refine = precision + `
uniform sampler2D u_color, u_depth;
uniform vec2 u_depthTexel;
uniform float u_filterRadius, u_colorWeight, u_none, u_threshold;
varying vec2 v_uv;
vec2 tapAt(int x, int y) { return v_uv + vec2(float(x), float(y)) * u_depthTexel * u_filterRadius; }
// A depth sample: 0 far to 1 near (luma 32 to 235), or u_none where none was recorded (luma 16).
float depthAt(vec2 tap) {
  float luma = texture2D(u_depth, tap).r * 255.0;
  return luma < 24.0 ? u_none : clamp((luma - 32.0) / 203.0, 0.0, 1.0);
}
void main() {
  vec3 center = texture2D(u_color, v_uv).rgb;
  float depths[9];
  float low = 1.0, high = 0.0;
  for (int y = 0; y < 3; ++y)
  for (int x = 0; x < 3; ++x) {
    float depth = depthAt(tapAt(x - 1, y - 1));
    depths[y * 3 + x] = depth;
    low = min(low, depth); high = max(high, depth);
  }
  float jump = 0.0;
  for (int j = 0; j < 3; ++j)
  for (int i = 0; i < 2; ++i) {
    jump = max(jump, abs(depths[j * 3 + i] - depths[j * 3 + i + 1]));
    jump = max(jump, abs(depths[i * 3 + j] - depths[i * 3 + j + 3]));
  }
  float split = (low + high) * 0.5;
  bool edge = jump > u_threshold;
  // Per side: colors weighted by distance (rgb, and the weight in a); depth weighted by distance and color (x, y) and by
  // distance alone (z).
  vec4 nearColor = vec4(0.0), farColor = vec4(0.0);
  vec3 nearDepth = vec3(0.0), farDepth = vec3(0.0);
  for (int y = 0; y < 3; ++y)
  for (int x = 0; x < 3; ++x) {
    vec2 tap = tapAt(x - 1, y - 1);
    float depth = depths[y * 3 + x];
    vec3 color = texture2D(u_color, tap).rgb, difference = color - center;
    float spatial = (x == 1 ? 1.0 : 0.6) * (y == 1 ? 1.0 : 0.6), w = spatial * exp(-dot(difference, difference) * u_colorWeight);
    if (!edge || depth >= split) { nearColor += vec4(color * spatial, spatial); nearDepth += vec3(w * depth, w, spatial * depth); }
    else { farColor += vec4(color * spatial, spatial); farDepth += vec3(w * depth, w, spatial * depth); }
  }
  bool near = true, contrast = false;
  if (edge) {
    vec3 nearMean = nearColor.rgb / nearColor.a, farMean = farColor.rgb / farColor.a, across = nearMean - farMean;
    vec3 toNear = center - nearMean, toFar = center - farMean;
    contrast = dot(across, across) > 0.01;
    // Across a color edge, how far the pixel's color is from the farther side's toward the nearer's: the part of it the
    // nearer surface covers. From a tenth, it goes with the nearer surface.
    near = contrast ? dot(toFar, across) >= 0.1 * dot(across, across) : dot(toNear, toNear) <= 4.0 * dot(toFar, toFar);
  }
  vec3 side = near ? nearDepth : farDepth;
  float depth = side.y > 1e-4 ? side.x / side.y : side.z / (near ? nearColor.a : farColor.a);
  // An object against what is behind it (a depth edge along a color edge): each side at its own extreme, not at the blend
  // that compression and filtering leave along the edge. A steep but continuous surface has no such color edge, and keeps
  // the smooth average.
  if (contrast) depth = near ? high : low;
  float high8 = floor(depth * 255.0) / 255.0;
  gl_FragColor = vec4(high8, 0.0, (depth - high8) * 255.0, 1.0);
}`;

const depthOf = `
// A refined sample's depth: 0 far, 1 near.
float depthOf(vec4 refined) { return refined.r + refined.b / 255.0; }
`;

const cellTaps = `
uniform vec2 u_texel;
// The (x, y)th of six by six samples across a cell (start, size): pixel centers from the pixel before the cell to the one
// after it, all its corners read, so that no corner lands beyond the cell's depths and a sharp edge stays one jump.
vec2 cellTap(vec2 start, vec2 size, int x, int y) {
  vec2 first = floor(start / u_texel + 0.5) - 1.0, last = floor((start + size) / u_texel + 0.5);
  vec2 index = clamp(floor(first + (last - first) * vec2(float(x), float(y)) * 0.2 + 0.5), vec2(0.0), 1.0 / u_texel - 1.0);
  return (index + 0.5) * u_texel;
}
`;

/**
 * Once per video frame, for each cell of a few pixels: the nearest and farthest depth in it (R, G), and whether it holds an
 * edge between a nearer surface and one behind it (B): its depth jumps between neighbouring samples by more than the edge
 * threshold, and by most of its span. A steep but continuous surface (a floor toward the horizon) changes in many small
 * steps instead, and stays whole, noise and all.
 */
export const cells = precision + depthOf + cellTaps + `
uniform sampler2D u_refined;
uniform vec2 u_grid, u_cellSize;
uniform float u_threshold;
varying vec2 v_uv;
void main() {
  vec2 start = floor(v_uv * u_grid) * u_cellSize, size = min(start + u_cellSize, 1.0) - start;
  float depths[36];
  float low = 1.0, high = 0.0;
  for (int y = 0; y < 6; ++y)
  for (int x = 0; x < 6; ++x) {
    float depth = depthOf(texture2D(u_refined, cellTap(start, size, x, y)));
    depths[y * 6 + x] = depth;
    low = min(low, depth); high = max(high, depth);
  }
  float jump = 0.0;
  for (int y = 0; y < 6; ++y)
  for (int x = 0; x < 5; ++x) {
    jump = max(jump, abs(depths[y * 6 + x] - depths[y * 6 + x + 1]));
    jump = max(jump, abs(depths[x * 6 + y] - depths[x * 6 + y + 6]));
  }
  float edge = jump > max(u_threshold, 0.5 * (high - low)) ? 1.0 : 0.0;
  gl_FragColor = vec4(low, high, edge, 1.0);
}`;

/** Once per video frame, for each cell: its mean color (four filtered samples covering it). */
export const cellColors = precision + `
uniform sampler2D u_color;
uniform vec2 u_grid, u_cellSize;
varying vec2 v_uv;
void main() {
  vec2 start = floor(v_uv * u_grid) * u_cellSize, size = min(start + u_cellSize, 1.0) - start;
  gl_FragColor = vec4((texture2D(u_color, start + size * vec2(0.25, 0.25)).rgb + texture2D(u_color, start + size * vec2(0.75, 0.25)).rgb
    + texture2D(u_color, start + size * vec2(0.25, 0.75)).rgb + texture2D(u_color, start + size * vec2(0.75, 0.75)).rgb) * 0.25, 1.0);
}`;

/**
 * Once per video frame: the cells' colors averaged down by four, twice, for the blur beyond the frame (with the cells'
 * colors, a pyramid whose texels are a cell, four and sixteen cells across).
 */
export const downsample = precision + `
uniform sampler2D u_source;
uniform vec2 u_texel;
varying vec2 v_uv;
void main() {
  vec2 d = u_texel * 0.25;
  gl_FragColor = (texture2D(u_source, v_uv + vec2(-d.x, -d.y)) + texture2D(u_source, v_uv + vec2(d.x, -d.y))
    + texture2D(u_source, v_uv + vec2(-d.x, d.y)) + texture2D(u_source, v_uv + d)) * 0.25;
}`;

/**
 * Once per video frame, for each cell: what is behind it (color, and depth in A), shown where turning uncovers it. In a
 * cell on an edge, its farther surface. Elsewhere, the nearest cells around that are clearly farther (what this surface
 * may hide), or the cell itself if there are none.
 */
export const back = precision + depthOf + cellTaps + `
uniform sampler2D u_color, u_refined, u_cells, u_cellColors;
uniform vec2 u_grid, u_cellSize;
uniform float u_threshold, u_reach;
varying vec2 v_uv;
void main() {
  vec2 index = floor(v_uv * u_grid);
  vec4 cell = texture2D(u_cells, (index + 0.5) / u_grid);
  float split = (cell.r + cell.g) * 0.5;
  // In a cell on an edge, behind its nearer surface is its farther one.
  vec4 own = vec4(texture2D(u_cellColors, (index + 0.5) / u_grid).rgb, split);
  if (cell.b > 0.5) {
    vec2 start = index * u_cellSize, size = min(start + u_cellSize, 1.0) - start;
    vec4 farther = vec4(0.0);
    float depthSum = 0.0;
    for (int y = 0; y < 6; ++y)
    for (int x = 0; x < 6; ++x) {
      vec2 tap = cellTap(start, size, x, y);
      float depth = depthOf(texture2D(u_refined, tap));
      if (depth < split) { farther += vec4(texture2D(u_color, tap).rgb, 1.0); depthSum += depth; }
    }
    gl_FragColor = vec4(farther.rgb / farther.a, depthSum / farther.a);
    return;
  }
  // Around it, the nearest cells clearly farther: what this cell may hide.
  vec4 sum = vec4(0.0);
  float depthSum = 0.0;
  // Rings from the next cell out, doubling, weighted steeply by distance: the nearest farther surface decides.
  for (int ring = 0; ring < 6; ++ring) {
    float radius = pow(2.0, float(ring));
    if (radius > u_reach * 1.5) break;
    radius = min(radius, u_reach);
    float weight = 1.0 / (radius * radius * radius * radius);
    for (int k = 0; k < 8; ++k) {
      float angle = (float(k) + 0.5 * float(ring)) * 0.785398;
      vec2 other = index + floor(vec2(cos(angle), sin(angle)) * radius + 0.5);
      if (other.x < 0.0 || other.y < 0.0 || other.x >= u_grid.x || other.y >= u_grid.y) continue;
      vec4 near = texture2D(u_cells, (other + 0.5) / u_grid);
      float depth = (near.r + near.g) * 0.5;
      if (near.b < 0.5 && depth < own.a - u_threshold) {
        sum += vec4(texture2D(u_cellColors, (other + 0.5) / u_grid).rgb, 1.0) * weight;
        depthSum += depth * weight;
      }
    }
  }
  gl_FragColor = sum.a > 0.0 ? vec4(sum.rgb / sum.a, depthSum / sum.a) : own;
}`;

/** The camera (see project in settings.ts): each point at its distance along its own ray, seen from the turned camera. */
const project = `
uniform vec4 u_turn;   // cos yaw, sin yaw, cos pitch, sin pitch
uniform vec4 u_camera; // aspect, focal length, depth scale, focus
uniform float u_range; // distances drawn, for the depth buffer
vec4 project(vec2 uv, float depth, float bias) {
  float f = u_camera.y, z = max(f + (u_camera.w - depth) * u_camera.z, 0.1 * f);
  vec3 p = vec3(vec2((uv.x - 0.5) * u_camera.x, 0.5 - uv.y) * (z / f), z - f);
  p.xz = vec2(p.x * u_turn.x + p.z * u_turn.y, p.z * u_turn.x - p.x * u_turn.y);
  p.yz = vec2(p.y * u_turn.z + p.z * u_turn.w, p.z * u_turn.z - p.y * u_turn.w);
  float distance = max(p.z + f, 0.05 * f);
  vec2 screen = p.xy * (f / distance);
  return vec4(screen.x * 2.0 / u_camera.x, screen.y * 2.0, clamp(distance / u_range + bias, 0.0, 1.0) * 2.0 - 1.0, 1.0);
}
`;

/**
 * Each displayed frame, first: what is behind, as a coarse mesh reaching beyond the frame. Inside, a pixel that is itself
 * behind (the farther side of an edge, or where nothing nearer is) shows its own color, so straight on the frame is exactly
 * the video; what is hidden shows the filled-in color. Beyond the frame the picture mirrors back inside, blurred with the
 * distance outside, its depths too, so turning never reveals an empty edge, nor one that follows every edge mirrored there.
 */
export const backVertex = `
attribute vec2 a_position;
uniform sampler2D u_back;
uniform float u_bias, u_depthBlur;
varying vec2 v_uv;
vec2 mirror(vec2 uv) { vec2 t = uv + 1.0; return abs(t - 2.0 * floor(t * 0.5) - 1.0); }
float backDepth(vec2 uv) { return texture2DLod(u_back, mirror(uv), 0.0).a; }
` + project + `
void main() {
  v_uv = a_position;
  float depth = backDepth(a_position);
  vec2 outside = max(max(-a_position, a_position - 1.0), 0.0) * vec2(u_camera.x, 1.0);
  vec2 r = length(outside) * u_depthBlur * vec2(1.0 / u_camera.x, 1.0);
  if (r.y > 0.0)
    depth = (depth + backDepth(a_position + r * vec2(0.5, 0.0)) + backDepth(a_position - r * vec2(0.5, 0.0))
      + backDepth(a_position + r * vec2(0.0, 0.5)) + backDepth(a_position - r * vec2(0.0, 0.5))
      + backDepth(a_position + r * vec2(0.7071, 0.7071)) + backDepth(a_position - r * vec2(0.7071, 0.7071))
      + backDepth(a_position + r * vec2(0.7071, -0.7071)) + backDepth(a_position - r * vec2(0.7071, -0.7071))) / 9.0;
  gl_Position = project(a_position, depth, u_bias);
}`;

export const backFragment = precision + depthOf + `
uniform sampler2D u_color, u_refined, u_cells, u_back, u_blur1, u_blur2, u_blur3;
uniform vec2 u_grid;
uniform vec3 u_blurScales; // texels of the blur pyramid's levels, in picture pixels
uniform float u_threshold, u_edgeBlur, u_aspect, u_layer, u_height;
varying vec2 v_uv;
vec2 mirror(vec2 uv) { vec2 t = uv + 1.0; return abs(t - 2.0 * floor(t * 0.5) - 1.0); }
vec3 levelAt(int level, vec2 uv) {
  uv = mirror(uv);
  if (level == 0) return texture2D(u_color, uv).rgb;
  if (level == 1) return texture2D(u_blur1, uv).rgb;
  if (level == 2) return texture2D(u_blur2, uv).rgb;
  return texture2D(u_blur3, uv).rgb;
}
// Nine samples over a disc of radius r (texture coordinates) from a level of the pyramid.
vec3 ring(int level, vec2 uv, vec2 r) {
  return (levelAt(level, uv) + levelAt(level, uv + r * vec2(0.5, 0.0)) + levelAt(level, uv - r * vec2(0.5, 0.0))
    + levelAt(level, uv + r * vec2(0.0, 0.5)) + levelAt(level, uv - r * vec2(0.0, 0.5))
    + levelAt(level, uv + r * vec2(0.7071, 0.7071)) + levelAt(level, uv - r * vec2(0.7071, 0.7071))
    + levelAt(level, uv + r * vec2(0.7071, -0.7071)) + levelAt(level, uv - r * vec2(0.7071, -0.7071))) / 9.0;
}
// The picture blurred over radius (frame heights): the ring read from the levels whose texels are about half its spacing
// apart, blended between the two nearest, so a wide blur is smooth rather than nine copies.
vec3 blurred(vec2 uv, float radius) {
  vec2 r = radius * vec2(1.0 / u_aspect, 1.0);
  float texel = max(radius * u_height * 0.25, 1.0);
  if (texel < u_blurScales.x) return mix(ring(0, uv, r), ring(1, uv, r), log(texel) / log(u_blurScales.x));
  if (texel < u_blurScales.y) return mix(ring(1, uv, r), ring(2, uv, r), log(texel / u_blurScales.x) / log(u_blurScales.y / u_blurScales.x));
  if (texel < u_blurScales.z) return mix(ring(2, uv, r), ring(3, uv, r), log(texel / u_blurScales.y) / log(u_blurScales.z / u_blurScales.y));
  return ring(3, uv, r);
}
void main() {
  vec2 uv = v_uv;
  vec2 outside = max(max(-uv, uv - 1.0), 0.0) * vec2(u_aspect, 1.0);
  if (outside.x + outside.y > 0.0) {
    if (u_layer > 0.5) discard;
    float radius = length(outside) * u_edgeBlur;
    gl_FragColor = vec4(radius > 1e-4 ? blurred(uv, radius) : levelAt(0, uv), 1.0);
    return;
  }
  vec2 index = (min(floor(uv * u_grid), u_grid - 1.0) + 0.5) / u_grid;
  vec4 cell = texture2D(u_cells, index);
  float split = (cell.r + cell.g) * 0.5;
  bool own = cell.b > 0.5 ? depthOf(texture2D(u_refined, uv)) < split : texture2D(u_back, index).a > split - 0.5 * u_threshold;
  // Drawn in two layers: what is hidden (u_layer 0), then over it the pixels that are themselves behind (1), which win
  // where the two meet, so that the edge of what was uncovered is exactly the silhouette that covered it.
  if (own != (u_layer > 0.5)) discard;
  gl_FragColor = vec4(own ? texture2D(u_color, uv).rgb : texture2D(u_back, uv).rgb, 1.0);
}`;

/**
 * Each displayed frame, then: the picture as a mesh of cells, each corner at its depth. A cell on an edge is drawn as its
 * nearer surface alone, keeping only its nearer pixels: the edge stays sharp, and turning uncovers what is behind instead
 * of stretching the edge across it.
 */
export const frontVertex = `
// Twice the cell's x and y plus the corner's (0 or 1): whole numbers, exact in floats. Float vertex data, as compiled.
attribute vec2 a_vertex;
uniform sampler2D u_refined, u_cells;
uniform vec2 u_grid, u_cellSize;
uniform float u_threshold;
varying vec2 v_uv;
varying float v_split;
` + project + depthOf + `
vec4 cellAt(vec2 index) { return texture2DLod(u_cells, (clamp(index, vec2(0.0), u_grid - 1.0) + 0.5) / u_grid, 0.0); }
void main() {
  vec2 index = floor(a_vertex * 0.5), corner = index + (a_vertex - 2.0 * index), uv = min(corner * u_cellSize, 1.0);
  vec4 cell = cellAt(index);
  float depth = depthOf(texture2DLod(u_refined, uv, 0.0));
  v_split = cell.b > 0.5 ? (cell.r + cell.g) * 0.5 : -1.0;
  // Beside an edge, a corner not clearly on the nearer surface moves with it instead, to the nearest depth around it: a
  // little too near only tucks the cell under its own surface, while too far would stretch it out across what is behind.
  // Decided from the four cells around the corner alone, so that every cell sharing it places it alike: the cells on the
  // edge, and those beside them on the same nearer surface, which so meet them without a gap. A cell on what is behind
  // keeps its own depth.
  vec4 a = cellAt(corner - 1.0), b = cellAt(corner - vec2(0.0, 1.0)), c = cellAt(corner - vec2(1.0, 0.0)), d = cellAt(corner);
  float low = min(min(a.r, b.r), min(c.r, d.r)), high = max(max(a.g, b.g), max(c.g, d.g)), clearly = high - 0.15 * (high - low);
  if (max(max(a.b, b.b), max(c.b, d.b)) > 0.5 && (cell.b > 0.5 || cell.g >= clearly) && depth < clearly) depth = high;
  v_uv = uv;
  gl_Position = project(uv, depth, 0.0);
}`;

export const frontFragment = precision + depthOf + `
uniform sampler2D u_color, u_refined;
varying vec2 v_uv;
varying float v_split;
void main() {
  if (v_split >= 0.0 && depthOf(texture2D(u_refined, v_uv)) < v_split) discard;
  gl_FragColor = vec4(texture2D(u_color, v_uv).rgb, 1.0);
}`;
