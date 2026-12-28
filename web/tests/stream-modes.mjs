import { expect } from "@playwright/test";

// An offline, changing report with a known indicator. No account, screen
// sharing, system device access or public signaling / connectivity service.
export async function streamModes(desktop, root, revoke, info) {
  async function open() {
    const page = await desktop.newPage();
    await page.setViewportSize({ width: 1000, height: 855 });
    const wire = { full: 0, delta: 0, bytes: 0 };
    page.on("websocket", ws => ws.on("framereceived", ({payload}) => {
      if (!Buffer.isBuffer(payload)) return;
      if (payload.subarray(0, 4).toString() === "LDD1") wire.delta++;
      else wire.full++;
      wire.bytes += payload.length;
    }));
    await page.addInitScript(() => {
      const draw = CanvasRenderingContext2D.prototype.drawImage;
      window.drawn = 0;
      window.media = 0;
      CanvasRenderingContext2D.prototype.drawImage = function(...args) {
        draw.apply(this, args);
        window.drawn++;
        if (args[0] instanceof HTMLVideoElement) window.media++;
      };
      window.RTCPeerConnection = class extends RTCPeerConnection {
        constructor(...args) { super(...args); window.peer = this; }
      };
    });
    await page.goto(root);
    await page.getByRole("button", { name: /Artemis offline/ }).click();
    await expect(page.getByRole("button", { name: "Reload website" })).toBeEnabled();
    return { page, wire, quality: page.getByLabel("Stream quality") };
  }

  const { page, wire, quality } = await open();
  const canvas = page.locator("canvas");
  const color = async expected => expect.poll(() => canvas.evaluate(c => {
    const [r,g,b] = c.getContext("2d").getImageData(c.width - 25, c.height - 25, 1, 1).data;
    return g > 120 && r < 95 ? "green" : b > 130 && g < 100 ? "blue" : r > 140 && g < 100 ? "red" : "unknown";
  })).toBe(expected);
  try {
    await color("red");
    await expect.poll(() => wire.delta).toBeGreaterThan(1);
    await quality.selectOption("classic");
    const full = wire.full;
    await expect.poll(() => wire.full).toBeGreaterThan(full + 2);
    const settled = wire.delta;
    await expect.poll(() => wire.full).toBeGreaterThan(full + 5);
    expect(wire.delta).toBe(settled);
    await quality.selectOption("ultra");
    await expect.poll(() => wire.delta).toBeGreaterThan(settled);
    await page.getByRole("button", { name: "Display statistics" }).click();
    const panel = page.getByRole("region", { name: "Display statistics" });
    await expect(panel).toContainText("Navigation to commit");
    await expect(panel).toContainText("Mbps");
    await expect(panel.locator('dt:has-text("Socket RTT") + dd')).toHaveText(/\d+ ms/);
    await expect(panel.locator('dt:has-text("Processing") + dd')).toContainText("Worker");
    await page.screenshot({path:info.outputPath("display-statistics.png")});
    await page.getByRole("button", { name: "Close statistics" }).click();
    const before = { ...wire };
    const count = await page.evaluate(() => window.drawn);
    const started = performance.now();
    await page.waitForTimeout(1600);
    const draws = await page.evaluate(() => window.drawn) - count;
    const ms = performance.now() - started;
    console.log("Ultra passive table", { fps: +(draws * 1000 / ms).toFixed(1), full: wire.full - before.full,
      delta: wire.delta - before.delta, kbps: Math.round(8 * (wire.bytes - before.bytes) / ms) });
    await canvas.hover({position:{x:150,y:150}});
    await page.mouse.wheel(0, 90);
    await color("blue");
    await canvas.click({position:{x:45,y:30}});
    await color("green");

    if (process.env.LD_TEST_VIDEO !== "1") return;
    await quality.selectOption("video");
    await expect(page.locator(".video-status")).toContainText("WebRTC", {timeout:12000});
    await expect.poll(() => page.evaluate(() => window.media)).toBeGreaterThan(10);
    const peer = await page.evaluate(async () => {
      const report = await window.peer.getStats();
      const inbound = [...report.values()].find(r => r.type === "inbound-rtp");
      return { codec: report.get(inbound.codecId).mimeType, frames: inbound.framesDecoded,
        width: inbound.frameWidth, fps: inbound.framesPerSecond };
    });
    console.log("WebRTC playback", peer);
    expect(peer.frames).toBeGreaterThan(0);
    await canvas.click({position:{x:45,y:30}});
    await color("red");
    await page.screenshot({path:info.outputPath("video.png")});
    // The second viewer has a valid grant, but not a second encoder slot.
    const second = await open();
    try {
      await second.quality.selectOption("video");
      await expect(second.quality).toHaveValue("ultra", {timeout:11000});
      await expect(second.page.locator(".video-status")).toContainText("unavailable");
      await expect.poll(() => second.wire.delta).toBeGreaterThan(1);
      await expect(quality).toHaveValue("video");
    } finally { await second.page.close(); }

    // Drop the media path only. The tab and its latest red result must
    // survive, and the receiver must reclaim the slot without reconnecting.
    await page.evaluate(() => window.peer.close());
    await expect(quality).toHaveValue("ultra", {timeout:5000});
    await color("red");
    await quality.selectOption("video");
    await expect(page.locator(".video-status")).toContainText("WebRTC", {timeout:12000});
    await page.setViewportSize({width:920,height:780});
    await expect(quality).toHaveValue("ultra");
    await expect.poll(() => page.evaluate(() => window.peer.connectionState)).toBe("closed");
    await expect.poll(() => canvas.evaluate(c => c.width)).toBe(920);
    await color("red");
    await page.waitForTimeout(1100); // respect offer rate limit
    await quality.selectOption("video");
    await expect(page.locator(".video-status")).toContainText("WebRTC", {timeout:12000});
    await revoke();
    await expect(page.getByRole("alert")).toContainText("session ended");
    expect(await page.evaluate(() => window.peer.connectionState)).toBe("closed");
  } finally { await page.close(); }
}
