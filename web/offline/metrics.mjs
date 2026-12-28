import { expect } from "@playwright/test";
import { build } from "esbuild";

// Drive the local clocks explicitly: no socket, browser throttling or sleeps.
export async function checkMetrics(newPage) {
  const page = await newPage();
  try {
    const { outputFiles } = await build({
      entryPoints: ["src/stream-metrics.ts"], bundle: true, write: false,
      format: "iife", globalName: "timing", target: "es2022"
    });
    await page.addScriptTag({ content: outputFiles[0].text });
    const data = await page.evaluate(() => {
      let now = 10, hidden = false, tick;
      Object.defineProperty(performance, "now", { value: () => now, configurable: true });
      Object.defineProperty(document, "hidden", { get: () => hidden, configurable: true });
      const { setInterval, clearInterval } = window;
      window.setInterval = fn => { tick = fn; return 1; };
      window.clearInterval = () => { tick = undefined; };
      const visibility = value => {
        hidden = value;
        document.dispatchEvent(new Event("visibilitychange"));
      };
      try {
        const stats = new timing.StreamMetrics();
        const cleanup = stats.startMonitoring();
        for (let i = 0; i < 120; i++) stats.picture(999, 999, 1000, 800, false);
        for (let i = 1; i <= 120; i++) stats.picture(2, i, 900, 720, true);
        stats.probe(8); stats.probe(12); stats.probe(9);
        stats.input(35, 15);
        stats.draw(false); now += 24; stats.draw(false);
        now += 326; tick();
        const feedback = [stats.takeBusyMs(), stats.takeBusyMs()];
        now += 700; stats.draw(false); tick();
        now += 2100;
        feedback.push(stats.takeBusyMs());
        const values = stats.recent();
        visibility(true);
        const paused = !tick;
        stats.probe(800);
        stats.input(800);
        visibility(false);
        now += 100; stats.draw(false);
        const resumed = stats.recent();
        now += 31_000;
        const expired = Object.values(stats.recent()).every(v => v === undefined);
        cleanup();
        visibility(false);
        return { values, feedback, paused, resumed, expired, stopped: !tick };
      } finally {
        window.setInterval = setInterval;
        window.clearInterval = clearInterval;
        delete document.hidden;
        delete performance.now;
      }
    });
    expect(data.values).toEqual({ restore: 2, decode: 114, gap: 24, lag: 450, rtt: 9, jitter: 4,
      response: 35, dispatch: 15, extra: 11 });
    expect(data.feedback).toEqual([100, 0, 0]);
    expect(data.resumed).toEqual(data.values);
    expect(data.paused && data.expired && data.stopped).toBe(true);
    console.log("PASS metrics: bounded windows, percentiles, idle gaps, visibility and one-shot busy feedback.");
    const settings = await build({ entryPoints: ["src/display-settings.ts"], bundle: true, write: false,
      format: "iife", globalName: "display", target: "es2022" });
    await page.goto("/");
    await page.addScriptTag({ content: settings.outputFiles[0].text });
    const choices = await page.evaluate(() => {
      let now = 1;
      Object.defineProperty(performance, "now", { value: () => now, configurable: true });
      const create = () => new display.DisplaySettings(true);
      const model = create();
      const observe = (reason, level, count) => {
        for (let i = 0; i < count; i++, now += 400) model.observe({ reason, level, deliveryMs: 60 });
        return create().initialLevel;
      };
      const hints = [observe("delivery", 2, 50), observe("busy", 1, 5), observe("client", 3, 35)];
      const preview = new display.DisplaySettings(false);
      preview.select("sharp");
      hints.push(create().initialLevel, observe("normal", 0, 40));
      model.select("ultra"); model.select("video");
      const mode = create().mode;
      model.select("auto");
      localStorage.setItem("locatedesk-display-hint-v1", JSON.stringify({ level: 2, at: Date.now() - 86400001 }));
      hints.push(create().initialLevel);
      localStorage.setItem("locatedesk-display-mode-v1", "bad value");
      localStorage.setItem("locatedesk-display-hint-v1", "{");
      const fallback = create().mode;
      Object.defineProperty(window, "localStorage", { get() { throw new Error("denied"); } });
      const privateWindow = create();
      privateWindow.select("classic");
      return { hints, mode, fallback, inMemory: privateWindow.mode };
    });
    expect(choices).toEqual({ hints: [0, 0, 2, 2, 0, 0], mode: "ultra", fallback: "auto", inMemory: "classic" });
    console.log("PASS preferences: client-only evidence, expiry, auto recovery, private preview, corrupt and denied storage.");
  } finally { await page.context().close(); }
}
