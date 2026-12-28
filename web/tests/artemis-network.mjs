import { expect } from "@playwright/test";

// Apply ordered delay and a downstream bandwidth limit only to the
// disposable test viewer. The upstream is a local synthetic fixture.
async function shape(page, mbps, rtt) {
  const stats = { bytes: 0, frames: 0, worstQueueMs: 0, mode: "", painted: 0, maxOutstanding: 0 };
  const timers = new Set();
  let paused = false, disconnect, pauseNext;
  const delay = (fn, ms) => {
    const id = setTimeout(() => { timers.delete(id); if (!paused) fn(); }, ms);
    timers.add(id);
  };
  function reset() {
    for (const id of timers) clearTimeout(id);
    timers.clear();
  }
  await page.routeWebSocket("**/.locatedesk/view", socket => {
    const server = socket.connectToServer();
    disconnect = () => { reset(); server.close(); socket.close(); };
    let free = 0, sent = 0, acknowledged = 0;
    socket.onMessage(data => {
      const input = JSON.parse(data);
      if (input.type === "painted") {
        stats.painted++;
        if (input.view && input.frame >= pauseNext?.fullFrame && pauseNext.drawnMs === undefined)
          pauseNext.drawnMs = Math.round(performance.now() - pauseNext.resumed);
      }
      if (pauseNext?.hold(data, input)) return;
      delay(() => {
        if (input.type === "painted") acknowledged = input.frame;
        server.send(data);
      }, rtt / 2);
    });
    server.onMessage(data => {
      const bytes = typeof data === "string" ? Buffer.byteLength(data) : data.length;
      if (typeof data === "string" && data.startsWith("{")) stats.mode = JSON.parse(data).stream ?? stats.mode;
      pauseNext?.observe(stats.mode, Buffer.isBuffer(data));
      if (Buffer.isBuffer(data)) {
        stats.frames++;
        stats.maxOutstanding = Math.max(stats.maxOutstanding, ++sent - acknowledged);
      }
      const now = performance.now();
      free = Math.max(now, free) + bytes * 8 / (mbps * 1000);
      stats.worstQueueMs = Math.max(stats.worstQueueMs, Math.round(free - now));
      stats.bytes += bytes;
      delay(() => socket.send(data), free - now + rtt / 2);
    });
    socket.onClose(() => { reset(); server.close(); });
    server.onClose(() => { reset(); socket.close(); });
    // Simulate one suspended client, not a sustained slow connection.
    // Hold *all* outbound messages from the next ACK and flush in order.
    pauseNext = {
      queue: [], armed: false, count: 0, saver: false,
      hold(data, { type, frame }) {
        if (!this.armed || (!this.queue.length && type !== "painted")) return false;
        if (type === "painted") { this.count++; this.ack = frame; }
        if (!this.queue.length) delay(() => {
          this.armed = false;
          this.resumed = performance.now();
          acknowledged = this.ack;
          for (const item of this.queue.splice(0)) server.send(item);
        }, 750 + rtt / 2);
        this.queue.push(data);
        return true;
      },
      observe(mode, binary) {
        if (!this.resumed) return;
        if (mode === "saver") this.saver = true;
        if (binary && this.firstMs === undefined) this.firstMs = Math.round(performance.now() - this.resumed);
        if (binary && mode === "sharp" && !this.fullFrame) {
          this.fullFrame = sent + 1;
          this.fullMs = Math.round(performance.now() - this.resumed);
        }
      }
    };
  });
  return { stats, stall: () => { pauseNext.armed = true; return pauseNext; },
    limit: speed => { mbps = speed; }, disconnect: () => disconnect(),
    stop: () => { paused = true; reset(); } };
}

// No proxy, artificial delays or Node polling in the timed path. Sample
// only our synthetic indicator, in the viewer's clock, immediately after
// the real draw. This includes a pixel readback but not monitor scanout.
async function loopbackDisplay(desktop, open, quiet) {
  for (const width of [1000, 1440]) {
    const page = await desktop.newPage();
    try {
      await page.setViewportSize({ width, height: width === 1000 ? 855 : 900 });
      await open(page);
      await page.waitForTimeout(650);
      if (quiet) {
        await page.keyboard.press("Escape");
        await page.waitForTimeout(650);
      }
      const canvas = page.locator("canvas");
      await canvas.evaluate(screen => {
        const context = screen.getContext("2d"), draw = context.drawImage;
        const samples = window.drawSamples = [];
        let start, green = false, draws = 0;
        window.readDraws = () => draws;
        screen.addEventListener("pointerdown", () => { start = performance.now(); }, true);
        context.drawImage = function(...args) {
          draw.apply(this, args);
          draws++;
          if (start === undefined) return;
          const [r, g] = this.getImageData(screen.width - 25, screen.height - 25, 1, 1).data;
          if (green ? r > 155 && g < 80 : g > 130 && r < 80) {
            samples.push(Math.round(performance.now() - start));
            green = !green;
            start = undefined;
          }
        };
      });
      const point = await canvas.boundingBox();
      for (let n = 0; n < 21; n++) {
        await page.waitForTimeout(115 + (n * 29) % 177);
        await page.mouse.click(point.x + 45, point.y + 30);
        await page.waitForFunction(n => window.drawSamples.length > n, n, { polling: 20, timeout: 4000 });
      }
      const samples = await page.evaluate(() => window.drawSamples);
      const sorted = [...samples].sort((a, b) => a - b);
      expect(samples).toHaveLength(21);
      const draws = await page.evaluate(() => window.readDraws());
      if (quiet) expect(draws).toBeLessThan(60);
      console.log("Loopback pointer to canvas (ms)", { width, quiet, draws, median: sorted[10], p90: sorted[18], p95: sorted[19], samples });
    } finally { await page.close(); }
  }
}

// Local fixtures only. The profiles shape rendered frames, not the public
// website, and timings are observations rather than pass/fail performance SLAs.
export async function artemisNetwork(desktop, mobile, root, info) {
  const color = async (page, expected) => {
    await page.waitForFunction(expected => {
      const screen = document.querySelector("canvas");
      if (!screen || screen.width < 320 || document.querySelector(".browser-message")) return false;
      const [r, g, b] = screen.getContext("2d").getImageData(screen.width - 25, screen.height - 25, 1, 1).data;
      if (expected === "green") return g > 130 && r < 80;
      if (expected === "blue") return b > 155 && g < 90 && r < 80;
      return r > 155 && g < 80 && b < 90;
    }, expected, { polling: 32, timeout: 9000 });
  };
  const open = async page => {
    await page.goto(root);
    await page.getByRole("button", { name: /Artemis offline/ }).click();
    await color(page, "red");
  };
  const extended = process.env.LD_TEST_ARTEMIS_LATENCY === "1";
  if (extended) {
    await loopbackDisplay(desktop, open, false);
    await loopbackDisplay(desktop, open, true);
  }
  for (const [mbps, rtt] of [[100, 10], [8, 80], [2, 180], [0.75, 320]]) {
    const page = await desktop.newPage();
    await page.setViewportSize({ width: 1440, height: 900 });
    const { stats, stop, disconnect, limit, stall } = await shape(page, mbps, rtt);
    try {
      const entered = performance.now();
      await open(page);
      const openMs = Math.round(performance.now() - entered);
      const quality = page.getByRole("combobox", { name: "Stream quality" });
      await expect(quality).toHaveValue("auto");
      const canvas = page.locator("canvas");
      // Vary the phase of the clicks relative to the frame/ACK cadence.
      // The odd number of toggles leaves the indicator green in both runs.
      const samples = [];
      const start = performance.now(), initialBytes = stats.bytes;
      for (const pause of extended ? [1500, 850, 1325, 1875, 1030, 515, 1720] : [1500]) {
        await page.waitForTimeout(pause);
        const point = await canvas.boundingBox();
        const begin = performance.now();
        if (extended) await page.mouse.click(point.x + 45, point.y + 30);
        else await canvas.click({ position: { x: 45, y: 30 } });
        await color(page, samples.length % 2 ? "red" : "green");
        samples.push(Math.round(performance.now() - begin));
      }
      const kbps = Math.round(8 * (stats.bytes - initialBytes) / (performance.now() - start));
      const clickMs = [...samples].sort((a, b) => a - b)[Math.floor(samples.length / 2)];
      console.log("Offline Artemis display", { mbps, rtt, openMs, clickMs, samples, kbps, ...stats });
      expect(stats.frames).toBeGreaterThan(0);
      expect(stats.painted).toBeGreaterThan(0);
      expect(stats.maxOutstanding).toBeLessThanOrEqual(2);
      if (mbps <= 2) await expect.poll(() => stats.mode).toBe("saver");
      if (mbps === 100) {
        if (extended) {
          await expect.poll(() => stats.mode).toBe("sharp");
          const pause = stall();
          await expect.poll(() => pause.drawnMs, { timeout: 8000 }).toBeDefined();
          console.log("One 750 ms pause", { held: pause.count, saver: pause.saver,
            nextFrameMs: pause.firstMs, fullFrameMs: pause.fullMs, fullDrawnMs: pause.drawnMs });
          expect(pause.count).toBeGreaterThan(0);
          expect(pause.count).toBeLessThanOrEqual(2);
          expect(pause.saver).toBe(false);
          expect(stats.maxOutstanding).toBeLessThanOrEqual(2);
        }
        const bundle = await page.evaluate(() => performance.getEntriesByType("resource")
          .filter(r => r.name.includes("/.locatedesk/app.")).map(r => [r.encodedBodySize, r.decodedBodySize]));
        expect(bundle.length).toBe(2);
        for (const [wire, raw] of bundle) expect(wire).toBeLessThan(raw);
        await quality.selectOption("saver");
        await expect.poll(() => canvas.evaluate(c => c.width)).toBeLessThanOrEqual(1152);
        await canvas.click({ position: { x: 210, y: 28 } });
        await page.keyboard.type("sample");
        await color(page, "blue");
        await quality.selectOption("sharp");
        await expect.poll(() => canvas.evaluate(c => c.width)).toBe(1440);
        await page.screenshot({path:info.outputPath("artemis-sharp.png")});
        // Degrade and recover bandwidth on the same socket, then simulate
        // background/foreground transitions in a headless browser.
        await quality.selectOption("auto");
        await expect.poll(() => stats.mode).toBe("sharp");
        limit(1.75);
        await expect.poll(() => stats.mode, { timeout: 7000 }).toBe("saver");
        limit(100);
        await expect.poll(() => stats.mode, { timeout: 8000 }).toBe("sharp");
        const visibility = hidden => page.evaluate(value => {
          Object.defineProperty(document, "hidden", { configurable: true, value });
          document.dispatchEvent(new Event("visibilitychange"));
        }, hidden);
        await visibility(true);
        await page.waitForTimeout(350);
        const before = stats.frames;
        await page.waitForTimeout(400);
        expect(stats.frames).toBe(before);
        await visibility(false);
        await expect.poll(() => stats.frames).toBeGreaterThan(before);
        await color(page, "blue");
        await disconnect();
        await expect(page.getByRole("alert")).toBeVisible();
        await page.getByRole("button", {name:"Reconnect"}).click();
        await color(page, "red"); // no replay of the previous click/keyboard input
      }
    } finally { stop(); await page.close(); }
  }
  const phone = await mobile.newPage();
  await open(phone);
  expect(await phone.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await phone.locator("canvas").tap({ position:{ x:55, y:24 } });
  await color(phone, "green");
  await phone.screenshot({path:info.outputPath("artemis-mobile.png")});
  await phone.close();
}
