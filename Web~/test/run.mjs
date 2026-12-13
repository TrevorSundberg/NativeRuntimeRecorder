// Browser tests for <depth-video>: serves this package, drives Chrome (or CHROME=path) with playwright-core, and checks
// what is drawn. Fixtures come from make-fixtures.sh.
import { createServer } from "node:http";
import { readFile, stat } from "node:fs/promises";
import { existsSync } from "node:fs";
import { extname, join, normalize, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { chromium, webkit } from "playwright-core";
import { PNG } from "pngjs";

const root = resolve(fileURLToPath(new URL("..", import.meta.url)));
const types = { ".html": "text/html", ".js": "text/javascript", ".webm": "video/webm", ".map": "application/json" };
const server = createServer(async (request, response) => {
  try {
    const path = normalize(join(root, decodeURIComponent(new URL(request.url, "http://x").pathname)));
    if (!path.startsWith(root)) throw new Error("outside");
    const info = await stat(path);
    const bytes = await readFile(path);
    // ?delay=ms answers late; ?throttle=bytes-per-second sends the body slowly (a slow network, so the video must buffer).
    const query = new URL(request.url, "http://x").searchParams;
    const delay = Number(query.get("delay") ?? 0), rate = Number(query.get("throttle") ?? 0);
    if (delay) await new Promise(done => setTimeout(done, delay));
    const send = async body => {
      if (!rate) return response.end(body);
      for (let at = 0; at < body.length && !response.destroyed; at += 8192) {
        response.write(body.subarray(at, at + 8192));
        await new Promise(done => setTimeout(done, 8192 / rate * 1000));
      }
      response.end();
    };
    const headers = { "Content-Type": types[extname(path)] ?? "application/octet-stream", "Accept-Ranges": "bytes", "Cache-Control": "no-store" };
    const range = /bytes=(\d*)-(\d*)/.exec(request.headers.range ?? "");
    if (range) {
      const start = range[1] ? Number(range[1]) : info.size - Number(range[2]);
      const end = range[1] && range[2] ? Number(range[2]) : info.size - 1;
      response.writeHead(206, { ...headers, "Content-Range": `bytes ${start}-${end}/${info.size}`, "Content-Length": end - start + 1 });
      await send(bytes.subarray(start, end + 1));
    } else { response.writeHead(200, { ...headers, "Content-Length": info.size }); await send(bytes); }
  } catch { response.writeHead(404); response.end(); }
});
await new Promise(done => server.listen(0, "127.0.0.1", done));
const origin = `http://127.0.0.1:${server.address().port}`;

const candidates = [process.env.CHROME, "C:/Program Files/Google/Chrome/Application/chrome.exe", "/usr/bin/google-chrome", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"];
const executablePath = candidates.find(path => path && existsSync(path));
// BROWSER=webkit runs Playwright's WebKit (Safari's engine; install it with npx playwright-core install webkit) instead.
const browser = process.env.BROWSER === "webkit" ? await webkit.launch({ headless: true })
  : await chromium.launch({ executablePath, headless: true, args: ["--autoplay-policy=no-user-gesture-required", "--ignore-gpu-blocklist", "--enable-gpu"] });
const page = await browser.newPage({ viewport: { width: 2000, height: 1200 }, deviceScaleFactor: 1 });
const problems = [];
// The missing depth video's 404 is expected.
// Not problems: missing fixtures some tests ask for, and the driver's performance notes on the profile's own readPixels. Drawn in
// software, the browser now and then loses a WebGL context itself (and logs it); the element recovers, as the tests check.
let software = false;
const ignored = text => text.includes("404") || /GL Driver Message \(OpenGL, Performance/.test(text) || (software && text.includes("CONTEXT_LOST_WEBGL"));
// Each problem is reported with the test that was running.
let current = "setup";
page.on("console", message => { if ((message.type() === "error" || message.type() === "warning") && !ignored(message.text())) problems.push(`[${current}] ${message.text()}`); });
page.on("pageerror", error => problems.push(`[${current}] ${error.message}`));
await page.goto(`${origin}/test/page.html`);
await page.waitForFunction(() => customElements.get("depth-video"));
// Without a GPU (WebGL drawn in software) the element plays flat unless told otherwise: these tests opt in with software-3d to
// check the view itself, and leave out what only a GPU can do (smooth playback, frame times).
const renderer = await page.evaluate(() => { const gl = document.createElement("canvas").getContext("webgl"), info = gl.getExtension("WEBGL_debug_renderer_info"); return String(gl.getParameter(info ? info.UNMASKED_RENDERER_WEBGL : gl.RENDERER)); });
software = /swiftshader|llvmpipe|softpipe|lavapipe|software|basic render/i.test(renderer);
console.log(`# WebGL: ${renderer}${software ? " (software)" : ""}`);

let failures = 0;
async function test(name, body) {
  current = name;
  try { await body(); console.log(`ok - ${name}`); }
  catch (error) { failures++; console.log(`not ok - ${name}\n  ${error.stack ?? error}`); }
}
function assert(condition, message) { if (!condition) throw new Error(message); }

// A player at 640x360, with options; resolves once its depth loaded (or failed to).
async function mount(html, waitForDepth = true) {
  await page.evaluate(async ({ html, waitForDepth, software }) => {
    document.body.innerHTML = software && !html.includes("data-plain") ? html.replace(/<depth-video(?=[\s>])/g, "<depth-video software-3d") : html;
    const element = document.querySelector("depth-video");
    window.player = element;
    const video = element.video ?? element.querySelector("video");
    await new Promise(done => video.readyState >= 2 ? done() : video.addEventListener("loadeddata", done, { once: true }));
    if (waitForDepth) await new Promise((done, fail) => { if (element.hasDepth) done(); element.addEventListener("depthchange", done, { once: true }); setTimeout(() => fail(new Error("no depth")), 10000); });
  }, { html, waitForDepth, software });
}
// Until the 3D view is drawn (its frame's depth decoded): at once with a GPU, a moment later drawn in software. The caller checks.
const shown = () => page.waitForFunction(() => getComputedStyle(player.shadowRoot.querySelector("canvas")).display === "block", null, { timeout: 5000 }).catch(() => undefined);
const frames = (count = 3) => page.evaluate(count => new Promise(done => { const step = () => --count ? requestAnimationFrame(step) : done(); requestAnimationFrame(step); }), count);
async function seek(time) {
  await page.evaluate(time => new Promise(done => { const video = player.video; video.pause(); video.addEventListener("seeked", done, { once: true }); video.currentTime = time; }), time);
  await frames(6);
}
// The picture as RGBA rows.
async function capture(selector = "depth-video") {
  const box = await page.locator(selector).boundingBox();
  const png = PNG.sync.read(await page.screenshot({ clip: box }));
  return { width: png.width, height: png.height, at: (x, y) => png.data.subarray((y * png.width + x) * 4, (y * png.width + x) * 4 + 3) };
}
// The square's white columns in a band of rows inside it: [first column, longest run].
function square(image, top, bottom, from = 0, to = image.width) {
  let best = 0, bestStart = -1, run = 0, start = -1;
  for (let x = from; x < to; ++x) {
    let white = 0;
    for (let y = top; y < bottom; ++y) { const [r, g, b] = image.at(x, y); if (r > 225 && g > 225 && b > 225) ++white; }
    if (white >= (bottom - top) * 0.9) { if (run++ === 0) start = x; if (run > best) { best = run; bestStart = start; } } else run = 0;
  }
  return [bestStart, best];
}
const band = [140 + 12, 140 + 80 - 12]; // The square's rows at 640x360, inset.
const fixture = `<depth-video depth-src="fixtures/clip.depth.webm" max-angle="10" smoothing="0"><video muted playsinline preload="auto" src="fixtures/clip.webm"></video></depth-video>`;

await test("loads depth and shows the 3D button, on", async () => {
  await mount(fixture);
  const state = await page.evaluate(() => ({ has: player.hasDepth, on: player.depth3D, toggle: getComputedStyle(player.shadowRoot.querySelector("button")).display, pressed: player.shadowRoot.querySelector("button").getAttribute("aria-pressed") }));
  assert(state.has && state.on && state.toggle === "block" && state.pressed === "true", JSON.stringify(state));
});

await test("straight on, the picture is the video itself", async () => {
  await seek(1);
  const state = await page.evaluate(() => ({ canvas: getComputedStyle(player.shadowRoot.querySelector("canvas")).display, position: player.video.style.objectPosition }));
  assert(state.canvas === "none" && state.position === "", JSON.stringify(state));
});

await test("turned, the near square moves against the background and stays whole, at any frame", async () => {
  for (const time of [0.5, 1.37, 2.2]) {
    await page.evaluate(() => { player.tiltTarget = [0, 0]; });
    await seek(time);
    const flat = await capture();
    // The square's left edge: 480 pixels a second, wrapping every 480.
    const expected = Math.round(Math.floor(time * 30 + 1e-6) / 30 * 480) % 480;
    const [flatX, flatRun] = square(flat, ...band, Math.max(0, expected - 20), Math.min(640, expected + 100));
    assert(Math.abs(flatX - expected) <= 2 && flatRun >= 78, `flat square at ${time}: ${flatX} (${expected} expected), ${flatRun} columns`);
    await page.evaluate(() => { player.tiltTarget = [1, 0]; });
    await frames(4);
    const state = await page.evaluate(() => ({ canvas: getComputedStyle(player.shadowRoot.querySelector("canvas")).display, position: player.video.style.objectPosition }));
    assert(state.canvas === "block" && state.position.startsWith("-100000px"), JSON.stringify(state));
    const turned = await capture();
    const [x, run] = square(turned, ...band, Math.max(0, flatX - 40), Math.min(640, flatX + 120));
    // Depth 200: v = 0.83, 0.33 in front of the focus; offset -0.5 sin(10°) / (16/9) = -0.049: 10 pixels left, less the
    // pixel or two of edge that depth filtering softens.
    assert(x - flatX <= -6 && x - flatX >= -12, `turned square at ${time}: ${x}, flat ${flatX}`);
    assert(run >= 74, `the square split at ${time} (depth out of step): ${run} columns`);
    console.log(`  # ${time}s: square ${flatX} -> ${x}, ${run} columns`);
  }
});

await test("turning during playback starts at once, without holding playback for depth", async () => {
  await mount(fixture);
  await page.evaluate(() => { player.tiltTarget = [0, 0]; window.holds = 0; player.video.addEventListener("pause", () => holds++); player.video.loop = true; void player.video.play(); });
  // Straight on and playing, well past the opening frames, then turned and back, three times.
  await page.waitForTimeout(1200);
  for (let i = 0; i < 3; ++i) {
    await page.evaluate(() => { player.tiltTarget = [1, 0]; });
    await page.waitForTimeout(350);
    const [x, run] = square(await capture(), ...band);
    const drawn = await page.evaluate(() => getComputedStyle(player.shadowRoot.querySelector("canvas")).display);
    console.log(`  # turn ${i}: ${drawn}, square at ${x}, ${run} columns`);
    assert(drawn === "block", `turn ${i} did not show the 3D view`);
    if (x > 2) assert(run >= 74, `square split right after turning (turn ${i}): ${run} columns at ${x}`);
    await page.evaluate(() => { player.tiltTarget = [0, 0]; });
    await page.waitForTimeout(700);
  }
  const holds = await page.evaluate(() => { const counted = holds; player.video.pause(); return counted; });
  if (!software) assert(holds === 0, `turning during playback held it for depth ${holds} times`);
});

await test("playing, depth follows every presented frame", async () => {
  await page.evaluate(() => { player.tiltTarget = [1, 0]; window.presented = 0; window.holds = 0; player.video.addEventListener("pause", () => holds++); const video = player.video; const count = () => { presented++; video.requestVideoFrameCallback(count); }; video.requestVideoFrameCallback(count); video.loop = true; void video.play(); });
  for (let i = 0; i < 24; ++i) {
    await page.waitForTimeout(97);
    const image = await capture();
    const [x, run] = square(image, ...band);
    console.log(`  # playing sample ${i}: square at ${x}, ${run} columns`);
    // At the left edge the square is cut by the picture's border (it wraps there), not by depth out of step.
    if (x > 2) assert(run >= 74, `square split while playing (sample ${i}): ${run} columns at ${x}`);
  }
  const [presented, holds] = await page.evaluate(() => { const counted = holds; player.video.pause(); return [presented, counted]; });
  assert(presented > 20, `video frames presented while its picture is hidden: ${presented}`);
  if (!software) assert(holds === 0, `smooth playback was held for depth ${holds} times`);
});

await test("the 3D button turns it off and on", async () => {
  await page.locator("depth-video").evaluate(element => element.shadowRoot.querySelector("button").click());
  await frames(3);
  let state = await page.evaluate(() => ({ on: player.depth3D, canvas: getComputedStyle(player.shadowRoot.querySelector("canvas")).display, position: player.video.style.objectPosition }));
  assert(!state.on && state.canvas === "none" && state.position === "", JSON.stringify(state));
  await page.locator("depth-video").evaluate(element => element.shadowRoot.querySelector("button").click());
  await shown();
  state = await page.evaluate(() => ({ on: player.depth3D, canvas: getComputedStyle(player.shadowRoot.querySelector("canvas")).display }));
  assert(state.on && state.canvas === "block", JSON.stringify(state));
});

await test("the mouse turns the view and leaving returns it straight on", async () => {
  await page.evaluate(() => { player.tiltTarget = null; });
  const box = await page.locator("depth-video").boundingBox();
  await page.mouse.move(box.x + box.width - 2, box.y + box.height / 2);
  await frames(3);
  let tilt = await page.evaluate(() => player.currentTilt);
  assert(tilt[0] > 0.95 && Math.abs(tilt[1]) < 0.05, JSON.stringify(tilt));
  await page.mouse.move(box.x + box.width + 50, box.y + box.height + 50);
  await frames(3);
  tilt = await page.evaluate(() => player.currentTilt);
  const canvas = await page.evaluate(() => getComputedStyle(player.shadowRoot.querySelector("canvas")).display);
  assert(tilt[0] === 0 && tilt[1] === 0 && canvas === "none", JSON.stringify({ tilt, canvas }));
});

await test("turning a phone turns the view, relative to how it is held, and the mouse is ignored then", async () => {
  await mount(fixture);
  await seek(1);
  // Engines that refuse to construct a DeviceOrientationEvent (WebKit on Linux) get a plain event with the same fields.
  const turn = (beta, gamma) => page.evaluate(([beta, gamma]) => {
    let event;
    try { event = new DeviceOrientationEvent("deviceorientation", { alpha: 0, beta, gamma }); }
    catch { event = Object.defineProperties(new Event("deviceorientation"), { alpha: { value: 0 }, beta: { value: beta }, gamma: { value: gamma } }); }
    window.dispatchEvent(event);
  }, [beta, gamma]);
  const tilt = () => page.evaluate(() => player.currentTilt);
  await page.evaluate(() => { player.tiltTarget = null; });
  // Held at 40 degrees forward: that is straight on.
  await turn(40, 0);
  await frames(3);
  let now = await tilt();
  assert(Math.abs(now[0]) < 0.01 && Math.abs(now[1]) < 0.01, `held still: ${JSON.stringify(now)}`);
  // Portrait: rolling it 10 degrees (half the default 20 degree range) turns the view sideways; tipping it forward, up.
  await turn(40, 10);
  await frames(3);
  now = await tilt();
  assert(Math.abs(now[0] + 0.5) < 0.05 && Math.abs(now[1]) < 0.05, `rolled: ${JSON.stringify(now)}`);
  await shown();
  const drawn = await page.evaluate(() => getComputedStyle(player.shadowRoot.querySelector("canvas")).display);
  assert(drawn === "block", `the 3D view is not shown when the phone turns: ${drawn}`);
  await turn(50, 0);
  await frames(3);
  now = await tilt();
  assert(now[1] > 0.3 && Math.abs(now[0]) < 0.2, `tipped: ${JSON.stringify(now)}`);
  // The mouse no longer steers once the device reports its orientation.
  const box = await page.locator("depth-video").boundingBox();
  await page.mouse.move(box.x + 4, box.y + box.height - 4);
  await frames(3);
  const after = await tilt();
  assert(Math.abs(after[0] - now[0]) < 0.05 && Math.abs(after[1] - now[1]) < 0.05, `the mouse moved it: ${JSON.stringify(after)}`);
  // Held turned, the neutral pose follows: after a few seconds the view is mostly back to straight on.
  for (let i = 0; i < 30; ++i) { await turn(40, 10); await page.waitForTimeout(100); }
  now = await tilt();
  assert(Math.abs(now[0]) < 0.25, `held turned for 3 s: ${JSON.stringify(now)}`);
  // Landscape (the screen rotated 90 degrees): the axes swap.
  // Held from window too: WebKit may otherwise collect the orientation object, and the overridden angle with it.
  await page.evaluate(() => { window.heldOrientation = screen.orientation; Object.defineProperty(screen.orientation, "angle", { configurable: true, get: () => 90 }); });
  await page.waitForTimeout(1100);
  await turn(40, 0);
  await turn(30, 0);
  await frames(3);
  now = await tilt();
  await page.evaluate(() => { delete screen.orientation.angle; delete window.heldOrientation; });
  assert(now[0] > 0.4 && Math.abs(now[1]) < 0.05, `landscape, tipped back: ${JSON.stringify(now)}`);
});

await test("finds Name.depth.webm with depth-src=auto, and its own video from src", async () => {
  await mount(`<depth-video depth-src="auto" src="fixtures/clip.webm" muted controls></depth-video>`);
  const state = await page.evaluate(() => ({ has: player.hasDepth, own: !!player.shadowRoot.querySelector("video"), controls: player.video.controls }));
  assert(state.has && state.own && state.controls, JSON.stringify(state));
});

await test("without a depth video it is a plain video, with no 3D button", async () => {
  for (const html of [
    `<depth-video depth-src="fixtures/missing.depth.webm"><video muted src="fixtures/clip.webm"></video></depth-video>`,
    `<depth-video><video muted src="fixtures/clip.webm"></video></depth-video>`]) {
    await mount(html, false);
    await page.waitForTimeout(500);
    const box = await page.locator("depth-video").boundingBox();
    await page.mouse.move(box.x + box.width - 2, box.y + 10);
    await frames(4);
    const state = await page.evaluate(() => ({ has: player.hasDepth, toggle: getComputedStyle(player.shadowRoot.querySelector("button")).display, canvas: getComputedStyle(player.shadowRoot.querySelector("canvas")).display }));
    assert(!state.has && state.toggle === "none" && state.canvas === "none", JSON.stringify(state));
  }
});

await test("holds playback until the depth video arrives, then plays in 3D", async () => {
  await mount(`<depth-video depth-src="fixtures/clip.depth.webm?delay=1500" max-angle="10" smoothing="0"><video muted playsinline preload="auto" src="fixtures/clip.webm"></video></depth-video>`, false);
  await page.evaluate(() => { player.tiltTarget = [1, 0]; void player.video.play().catch(() => {}); });
  await page.waitForTimeout(600);
  let state = await page.evaluate(() => ({ held: player.waitingForDepth, attribute: player.hasAttribute("waiting"), paused: player.video.paused, time: player.video.currentTime, has: player.hasDepth }));
  assert(state.held && state.attribute && state.paused && state.time < 0.1 && !state.has, `while the depth video loads: ${JSON.stringify(state)}`);
  await page.waitForFunction(() => player.hasDepth, null, { timeout: 10000 });
  await page.waitForTimeout(700);
  state = await page.evaluate(() => ({ held: player.waitingForDepth, attribute: player.hasAttribute("waiting"), paused: player.video.paused, time: player.video.currentTime }));
  assert(!state.held && !state.attribute && !state.paused && state.time > 0.3, `once it arrived: ${JSON.stringify(state)}`);
  const [x, run] = square(await capture(), ...band);
  assert(run >= 74, `square split after the held start: ${run} columns at ${x}`);
  await page.evaluate(() => player.video.pause());
});

await test("buffering: a slowly loading video keeps its depth in step", async () => {
  await mount(`<depth-video depth-src="fixtures/clip.depth.webm" max-angle="10" smoothing="0"><video muted playsinline preload="auto" src="fixtures/clip.webm?throttle=60000"></video></depth-video>`);
  await page.evaluate(() => { window.stalls = 0; player.video.addEventListener("waiting", () => stalls++); player.tiltTarget = [1, 0]; void player.video.play(); });
  let samples = 0;
  const end = Date.now() + 12000;
  while (Date.now() < end && !(await page.evaluate(() => player.video.ended))) {
    await page.waitForTimeout(150);
    const [x, run] = square(await capture(), ...band);
    // At the left edge the square is cut by the picture's border (it wraps there), not by depth out of step.
    if (x > 2) assert(run >= 74, `square split while buffering (sample ${samples}): ${run} columns at ${x}`);
    ++samples;
  }
  const state = await page.evaluate(() => ({ stalls, time: player.video.currentTime, ended: player.video.ended }));
  console.log(`  # ${samples} samples, ${state.stalls} stalls, reached ${state.time.toFixed(2)} s`);
  assert(state.stalls >= 1 && samples >= 10, `the throttled video never had to wait for data: ${JSON.stringify(state)}`);
  await page.evaluate(() => player.video.pause());
});

await test("seeking while playing shows the new frame, never the one before the seek", async () => {
  await mount(fixture);
  await page.evaluate(() => new Promise(done => { player.tiltTarget = [1, 0]; player.video.addEventListener("seeked", done, { once: true }); player.video.currentTime = 0.5; }));
  await page.evaluate(() => player.video.play());
  await page.waitForTimeout(300); // About 0.8 s: the square near x 380.
  await page.evaluate(() => new Promise(done => { player.video.addEventListener("seeked", done, { once: true }); player.video.currentTime = 2.2; }));
  // Drawn in software, each screenshot takes long enough for the square to move on: once the seek's frame has its depth
  // (playback no longer held for it), play a moment and pause there.
  if (software) await page.evaluate(() => new Promise(done => {
    const check = () => player.hasAttribute("waiting") ? requestAnimationFrame(check) : setTimeout(() => { player.video.pause(); done(); }, 150);
    check();
  }));
  // From 2.2 s the square starts near x 96 and moves 16 pixels a frame: any picture showing it past x 300 is from before the seek.
  for (let i = 0; i < 3; ++i) {
    const [x, run] = square(await capture(), ...band);
    assert(run >= 74 && x >= 70 && x < 300, `after the seek (sample ${i}): square at ${x}, ${run} columns`);
  }
  await shown();
  const state = await page.evaluate(() => { player.video.pause(); return { time: player.video.currentTime, canvas: getComputedStyle(player.shadowRoot.querySelector("canvas")).display }; });
  assert(state.time > 2.2 && state.canvas === "block", JSON.stringify(state));
});

await test("two local files: a recording and its depth video picked from disk play in 3D, in step", async () => {
  // The page pairs the picked files by name (Name.depth.webm is the depth) and plays them from object URLs.
  await page.evaluate(() => {
    document.body.innerHTML = '<input type="file" multiple accept=".webm">';
    window.picked = new Promise(done => document.querySelector("input").addEventListener("change", event => {
      const files = [...event.target.files], depth = files.find(file => /\.depth\.webm$/i.test(file.name)), video = files.find(file => file !== depth);
      done({ video: URL.createObjectURL(video), depth: URL.createObjectURL(depth) });
    }, { once: true }));
  });
  await page.locator("input").setInputFiles([join(root, "test/fixtures/clip.depth.webm"), join(root, "test/fixtures/clip.webm")]);
  const urls = await page.evaluate(() => picked);
  assert(urls.video.startsWith("blob:") && urls.depth.startsWith("blob:"), JSON.stringify(urls));
  await mount(`<depth-video depth-src="${urls.depth}" max-angle="10" smoothing="0"><video muted playsinline preload="auto" src="${urls.video}"></video></depth-video>`);
  for (const time of [0.5, 2.2]) {
    await page.evaluate(() => { player.tiltTarget = [0, 0]; });
    await seek(time);
    const [flatX] = square(await capture(), ...band);
    await page.evaluate(() => { player.tiltTarget = [1, 0]; });
    await frames(4);
    const [x, run] = square(await capture(), ...band, Math.max(0, flatX - 40), Math.min(640, flatX + 120));
    assert(x - flatX <= -6 && x - flatX >= -12 && run >= 74, `local files at ${time}: square ${flatX} -> ${x}, ${run} columns`);
    console.log(`  # local files ${time}s: square ${flatX} -> ${x}, ${run} columns`);
  }
});

await test("profile: 1080p, turned and playing", async () => {
  await mount(`<depth-video id="big" depth-src="fixtures/clip1080.depth.webm" smoothing="0"><video muted loop src="fixtures/clip1080.webm"></video></depth-video>`);
  const result = await page.evaluate(async () => {
    const canvas = player.shadowRoot.querySelector("canvas");
    player.tiltTarget = [0.7, 0.4];
    let holds = 0;
    player.video.addEventListener("pause", () => holds++);
    await player.video.play();
    const times = [];
    let last = performance.now();
    await new Promise(done => { const step = now => { times.push(now - last); last = now; times.length < 180 ? requestAnimationFrame(step) : done(); }; requestAnimationFrame(step); });
    const held = holds;
    player.video.pause();
    const gl = canvas.getContext("webgl");
    const info = gl.getExtension("WEBGL_debug_renderer_info");
    // GPU time: the view alone, then with the per-frame depth refinement, each finished before timing the next.
    const renderer = player.renderer;
    const settings = player.settings;
    const pixel = new Uint8Array(4);
    const time = (refine) => {
      const start = performance.now();
      for (let i = 0; i < 30; ++i) {
        if (refine) renderer.refinedCurrent = false;
        renderer.draw(settings, [-0.02, 0.01], 12, [0, 0, 1920, 1080], [0, 0, 0]);
        gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);
      }
      return (performance.now() - start) / 30;
    };
    time(true);
    const view = time(false), withRefine = time(true);
    times.sort((a, b) => a - b);
    return { holds: held, gpu: info ? gl.getParameter(info.UNMASKED_RENDERER_WEBGL) : "unknown", frameMedian: times[90], frame95: times[171], stats: player.renderStats, view, refine: withRefine - view };
  });
  console.log(`  # ${JSON.stringify(result)}`);
  if (!software) assert(result.frameMedian < 34, `frames took ${result.frameMedian} ms`);
  if (!software) assert(result.holds === 0, `1080p playback was held for depth ${result.holds} times`);
});

await test("WebGL drawn in software: a plain video with the reason in the console, unless software-3d", async () => {
  const infos = [];
  const listen = message => { if (message.type() === "info") infos.push(message.text()); };
  page.on("console", listen);
  try {
    await mount(`<depth-video data-plain depth-src="fixtures/clip.depth.webm"><video muted playsinline preload="auto" src="fixtures/clip.webm"></video></depth-video>`, false);
    await page.waitForTimeout(1500);
    const state = await page.evaluate(() => ({ has: player.hasDepth, toggle: getComputedStyle(player.shadowRoot.querySelector("button")).display }));
    if (software) {
      assert(!state.has && state.toggle === "none", `software rendering offered 3D: ${JSON.stringify(state)}`);
      assert(infos.some(text => text.includes("drawn in software")), `no reason in the console: ${infos.join(" | ")}`);
      await page.evaluate(() => player.setAttribute("software-3d", ""));
      await page.waitForFunction(() => player.hasDepth, null, { timeout: 10000 });
    } else assert(state.has && state.toggle === "block", `a GPU was taken for software rendering: ${JSON.stringify(state)}`);
  } finally { page.off("console", listen); }
});

console.log(problems.length ? `# console problems:\n${problems.join("\n")}` : "# no console errors or warnings");
await browser.close();
server.close();
process.exit(failures || problems.length ? 1 : 0);
