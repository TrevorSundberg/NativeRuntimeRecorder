import { back, backFragment, backVertex, cellColors, cells, downsample, frontFragment, frontVertex, refine, vertex } from "./shaders.js";
import { camera, reach, type DepthViewSettings } from "./settings.js";

type Program = { program: WebGLProgram; uniforms: Map<string, WebGLUniformLocation | null>; attribute: number; names: string[] };

let probed: { reason: string | null; software: boolean } | undefined;

/** Beyond the frame, the mesh of what is behind reaches this far (in frame widths and heights) for turning to uncover. */
const MARGIN = 0.25;

/** Draws the 3D view with WebGL 1, for the widest support. */
export class DepthRenderer {
  /**
   * Why this browser cannot show the 3D view, or null: no WebGL, no textures in vertex shaders, or (unless allowSoftware)
   * WebGL drawn in software, where the view costs tens of milliseconds a frame and playback would keep waiting for it.
   * Probed once per page.
   */
  static unsupported(allowSoftware = false): string | null {
    if (!probed) {
      const gl = document.createElement("canvas").getContext("webgl");
      if (!gl) probed = { reason: "WebGL is unavailable.", software: false };
      else if ((gl.getParameter(gl.MAX_VERTEX_TEXTURE_IMAGE_UNITS) as number) < 2) probed = { reason: "WebGL cannot read textures in vertex shaders.", software: false };
      else {
        const info = gl.getExtension("WEBGL_debug_renderer_info");
        const name = String(gl.getParameter(info ? info.UNMASKED_RENDERER_WEBGL : gl.RENDERER));
        const software = /swiftshader|llvmpipe|softpipe|lavapipe|software|basic render/i.test(name);
        probed = { reason: software ? `WebGL is drawn in software (${name}), too slow for the 3D view.` : null, software };
      }
      gl?.getExtension("WEBGL_lose_context")?.loseContext();
    }
    return probed.software && allowSoftware ? null : probed.reason;
  }

  readonly gl: WebGLRenderingContext;
  private readonly refineProgram: Program;
  private readonly cellsProgram: Program;
  private readonly cellColorsProgram: Program;
  private readonly downsampleProgram: Program;
  private readonly backProgram: Program;
  private readonly backMeshProgram: Program;
  private readonly frontProgram: Program;
  private readonly quad: WebGLBuffer;
  private readonly color: WebGLTexture;
  private readonly depth: WebGLTexture;
  private readonly refined: WebGLTexture;
  private readonly cells: WebGLTexture;
  private readonly cellColors: WebGLTexture;
  private readonly blur2: WebGLTexture;
  private readonly blur3: WebGLTexture;
  private readonly back: WebGLTexture;
  private readonly framebuffer: WebGLFramebuffer;
  private readonly frontMesh: WebGLBuffer;
  private readonly backMesh: WebGLBuffer;
  private readonly backIndices: WebGLBuffer;
  private colorSize: [number, number] = [0, 0];
  private depthSize: [number, number] = [0, 0];
  private refinedSize: [number, number] = [0, 0];
  private grid: [number, number] = [0, 0];
  private blurSizes: [number, number][] = [];
  private frontCount = 0;
  private backCount = 0;
  private refinedWith = "";
  private analyzedWith = "";
  private refinedCurrent = false;
  // The farthest depth the frame records (0-1), or -1 if it records none: where a pixel has none (the sky, beyond what was
  // drawn) it is as far as the farthest recorded, so the horizon does not tear; a frame with none at all (blanked) is a flat
  // picture at the focus.
  private farthest = -1;
  // Compiles the shaders off the main thread where the browser can (KHR_parallel_shader_compile): see ready.
  private readonly parallel: { COMPLETION_STATUS_KHR: number } | null;
  private linked = false;

  constructor(readonly canvas: HTMLCanvasElement) {
    const gl = canvas.getContext("webgl", { alpha: false, antialias: false, depth: true, stencil: false, premultipliedAlpha: false, preserveDrawingBuffer: false });
    if (!gl) throw new Error("WebGL is unavailable.");
    this.gl = gl;
    this.parallel = gl.getExtension("KHR_parallel_shader_compile");
    this.refineProgram = this.program(vertex, refine, "a_position", ["u_color", "u_depth", "u_depthTexel", "u_filterRadius", "u_colorWeight", "u_none", "u_threshold", "u_flip"]);
    this.cellsProgram = this.program(vertex, cells, "a_position", ["u_refined", "u_grid", "u_cellSize", "u_texel", "u_threshold", "u_flip"]);
    this.cellColorsProgram = this.program(vertex, cellColors, "a_position", ["u_color", "u_grid", "u_cellSize", "u_flip"]);
    this.downsampleProgram = this.program(vertex, downsample, "a_position", ["u_source", "u_texel", "u_flip"]);
    this.backProgram = this.program(vertex, back, "a_position", ["u_color", "u_refined", "u_cells", "u_cellColors", "u_grid", "u_cellSize", "u_texel", "u_threshold", "u_reach", "u_flip"]);
    const camera = ["u_turn", "u_camera", "u_range"];
    this.backMeshProgram = this.program(backVertex, backFragment, "a_position",
      [...camera, "u_back", "u_bias", "u_depthBlur", "u_color", "u_refined", "u_cells", "u_grid", "u_threshold", "u_edgeBlur", "u_aspect", "u_layer",
        "u_blur1", "u_blur2", "u_blur3", "u_blurScales", "u_height"]);
    this.frontProgram = this.program(frontVertex, frontFragment, "a_vertex",
      [...camera, "u_refined", "u_cells", "u_grid", "u_cellSize", "u_threshold", "u_color"]);
    this.quad = gl.createBuffer()!;
    gl.bindBuffer(gl.ARRAY_BUFFER, this.quad);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
    this.color = this.texture(gl.LINEAR);
    this.depth = this.texture(gl.LINEAR);
    this.refined = this.texture(gl.LINEAR);
    this.cells = this.texture(gl.NEAREST);
    // Linear: read at cell centers when filling in, and filtered as the blur pyramid's first level.
    this.cellColors = this.texture(gl.LINEAR);
    this.blur2 = this.texture(gl.LINEAR);
    this.blur3 = this.texture(gl.LINEAR);
    this.back = this.texture(gl.LINEAR);
    this.framebuffer = gl.createFramebuffer()!;
    this.frontMesh = gl.createBuffer()!;
    this.backMesh = gl.createBuffer()!;
    this.backIndices = gl.createBuffer()!;
  }

  get contextLost(): boolean { return this.gl.isContextLost(); }

  /**
   * Whether the shaders are compiled, so drawing will not wait for them. They compile in the background where the browser
   * can, which takes a few hundred milliseconds on some GPUs: until then, show the picture itself. Drawing before then works,
   * but waits. Throws if a shader failed.
   */
  get ready(): boolean {
    if (this.linked) return true;
    const gl = this.gl, parallel = this.parallel;
    if (parallel && !gl.isContextLost() && !this.programs().every(p => gl.getProgramParameter(p.program, parallel.COMPLETION_STATUS_KHR)))
      return false;
    this.link();
    return true;
  }

  private programs(): Program[] {
    return [this.refineProgram, this.cellsProgram, this.cellColorsProgram, this.downsampleProgram, this.backProgram, this.backMeshProgram, this.frontProgram];
  }

  // Checks the programs (waiting for them if they are still compiling) and finds their uniforms.
  private link(): void {
    const gl = this.gl;
    for (const p of this.programs()) {
      if (!gl.getProgramParameter(p.program, gl.LINK_STATUS) && !gl.isContextLost()) {
        const shaders = (gl.getAttachedShaders(p.program) ?? []).map(shader => gl.getShaderInfoLog(shader)).filter(Boolean);
        throw new Error("Shader: " + [gl.getProgramInfoLog(p.program), ...shaders].filter(Boolean).join("\n"));
      }
      for (const name of p.names) p.uniforms.set(name, gl.getUniformLocation(p.program, name));
    }
    this.linked = true;
  }

  /** Uploads the video's current frame. Rows go top-down, as the depth plane's do. */
  setColor(source: TexImageSource, width: number, height: number): void {
    const gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D, this.color);
    gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
    gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
    gl.pixelStorei(gl.UNPACK_COLORSPACE_CONVERSION_WEBGL, gl.BROWSER_DEFAULT_WEBGL);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, gl.RGB, gl.UNSIGNED_BYTE, source);
    this.colorSize = [width, height];
    this.refinedCurrent = false;
  }

  /** Uploads a depth frame's luma plane (width x height bytes, rows top-down, as recorded). */
  setDepth(plane: Uint8Array, width: number, height: number): void {
    const gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D, this.depth);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
    gl.pixelStorei(gl.UNPACK_COLORSPACE_CONVERSION_WEBGL, gl.NONE);
    if (this.depthSize[0] === width && this.depthSize[1] === height)
      gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, width, height, gl.LUMINANCE, gl.UNSIGNED_BYTE, plane);
    else gl.texImage2D(gl.TEXTURE_2D, 0, gl.LUMINANCE, width, height, 0, gl.LUMINANCE, gl.UNSIGNED_BYTE, plane);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
    let lowest = 256;
    for (let y = 0; y < height; y += 2) for (let i = y * width, end = i + width; i < end; i += 2) { const luma = plane[i]; if (luma >= 24 && luma < lowest) lowest = luma; }
    this.farthest = lowest > 255 ? -1 : Math.min(Math.max((lowest - 32) / 203, 0), 1);
    this.depthSize = [width, height];
    this.refinedCurrent = false;
  }

  /**
   * Draws the view into the canvas, turned by tilt (-1 to 1 on each axis): picture is the picture's rectangle in canvas
   * pixels (bottom-left origin), the rest cleared to background (0-1 RGB).
   */
  draw(settings: DepthViewSettings, tilt: [number, number], picture: [number, number, number, number], background: [number, number, number]): void {
    const gl = this.gl;
    const [width, height] = this.colorSize;
    if (width === 0 || this.depthSize[0] === 0) return;
    if (!this.linked) this.link();
    gl.disable(gl.BLEND); gl.disable(gl.SCISSOR_TEST); gl.disable(gl.CULL_FACE); gl.disable(gl.DEPTH_TEST);
    const aspect = width / height;
    // Cells of a few pixels: at most 320 across, so the mesh stays light at any resolution.
    const cell = Math.max(4, Math.ceil(Math.max(width, height) / 320));
    const grid: [number, number] = [Math.ceil(width / cell), Math.ceil(height / cell)], cellSize = [cell / width, cell / height];
    if (this.refinedSize[0] !== width || this.refinedSize[1] !== height || this.grid[0] !== grid[0] || this.grid[1] !== grid[1]) {
      this.allocate(this.refined, width, height);
      this.allocate(this.cells, grid[0], grid[1]);
      this.allocate(this.cellColors, grid[0], grid[1]);
      this.blurSizes = [[Math.ceil(grid[0] / 4), Math.ceil(grid[1] / 4)], [Math.ceil(grid[0] / 16), Math.ceil(grid[1] / 16)]];
      this.allocate(this.blur2, ...this.blurSizes[0]);
      this.allocate(this.blur3, ...this.blurSizes[1]);
      this.allocate(this.back, grid[0], grid[1]);
      this.refinedSize = [width, height];
      this.grid = grid;
      this.buildMeshes(grid, cellSize);
      this.refinedCurrent = false;
    }
    const none = this.farthest >= 0 ? this.farthest : settings.focus;
    const refinedWith = `${settings.filterRadius},${settings.colorWeight},${settings.focus},${settings.edgeThreshold}`;
    const reachCells = Math.min(40, Math.max(2, Math.ceil(reach(settings, aspect) * 1.25 * height / cell)));
    const analyzedWith = `${refinedWith},${reachCells}`;
    if (!this.refinedCurrent || refinedWith !== this.refinedWith || analyzedWith !== this.analyzedWith) {
      gl.bindBuffer(gl.ARRAY_BUFFER, this.quad);
      // The depth rebuilt at the picture's resolution, guided by its colors.
      let p = this.target(this.refined, width, height, this.refineProgram);
      this.bind(0, this.color, p, "u_color");
      this.bind(1, this.depth, p, "u_depth");
      gl.uniform2f(p.uniforms.get("u_depthTexel")!, 1 / this.depthSize[0], 1 / this.depthSize[1]);
      gl.uniform1f(p.uniforms.get("u_filterRadius")!, settings.filterRadius);
      gl.uniform1f(p.uniforms.get("u_colorWeight")!, settings.colorWeight);
      gl.uniform1f(p.uniforms.get("u_none")!, none);
      gl.uniform1f(p.uniforms.get("u_threshold")!, settings.edgeThreshold);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      // Each cell's depth range, then what is behind each cell.
      p = this.target(this.cells, grid[0], grid[1], this.cellsProgram);
      this.bind(0, this.refined, p, "u_refined");
      gl.uniform2f(p.uniforms.get("u_grid")!, grid[0], grid[1]);
      gl.uniform2f(p.uniforms.get("u_cellSize")!, cellSize[0], cellSize[1]);
      gl.uniform1f(p.uniforms.get("u_threshold")!, settings.edgeThreshold);
      gl.uniform2f(p.uniforms.get("u_texel")!, 1 / width, 1 / height);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      p = this.target(this.cellColors, grid[0], grid[1], this.cellColorsProgram);
      this.bind(0, this.color, p, "u_color");
      gl.uniform2f(p.uniforms.get("u_grid")!, grid[0], grid[1]);
      gl.uniform2f(p.uniforms.get("u_cellSize")!, cellSize[0], cellSize[1]);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      // The blur pyramid, from the cells' colors.
      for (const [level, source, target] of [[0, this.cellColors, this.blur2], [1, this.blur2, this.blur3]] as const) {
        const [w, h] = this.blurSizes[level];
        p = this.target(target, w, h, this.downsampleProgram);
        this.bind(0, source, p, "u_source");
        gl.uniform2f(p.uniforms.get("u_texel")!, 1 / w, 1 / h);
        gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      }
      p = this.target(this.back, grid[0], grid[1], this.backProgram);
      this.bind(0, this.color, p, "u_color");
      this.bind(1, this.refined, p, "u_refined");
      this.bind(2, this.cells, p, "u_cells");
      this.bind(3, this.cellColors, p, "u_cellColors");
      gl.uniform2f(p.uniforms.get("u_grid")!, grid[0], grid[1]);
      gl.uniform2f(p.uniforms.get("u_cellSize")!, cellSize[0], cellSize[1]);
      gl.uniform1f(p.uniforms.get("u_threshold")!, settings.edgeThreshold);
      gl.uniform1f(p.uniforms.get("u_reach")!, reachCells);
      gl.uniform2f(p.uniforms.get("u_texel")!, 1 / width, 1 / height);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      this.refinedCurrent = true;
      this.refinedWith = refinedWith;
      this.analyzedWith = analyzedWith;
    }
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.viewport(0, 0, this.canvas.width, this.canvas.height);
    gl.clearColor(background[0], background[1], background[2], 1);
    gl.clearDepth(1);
    gl.depthMask(true);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
    gl.viewport(picture[0], picture[1], picture[2], picture[3]);
    gl.enable(gl.DEPTH_TEST);
    gl.depthFunc(gl.LEQUAL);
    const view = camera(settings, tilt[0], tilt[1], aspect);
    const range = 2 * (view.focal + Math.abs(settings.depthScale)) + aspect;
    const setCamera = (p: Program) => {
      gl.uniform4f(p.uniforms.get("u_turn")!, view.cosYaw, view.sinYaw, view.cosPitch, view.sinPitch);
      gl.uniform4f(p.uniforms.get("u_camera")!, aspect, view.focal, view.depthScale, view.focus);
      gl.uniform1f(p.uniforms.get("u_range")!, range);
    };
    // What is behind, a little farther in the depth buffer so the picture in front always wins where they meet.
    let p = this.use(this.backMeshProgram, this.backMesh, 2, gl.FLOAT);
    setCamera(p);
    this.bind(0, this.back, p, "u_back");
    this.bind(1, this.color, p, "u_color");
    this.bind(2, this.refined, p, "u_refined");
    this.bind(3, this.cells, p, "u_cells");
    this.bind(4, this.cellColors, p, "u_blur1");
    this.bind(5, this.blur2, p, "u_blur2");
    this.bind(6, this.blur3, p, "u_blur3");
    gl.uniform3f(p.uniforms.get("u_blurScales")!, cell, width / this.blurSizes[0][0], width / this.blurSizes[1][0]);
    gl.uniform1f(p.uniforms.get("u_height")!, height);
    gl.uniform1f(p.uniforms.get("u_bias")!, 0.5 * settings.edgeThreshold * Math.abs(settings.depthScale) / range + 1e-4);
    gl.uniform2f(p.uniforms.get("u_grid")!, grid[0], grid[1]);
    gl.uniform1f(p.uniforms.get("u_threshold")!, settings.edgeThreshold);
    gl.uniform1f(p.uniforms.get("u_edgeBlur")!, settings.edgeBlur);
    gl.uniform1f(p.uniforms.get("u_depthBlur")!, settings.edgeBlur);
    gl.uniform1f(p.uniforms.get("u_aspect")!, aspect);
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, this.backIndices);
    // What is hidden; then, over it whatever their depths, the pixels that are themselves behind (see backFragment).
    gl.uniform1f(p.uniforms.get("u_layer")!, 0);
    gl.drawElements(gl.TRIANGLES, this.backCount, gl.UNSIGNED_SHORT, 0);
    gl.clear(gl.DEPTH_BUFFER_BIT);
    gl.uniform1f(p.uniforms.get("u_layer")!, 1);
    gl.drawElements(gl.TRIANGLES, this.backCount, gl.UNSIGNED_SHORT, 0);
    // The picture.
    p = this.use(this.frontProgram, this.frontMesh, 2, gl.FLOAT);
    setCamera(p);
    this.bind(0, this.refined, p, "u_refined");
    this.bind(1, this.cells, p, "u_cells");
    this.bind(2, this.color, p, "u_color");
    gl.uniform2f(p.uniforms.get("u_grid")!, grid[0], grid[1]);
    gl.uniform2f(p.uniforms.get("u_cellSize")!, cellSize[0], cellSize[1]);
    gl.uniform1f(p.uniforms.get("u_threshold")!, settings.edgeThreshold);
    gl.drawArrays(gl.TRIANGLES, 0, this.frontCount);
    gl.disable(gl.DEPTH_TEST);
    gl.disableVertexAttribArray(p.attribute);
  }

  dispose(): void {
    const gl = this.gl;
    for (const texture of [this.color, this.depth, this.refined, this.cells, this.cellColors, this.blur2, this.blur3, this.back]) gl.deleteTexture(texture);
    for (const buffer of [this.quad, this.frontMesh, this.backMesh, this.backIndices]) gl.deleteBuffer(buffer);
    gl.deleteFramebuffer(this.framebuffer);
    for (const p of this.programs()) gl.deleteProgram(p.program);
    if (!gl.isContextLost()) gl.getExtension("WEBGL_lose_context")?.loseContext();
  }

  // The picture: six corners for each cell (a cell on an edge moves its corners on its own); what is behind: a coarser
  // grid reaching beyond the frame, at most 65535 corners for 16-bit indices.
  private buildMeshes(grid: [number, number], cellSize: number[]): void {
    const gl = this.gl;
    // Two triangles a cell, each vertex twice the cell's x and y plus its corner's. Floats: vertex data in any other type
    // costs some browsers (ANGLE on Direct3D) a shader compile at the first draw.
    const front = new Float32Array(grid[0] * grid[1] * 12);
    const corners = [0, 0, 1, 0, 0, 1, 0, 1, 1, 0, 1, 1];
    let i = 0;
    for (let y = 0; y < grid[1]; ++y) for (let x = 0; x < grid[0]; ++x)
      for (let k = 0; k < 12; k += 2) { front[i++] = 2 * x + corners[k]; front[i++] = 2 * y + corners[k + 1]; }
    gl.bindBuffer(gl.ARRAY_BUFFER, this.frontMesh);
    gl.bufferData(gl.ARRAY_BUFFER, front, gl.STATIC_DRAW);
    this.frontCount = grid[0] * grid[1] * 6;
    let spacing = 2;
    const count = (s: number) => [Math.ceil((1 + 2 * MARGIN) / (cellSize[0] * s)) + 1, Math.ceil((1 + 2 * MARGIN) / (cellSize[1] * s)) + 1];
    while (count(spacing)[0] * count(spacing)[1] > 65535) ++spacing;
    const [columns, rows] = count(spacing);
    const positions = new Float32Array(columns * rows * 2);
    i = 0;
    for (let y = 0; y < rows; ++y) for (let x = 0; x < columns; ++x) {
      positions[i++] = Math.min(-MARGIN + x * cellSize[0] * spacing, 1 + MARGIN);
      positions[i++] = Math.min(-MARGIN + y * cellSize[1] * spacing, 1 + MARGIN);
    }
    const indices = new Uint16Array((columns - 1) * (rows - 1) * 6);
    i = 0;
    for (let y = 0; y + 1 < rows; ++y) for (let x = 0; x + 1 < columns; ++x) {
      const a = y * columns + x, b = a + 1, c = a + columns, d = c + 1;
      indices[i++] = a; indices[i++] = b; indices[i++] = c; indices[i++] = c; indices[i++] = b; indices[i++] = d;
    }
    gl.bindBuffer(gl.ARRAY_BUFFER, this.backMesh);
    gl.bufferData(gl.ARRAY_BUFFER, positions, gl.STATIC_DRAW);
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, this.backIndices);
    gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, indices, gl.STATIC_DRAW);
    this.backCount = indices.length;
  }

  private allocate(texture: WebGLTexture, width: number, height: number): void {
    const gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D, texture);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, width, height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
  }

  // Draws into a texture: rows top-down, as the video's.
  private target(texture: WebGLTexture, width: number, height: number, program: Program): Program {
    const gl = this.gl;
    gl.bindFramebuffer(gl.FRAMEBUFFER, this.framebuffer);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, texture, 0);
    gl.viewport(0, 0, width, height);
    const p = this.use(program, this.quad, 2, gl.FLOAT);
    gl.uniform1f(p.uniforms.get("u_flip")!, -1);
    return p;
  }

  private texture(filter: number): WebGLTexture {
    const gl = this.gl, texture = gl.createTexture()!;
    gl.bindTexture(gl.TEXTURE_2D, texture);
    // Sizes are rarely powers of two: WebGL 1 then needs clamping and no mipmaps. The shaders mirror coordinates themselves.
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, filter);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, filter);
    return texture;
  }

  private bind(unit: number, texture: WebGLTexture, program: Program, name: string): void {
    const gl = this.gl;
    gl.activeTexture(gl.TEXTURE0 + unit);
    gl.bindTexture(gl.TEXTURE_2D, texture);
    gl.uniform1i(program.uniforms.get(name)!, unit);
  }

  private use(program: Program, buffer: WebGLBuffer, size: number, type: number): Program {
    const gl = this.gl;
    gl.useProgram(program.program);
    gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
    gl.enableVertexAttribArray(program.attribute);
    gl.vertexAttribPointer(program.attribute, size, type, false, 0, 0);
    return program;
  }

  // Starts compiling and linking; nothing here waits for it (asking for a status would). ready and link check the result.
  private program(vertexSource: string, fragment: string, attribute: string, uniforms: string[]): Program {
    const gl = this.gl;
    const compile = (type: number, source: string) => {
      const shader = gl.createShader(type)!;
      gl.shaderSource(shader, source);
      gl.compileShader(shader);
      return shader;
    };
    const program = gl.createProgram()!;
    gl.attachShader(program, compile(gl.VERTEX_SHADER, vertexSource));
    gl.attachShader(program, compile(gl.FRAGMENT_SHADER, fragment));
    gl.bindAttribLocation(program, 0, attribute);
    gl.linkProgram(program);
    return { program, attribute: 0, uniforms: new Map(), names: uniforms };
  }
}
