// Exercise the real bundles in a browser without a listener, DNS, or a gateway.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { basename } from "node:path";
import { build } from "esbuild";
import { chromium } from "@playwright/test";

const origin = "http://desk.invalid";
const root = "../Gateway/wwwroot/";
const html = readFileSync(root + "index.html", "utf8");
const viewer = html.replace("app.js", "viewer.js").replace('id="root"',
  'id="root" data-host="app.invalid" data-name="Offline" data-portal="/"');
const { outputFiles } = await build({
  entryPoints: { app: "src/main.tsx", viewer: "src/viewer.tsx",
    "display-worker": "src/display-worker.ts", decoder: "src/display-decoder.ts" },
  bundle: true, write: false, format: "esm", outdir: "assets", minify: true, target: "es2022"
});
const assets = new Map(outputFiles.map(file => ["/assets/" + basename(file.path), file.contents]));
const browser = await chromium.launch({
  channel: process.env.LD_TEST_BROWSER ?? "chrome", headless: true,
  args: ["--disable-background-networking", "--host-resolver-rules=MAP * ~NOTFOUND", "--no-proxy-server"]
});
const errors = [];
async function newPage(context) {
  if (!context) {
    context = await browser.newContext({ baseURL: origin, serviceWorkers: "block", offline: true });
    await context.routeWebSocket("**/*", socket => socket.close());
    await context.route("**/*", route => {
      const url = new URL(route.request().url());
      if (url.origin !== origin) return route.abort();
      const key = url.pathname;
      if (key === "/" || key === "/admin" || key === "/offline-view")
        return route.fulfill({ contentType: "text/html", body: key === "/offline-view" ? viewer : html });
      if (assets.has(key)) return route.fulfill({
        contentType: key.endsWith(".js") ? "text/javascript" : "text/css", body: Buffer.from(assets.get(key))
      });
      if (key === "/desk.svg" || key === "/symbol.svg") return route.fulfill({ path: root + key.slice(1) });
      return route.abort();
    });
  }
  const page = await context.newPage();
  page.setDefaultTimeout(5000);
  page.on("pageerror", error => errors.push(error.message));
  await page.addInitScript(() => { delete window.SharedWorker; });
  return page;
}
try {
  const target = process.argv[2];
  if (target && !["viewer", "portal"].includes(target)) throw new Error("Expected viewer or portal");
  if (!target || target === "viewer") {
    await (await import("./viewer.mjs")).checkViewer(newPage);
    await (await import("./decoder.mjs")).checkDecoder(newPage);
    await (await import("./metrics.mjs")).checkMetrics(newPage);
  }
  if (!target || target === "portal") await (await import("./portal.mjs")).checkPortal(newPage);
  assert.deepEqual(errors, []);
} finally { await browser.close(); }
