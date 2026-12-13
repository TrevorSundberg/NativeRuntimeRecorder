// Browser tests for <depth-video>: serves this package, drives Chrome (or CHROME=path) with playwright-core, and checks
// what is drawn. Fixtures come from make-fixtures.sh.
import { createServer } from "node:http";
import { readFile, stat } from "node:fs/promises";
import { existsSync } from "node:fs";
import { extname, join, normalize, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright-core";
import { PNG } from "pngjs";

const root = resolve(fileURLToPath(new URL("..", import.meta.url)));
const types = { ".html": "text/html", ".js": "text/javascript", ".webm": "video/webm", ".map": "application/json" };
const server = createServer(async (request, response) => {
  try {
    const path = normalize(join(root, decodeURIComponent(new URL(request.url, "http://x").pathname)));
    if (!path.startsWith(root)) throw new Error("outside");
    const info = await stat(path);
    const bytes = await readFile(path);
    const headers = { "Content-Type": types[extname(path)] ?? "application/octet-stream", "Accept-Ranges": "bytes", "Cache-Control": "no-store" };
    const range = /bytes=(\d*)-(\d*)/.exec(request.headers.range ?? "");
    if (range) {
      const start = range[1] ? Number(range[1]) : info.size - Number(range[2]);
      const end = range[1] && range[2] ? Number(range[2]) : info.size - 1;
      response.writeHead(206, { ...headers, "Content-Range": `bytes ${start}-${end}/${info.size}`, "Content-Length": end - start + 1 });
      response.end(bytes.subarray(start, end + 1));
    } else { response.writeHead(200, { ...headers, "Content-Length": info.size }); response.end(bytes); }
  } catch { response.writeHead(404); response.end(); }
});
await new Promise(done => server.listen(0, "127.0.0.1", done));
const origin = `http://127.0.0.1:${server.address().port}`;

const candidates = [process.env.CHROME, "C:/Program Files/Google/Chrome/Application/chrome.exe", "/usr/bin/google-chrome", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"];
const executablePath = candidates.find(path => path && existsSync(path));
const browser = await chromium.launch({ executablePath, headless: true, args: ["--autoplay-policy=no-user-gesture-required", "--ignore-gpu-blocklist", "--enable-gpu"] });
const page = await browser.newPage({ viewport: { width: 2000, height: 1200 }, deviceScaleFactor: 1 });
const problems = [];
// The missing depth video's 404 is expected.
page.on("console", message => { if ((message.type() === "error" || message.type() === "warning") && !message.text().includes("404")) problems.push(message.text()); });
page.on("pageerror", error => problems.push(error.message));
await page.goto(`${origin}/test/page.html`);
await page.waitForFunction(() => customElements.get("depth-video"));

let failures = 0;
async function test(name, body) {
  try { await body(); console.log(`ok - ${name}`); }
  catch (error) { failures++; console.log(`not ok - ${name}\n  ${error.stack ?? error}`); }
}
function assert(condition, message) { if (!condition) throw new Error(message); }

// A player at 640x360, with options; resolves once its depth loaded (or failed to).
async function mount(html, waitForDepth = true) {
  await page.evaluate(async ({ html, waitForDepth }) => {
    document.body.innerHTML = html;
    const element = document.querySelector("depth-video");
    window.player = element;
    const video = element.video ?? element.querySelector("video");
    await new Promise(done => video.readyState >= 2 ? done() : video.addEventListener("loadeddata", done, { once: true }));
    if (waitForDepth) await new Promise((done, fail) => { if (element.hasDepth) done(); element.addEventListener("depthchange", done, { once: true }); setTimeout(() => fail(new Error("no depth")), 10000); });
  }, { html, waitForDepth });
}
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

await test("playing, depth follows every presented frame", async () => {
  await page.evaluate(() => { player.tiltTarget = [1, 0]; window.presented = 0; const video = player.video; const count = () => { presented++; video.requestVideoFrameCallback(count); }; video.requestVideoFrameCallback(count); video.loop = true; void video.play(); });
  for (let i = 0; i < 24; ++i) {
    await page.waitForTimeout(97);
    const image = await capture();
    const [x, run] = square(image, ...band);
    console.log(`  # playing sample ${i}: square at ${x}, ${run} columns`);
    assert(run >= 74, `square split while playing (sample ${i}): ${run} columns`);
  }
  const presented = await page.evaluate(() => { player.video.pause(); return presented; });
  assert(presented > 20, `video frames presented while its picture is hidden: ${presented}`);
});

await test("the 3D button turns it off and on", async () => {
  await page.locator("depth-video").evaluate(element => element.shadowRoot.querySelector("button").click());
  await frames(3);
  let state = await page.evaluate(() => ({ on: player.depth3D, canvas: getComputedStyle(player.shadowRoot.querySelector("canvas")).display, position: player.video.style.objectPosition }));
  assert(!state.on && state.canvas === "none" && state.position === "", JSON.stringify(state));
  await page.locator("depth-video").evaluate(element => element.shadowRoot.querySelector("button").click());
  await frames(3);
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

await test("profile: 1080p, turned and playing", async () => {
  await mount(`<depth-video id="big" depth-src="fixtures/clip1080.depth.webm" smoothing="0"><video muted loop src="fixtures/clip1080.webm"></video></depth-video>`);
  const result = await page.evaluate(async () => {
    const canvas = player.shadowRoot.querySelector("canvas");
    player.tiltTarget = [0.7, 0.4];
    await player.video.play();
    const times = [];
    let last = performance.now();
    await new Promise(done => { const step = now => { times.push(now - last); last = now; times.length < 180 ? requestAnimationFrame(step) : done(); }; requestAnimationFrame(step); });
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
    return { gpu: info ? gl.getParameter(info.UNMASKED_RENDERER_WEBGL) : "unknown", frameMedian: times[90], frame95: times[171], stats: player.renderStats, view, refine: withRefine - view };
  });
  console.log(`  # ${JSON.stringify(result)}`);
  assert(result.frameMedian < 34, `frames took ${result.frameMedian} ms`);
});

console.log(problems.length ? `# console problems:\n${problems.join("\n")}` : "# no console errors or warnings");
await browser.close();
server.close();
process.exit(failures || problems.length ? 1 : 0);
