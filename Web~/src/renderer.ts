import { refine, vertex, view } from "./shaders.js";
import type { DepthViewSettings } from "./settings.js";

type Program = { program: WebGLProgram; uniforms: Map<string, WebGLUniformLocation | null> };

let probed: { reason: string | null; software: boolean } | undefined;

/** Draws the 3D view with WebGL 1, for the widest support. */
export class DepthRenderer {
  /**
   * Why this browser cannot show the 3D view, or null: no WebGL, or (unless allowSoftware) WebGL drawn in software, where
   * the view costs tens of milliseconds a frame and playback would keep waiting for it. Probed once per page.
   */
  static unsupported(allowSoftware = false): string | null {
    if (!probed) {
      const gl = document.createElement("canvas").getContext("webgl");
      if (!gl) probed = { reason: "WebGL is unavailable.", software: false };
      else {
        const info = gl.getExtension("WEBGL_debug_renderer_info");
        const name = String(gl.getParameter(info ? info.UNMASKED_RENDERER_WEBGL : gl.RENDERER));
        const software = /swiftshader|llvmpipe|softpipe|lavapipe|software|basic render/i.test(name);
        probed = { reason: software ? `WebGL is drawn in software (${name}), too slow for the 3D view.` : null, software };
      }
    }
    return probed.software && allowSoftware ? null : probed.reason;
  }

  readonly gl: WebGLRenderingContext;
  private readonly refineProgram: Program;
  private readonly viewProgram: Program;
  private readonly quad: WebGLBuffer;
  private readonly color: WebGLTexture;
  private readonly depth: WebGLTexture;
  private readonly refined: WebGLTexture;
  private readonly framebuffer: WebGLFramebuffer;
  private colorSize: [number, number] = [0, 0];
  private depthSize: [number, number] = [0, 0];
  private refinedSize: [number, number] = [0, 0];
  private refinedWith = "";
  private refinedCurrent = false;

  constructor(readonly canvas: HTMLCanvasElement) {
    const gl = canvas.getContext("webgl", { alpha: false, antialias: false, depth: false, stencil: false, premultipliedAlpha: false, preserveDrawingBuffer: false });
    if (!gl) throw new Error("WebGL is unavailable.");
    this.gl = gl;
    this.refineProgram = this.program(refine, ["u_color", "u_depth", "u_depthTexel", "u_filterRadius", "u_colorWeight", "u_focus", "u_flip"]);
    this.viewProgram = this.program(view, ["u_color", "u_refined", "u_offset", "u_focus", "u_steps", "u_edgeBlur", "u_aspect", "u_flip"]);
    this.quad = gl.createBuffer()!;
    gl.bindBuffer(gl.ARRAY_BUFFER, this.quad);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
    this.color = this.texture();
    this.depth = this.texture();
    this.refined = this.texture();
    this.framebuffer = gl.createFramebuffer()!;
  }

  get contextLost(): boolean { return this.gl.isContextLost(); }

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
    this.depthSize = [width, height];
    this.refinedCurrent = false;
  }

  /**
   * Draws the view into the canvas: picture is the picture's rectangle in canvas pixels (bottom-left origin), the rest
   * cleared to background (0-1 RGB).
   */
  draw(settings: DepthViewSettings, offset: [number, number], steps: number, picture: [number, number, number, number], background: [number, number, number]): void {
    const gl = this.gl;
    const [width, height] = this.colorSize;
    if (width === 0 || this.depthSize[0] === 0) return;
    gl.disable(gl.BLEND); gl.disable(gl.DEPTH_TEST); gl.disable(gl.SCISSOR_TEST);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.quad);
    const refinedWith = `${settings.filterRadius},${settings.colorWeight},${settings.focus}`;
    if (!this.refinedCurrent || refinedWith !== this.refinedWith) {
      if (this.refinedSize[0] !== width || this.refinedSize[1] !== height) {
        gl.bindTexture(gl.TEXTURE_2D, this.refined);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, width, height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
        gl.bindFramebuffer(gl.FRAMEBUFFER, this.framebuffer);
        gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, this.refined, 0);
        this.refinedSize = [width, height];
      }
      gl.bindFramebuffer(gl.FRAMEBUFFER, this.framebuffer);
      gl.viewport(0, 0, width, height);
      const p = this.use(this.refineProgram);
      this.bind(0, this.color, p, "u_color");
      this.bind(1, this.depth, p, "u_depth");
      gl.uniform2f(p.uniforms.get("u_depthTexel")!, 1 / this.depthSize[0], 1 / this.depthSize[1]);
      gl.uniform1f(p.uniforms.get("u_filterRadius")!, settings.filterRadius);
      gl.uniform1f(p.uniforms.get("u_colorWeight")!, settings.colorWeight);
      gl.uniform1f(p.uniforms.get("u_focus")!, settings.focus);
      gl.uniform1f(p.uniforms.get("u_flip")!, -1);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      this.refinedCurrent = true;
      this.refinedWith = refinedWith;
    }
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.viewport(0, 0, this.canvas.width, this.canvas.height);
    gl.clearColor(background[0], background[1], background[2], 1);
    gl.clear(gl.COLOR_BUFFER_BIT);
    gl.viewport(picture[0], picture[1], picture[2], picture[3]);
    const p = this.use(this.viewProgram);
    this.bind(0, this.color, p, "u_color");
    this.bind(1, this.refined, p, "u_refined");
    gl.uniform2f(p.uniforms.get("u_offset")!, offset[0], offset[1]);
    gl.uniform1f(p.uniforms.get("u_focus")!, settings.focus);
    gl.uniform1f(p.uniforms.get("u_steps")!, steps);
    gl.uniform1f(p.uniforms.get("u_edgeBlur")!, settings.edgeBlur);
    gl.uniform1f(p.uniforms.get("u_aspect")!, width / height);
    gl.uniform1f(p.uniforms.get("u_flip")!, 1);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  }

  dispose(): void {
    const gl = this.gl;
    gl.deleteTexture(this.color); gl.deleteTexture(this.depth); gl.deleteTexture(this.refined);
    gl.deleteFramebuffer(this.framebuffer); gl.deleteBuffer(this.quad);
    gl.deleteProgram(this.refineProgram.program); gl.deleteProgram(this.viewProgram.program);
    if (!gl.isContextLost()) gl.getExtension("WEBGL_lose_context")?.loseContext();
  }

  private texture(): WebGLTexture {
    const gl = this.gl, texture = gl.createTexture()!;
    gl.bindTexture(gl.TEXTURE_2D, texture);
    // Sizes are rarely powers of two: WebGL 1 then needs clamping and no mipmaps. The shaders mirror coordinates themselves.
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    return texture;
  }

  private bind(unit: number, texture: WebGLTexture, program: Program, name: string): void {
    const gl = this.gl;
    gl.activeTexture(gl.TEXTURE0 + unit);
    gl.bindTexture(gl.TEXTURE_2D, texture);
    gl.uniform1i(program.uniforms.get(name)!, unit);
  }

  private use(program: Program): Program {
    const gl = this.gl;
    gl.useProgram(program.program);
    const position = gl.getAttribLocation(program.program, "a_position");
    gl.enableVertexAttribArray(position);
    gl.vertexAttribPointer(position, 2, gl.FLOAT, false, 0, 0);
    return program;
  }

  private program(fragment: string, uniforms: string[]): Program {
    const gl = this.gl;
    const compile = (type: number, source: string) => {
      const shader = gl.createShader(type)!;
      gl.shaderSource(shader, source);
      gl.compileShader(shader);
      if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS) && !gl.isContextLost()) throw new Error("Shader: " + gl.getShaderInfoLog(shader));
      return shader;
    };
    const program = gl.createProgram()!;
    gl.attachShader(program, compile(gl.VERTEX_SHADER, vertex));
    gl.attachShader(program, compile(gl.FRAGMENT_SHADER, fragment));
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS) && !gl.isContextLost()) throw new Error("Shader: " + gl.getProgramInfoLog(program));
    return { program, uniforms: new Map(uniforms.map(name => [name, gl.getUniformLocation(program, name)])) };
  }
}
