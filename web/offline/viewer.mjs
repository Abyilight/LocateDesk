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
async function setup(page, path) {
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
  await page.evaluate(async () => {
    const canvas = document.createElement("canvas");
    window.jpeg = await new Promise(resolve => canvas.toBlob(resolve, "image/jpeg"));
    window.ws.receive(JSON.stringify({ stream: "sharp" }));
  });
  await status(page, 1, 0);
  await picture(page);
  await ready(page);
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
  await checkPreview(await newPage());
}
