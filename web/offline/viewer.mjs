import { expect } from "@playwright/test";

const button = (page, name) => page.getByRole("button", { name, exact: true });
const sent = page => page.evaluate(() => window.sent);
const actions = page => page.evaluate(() => window.sent.filter(m =>
  ["down", "up", "move", "scroll", "text", "key", "cancel"].includes(m.type)));
const status = (page, view, layout, popup = false) => page.evaluate(({ view, layout, popup }) =>
  window.ws.receive(JSON.stringify({ view, layout, popup, host: popup ? "identity.invalid" : "app.invalid" })),
  { view, layout, popup });
const picture = page => page.evaluate(() => window.ws.receive(window.jpeg));
const ready = page => expect(button(page, "Reload website")).toBeEnabled();

// Control delivery of the host label, JPEG bytes and decode independently.
// No native socket, local listener or login page is involved.
async function setup(page, path, metrics = false) {
  await page.addInitScript(() => {
    window.sent = [];
    window.WebSocket = class {
      static OPEN = 1;
      readyState = 1;
      bufferedAmount = 0;
      constructor() {
        window.ws = this;
        queueMicrotask(() => this.onopen());
      }
      receive(data) { this.onmessage({ data }); }
      send(json) { window.sent.push(JSON.parse(json)); }
      close() { this.readyState = 3; this.onclose({ reason: "" }); }
    };
    window.site = { id: "s-test", name: "App", url: "https://app.invalid/", enabled: true, shared: true,
      browserStatus: "active", sharingVersion: 3, settings: { domains: ["other.invalid"] } };
    window.fetch = async path => Response.json(path === "/api/admin/network" ?
      { devices: [], updatedAt: new Date() } :
      { local: true, dashboard: { currentAddress: "127.0.0.1", devices: [], history: [], sites: [window.site] } });
  });
  await page.goto(path);
  if (path === "/admin") {
    await button(page, "Websites").click();
    await button(page, "Sign in again").click();
  }
  await expect.poll(async () => (await sent(page))[0]?.type).toBe("open");
  await page.evaluate(async metrics => {
    const canvas = document.createElement("canvas");
    window.jpeg = await new Promise(resolve => canvas.toBlob(resolve, "image/jpeg"));
    window.ws.receive(JSON.stringify({ stream: "sharp", delta: true, metrics }));
  }, metrics);
  await status(page, 1, 0);
  await picture(page);
  await ready(page);
}

async function checkPacing(page) {
  await setup(page, "/offline-view", true);
  const canvas = page.locator("canvas");
  const burst = () => canvas.evaluate(el => {
    const rect = el.getBoundingClientRect();
    for (let i = 0; i < 240; i++)
      el.dispatchEvent(new PointerEvent("pointermove", { pointerId: 1, pointerType: "mouse",
        clientX: rect.left + i, clientY: rect.top + 10 }));
    return window.sent.filter(m => m.type === "move");
  });
  const first = await burst();
  expect(first).toHaveLength(1);
  expect(first[0].tick).toBeGreaterThan(0);
  const reply = (receipt, data) => page.evaluate(note => window.ws.receive(JSON.stringify(note)), { receipt, ...data });
  await reply(first[0].tick, { dispatchMs: 2 });
  await expect.poll(async () => (await actions(page)).at(-1)?.x).toBe(239);
  const last = (await actions(page)).at(-1);
  // A pending hover must not land after a new press, even on a late receipt.
  await burst();
  await canvas.click({ position: { x: 55, y: 60 } });
  await reply(last.tick, { dispatchMs: 4 });
  const clicked = (await actions(page)).slice(-2);
  expect(clicked.map(m => [m.type, m.x, m.y])).toEqual([["down", 55, 60], ["up", 55, 60]]);
  await reply(clicked[1].tick, { dispatchMs: 7 });
  await page.keyboard.type("a");
  expect((await actions(page)).at(-1).value).toBe("a");
  const sample = (await sent(page)).filter(m => m.type === "probe").at(-1);
  await reply(sample.tick, { policy: { level: 1, reason: "client", deliveryMs: 49 } });
  const quality = page.getByLabel("Stream quality");
  await quality.selectOption("sharp");
  await button(page, "Display statistics").click();
  const panel = page.getByRole("region", { name: "Display statistics" });
  await expect(panel).toContainText("解碼負載");
  await expect(panel.locator("dt", { hasText: "Gateway dispatch" }).locator("+ dd")).toHaveText("7 ms");
  await page.reload();
  await expect.poll(async () => (await sent(page))[0]?.quality).toBe("sharp");
  await page.evaluate(() => window.ws.receive(JSON.stringify({ stream: "sharp", metrics: true, delta: true })));
  await status(page, 1, 0);
  await page.evaluate(async () => {
    window.jpeg = await new Promise(resolve => document.createElement("canvas").toBlob(resolve, "image/jpeg"));
  });
  await picture(page); await ready(page);
  await expect(quality).toHaveValue("sharp");
  await button(page, "Display statistics").click();
  await button(page, "Reset display settings").click();
  await expect(quality).toHaveValue("auto");
  await page.reload();
  await expect.poll(async () => (await sent(page))[0]?.quality).toBe("auto");
  await page.context().close();
  console.log("PASS viewer: hover credits, priority click, sampled ACK, quality persistence and reset.");
}

async function checkInput(page) {
  await setup(page, "/offline-view");
  const input = page.getByLabel("Website keyboard");
  await page.keyboard.type("a");
  await expect.poll(() => actions(page)).toContainEqual({ type: "text", view: 1, value: "a" });
  await input.evaluate(el => el.dispatchEvent(new CompositionEvent("compositionstart")));
  await status(page, 2, 0, true);
  await expect(button(page, "Reload website")).toBeDisabled();
  // Include a focused mobile keyboard, even if the desktop browser lost focus.
  await input.focus();
  await page.keyboard.type("not shown");
  await page.keyboard.press("Enter");
  await input.evaluate(el => {
    el.value = "paste";
    el.dispatchEvent(new InputEvent("input", { inputType: "insertFromPaste" }));
  });
  await picture(page);
  await ready(page);
  await input.evaluate(el => {
    el.value = "stale";
    el.dispatchEvent(new CompositionEvent("compositionend"));
    el.dispatchEvent(new CompositionEvent("compositionstart"));
    el.value = "新";
    el.dispatchEvent(new CompositionEvent("compositionend"));
  });
  await page.keyboard.press("Enter");
  expect(await actions(page)).toEqual([
    { type: "text", view: 1, value: "a" }, { type: "text", view: 2, value: "新" },
    { type: "key", view: 2, value: "Enter" }
  ]);

  const canvas = page.locator("canvas");
  const box = await canvas.boundingBox();
  await page.mouse.move(box.x + 32, box.y + 34);
  await page.mouse.down();
  await expect.poll(async () => (await actions(page)).at(-1)?.type).toBe("down");
  const count = (await actions(page)).length;
  const resize = async (width, layout) => {
    await page.setViewportSize({ width, height: 720 });
    await expect.poll(async () => (await sent(page)).filter(m => m.type === "resize").at(-1)?.layout).toBe(layout);
  };
  await resize(1024, 1);
  await picture(page); // Old JPEG already on the wire.
  await expect(button(page, "Reload website")).toBeDisabled();
  await status(page, 3, 1, true);
  await page.evaluate(() => {
    const decode = createImageBitmap;
    window.createImageBitmap = blob => new Promise(resolve => {
      window.finishDecode = () => { window.createImageBitmap = decode; resolve(decode(blob)); };
    });
  });
  await picture(page);
  await resize(840, 2);
  await resize(1024, 3);
  await page.evaluate(() => window.finishDecode());
  await status(page, 4, 2, true);
  await picture(page);
  // Discarded images must still release the limited delivery slots.
  await expect.poll(async () => (await sent(page)).filter(m => m.type === "painted").at(-1)?.frame).toBe(5);
  expect((await sent(page)).filter(m => m.type === "painted").at(-1).view).toBe(0);
  await status(page, 5, 3, true);
  await expect(button(page, "Reload website")).toBeDisabled();
  await page.mouse.wheel(0, 80);
  await input.focus();
  await page.keyboard.press("Enter");
  await picture(page);
  await ready(page);
  expect((await sent(page)).filter(m => m.type === "painted").at(-1).view).toBe(5);
  await page.mouse.up(); // The earlier press cannot finish in this layout.
  expect(await actions(page)).toHaveLength(count);
  await canvas.click({ position: { x: 35, y: 28 } });
  expect((await actions(page)).slice(-2)).toEqual([
    { type: "down", view: 5, x: 35, y: 28 }, { type: "up", view: 5, x: 35, y: 28 }
  ]);
  await page.context().close();
  console.log("PASS viewer: delayed popup, IME, rapid resize, obsolete decode, acknowledgments and interrupted press.");
}

async function checkDecisionNotices(page) {
  await setup(page, "/offline-view");
  const canvas = page.locator("canvas");
  const before = await canvas.boundingBox();
  const receive = decision => page.evaluate(decision =>
    window.ws.receive(JSON.stringify({ decision })), decision);
  await receive("queued");
  await expect(page.getByRole("status")).toContainText("Decisions queued");
  await receive("sending");
  await expect(page.getByRole("status")).toContainText("Sending decisions");
  await receive("confirmed");
  await expect(page.getByRole("status")).toContainText("confirmed your decisions");
  await receive("stopped");
  await expect(page.getByRole("alert")).toContainText("Not sent");
  await receive("unknown");
  await expect(page.getByRole("alert")).toContainText("Check Artemis History");
  await receive("unrecognized");
  expect(await canvas.boundingBox()).toEqual(before);
  await ready(page);
  await button(page, "Dismiss submission notice").click();
  await expect(page.getByRole("alert")).toHaveCount(0);
  await receive("queued");
  await status(page, 2, 0, true);
  await receive("clear");
  await picture(page);
  await expect(page.getByText("Decisions queued", { exact: false })).toHaveCount(0);
  await receive("sending");
  await receive("confirmed");
  await expect(page.getByRole("status")).toContainText("confirmed your decisions");
  await page.evaluate(() => window.ws.onclose({ reason: "Shared access changed." }));
  await expect(page.getByRole("alert")).toContainText("Shared access changed. Check Artemis History");
  await expect(page.getByText("Decisions queued", { exact: false })).toHaveCount(0);
  await expect(button(page, "Reconnect")).toBeVisible();
  expect(await actions(page)).toEqual([]);
  await page.context().close();
  console.log("PASS viewer: private decision status, unchanged viewport, dismissal and disconnect without replay.");
}

async function checkPreview(page) {
  await setup(page, "/admin");
  expect((await sent(page))[0].sharingVersion).toBe(3);
  await button(page, "Check sign-in").click();
  await picture(page);
  await expect(button(page, "Replace sign-in")).toBeDisabled();
  await page.evaluate(() => window.ws.receive("checking"));
  await status(page, 2, 0);
  await picture(page);
  await ready(page);
  await page.evaluate(() => {
    window.site = { ...window.site, sharingVersion: 4, settings: { domains: [] } };
    window.ws.close();
  });
  await expect(button(page, "Reconnect")).toHaveCount(0);
  await button(page, "Close preview").click();
  await expect(page.getByText("1 extra domain")).toHaveCount(0);
  await button(page, "Sign in again").click();
  await expect.poll(async () => (await sent(page)).filter(m => m.type === "open").at(-1)?.sharingVersion).toBe(4);
  await page.evaluate(() => window.ws.receive(JSON.stringify({ stream: "sharp" })));
  await status(page, 1, 0);
  await picture(page);
  await button(page, "Replace sign-in").click();
  expect((await sent(page)).find(m => m.type === "share").settings.domains).toEqual([]);
  await page.context().close();
  console.log("PASS preview: old settings cannot be resumed after disconnect; reopening uses the latest version.");
}

export async function checkViewer(newPage) {
  await checkInput(await newPage());
  await checkPacing(await newPage());
  await checkDecisionNotices(await newPage());
  await checkPreview(await newPage());
}
