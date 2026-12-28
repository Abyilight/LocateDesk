import { test, expect } from "@playwright/test";
import { randomUUID } from "node:crypto";
import { artemisNetwork } from "./artemis-network.mjs";
import { streamModes } from "./stream-modes.mjs";

test("private setup, same sign-in across devices, isolated tabs, replacement and revocation", async ({ page: admin, browser, baseURL }, info) => {
  test.setTimeout(process.env.LD_TEST_ARTEMIS_LATENCY === "1" ? 255_000 : 180_000);
  const ip = process.env.LD_TEST_IP ?? "127.0.0.1";
  const root = `http://${ip}:${ip === "127.0.0.1" ? 5195 : 5194}`;
  const desktop = await browser.newContext();
  const mobile = await browser.newContext({ viewport: { width: 390, height: 820 }, isMobile: true, hasTouch: true });
  const a = await desktop.newPage();
  const b = await mobile.newPage();
  // The viewer uses a fast local IP even when Chrome estimates slow internet.
  await a.addInitScript(() => Object.defineProperty(navigator, "connection", {
    value: { saveData: false, downlink: 1.35, effectiveType: "2g" }
  }));
  const issues = [];
  for (const page of [a, b, admin]) page.on("pageerror", err => issues.push(err.message));
  const screenshot = (page, name) => page.screenshot({ path: info.outputPath(name + ".png") });
  const post = (path, data) => admin.request.post(baseURL + "/api/admin/" + path,
    { data, headers: { Origin: baseURL, "X-Desk": "1" } });
  const get = async () => (await admin.request.get(baseURL + "/api/admin")).json();
  const account = randomUUID();
  await a.goto(root);
  await admin.goto("/admin");
  await admin.locator("[name=password]").fill(account);
  await admin.locator("[name=confirm]").fill(account);
  await admin.getByRole("button", { name: "Create password and sign in" }).click();
  const allow = admin.getByRole("row").filter({ hasText: "This device" }).getByRole("switch");
  await allow.click();
  await expect(a.getByRole("combobox")).toBeVisible();
  await admin.getByRole("button", { name: "Websites" }).click();
  const demo = "https://shared.locatedesk.test/start";
  const newSite = async (name, url = demo) => {
    const response = await post("sites/new", { action: "create", name, url });
    expect(response.status()).toBe(204);
    return (await get()).dashboard.sites.find(site => site.name === name).id;
  };
  const id = await newSite("Shared workstation");
  const card = name => admin.getByRole("article").filter({ hasText: name });
  const main = card("Shared workstation");
  const open = page => page.getByRole("button", { name: /Shared workstation/ });
  const dialog = admin.getByRole("dialog");
  const enable = admin.getByRole("button", { name: "Enable shared access" });
  const canvas = page => page.locator("canvas");
  const state = async page => canvas(page).evaluate(screen => {
    const [r, g, b] = screen.getContext("2d").getImageData(screen.width - 30, screen.height - 30, 1, 1).data;
    if (r > 150 && b > 150 && g < 90) return "second";
    if (r > 175 && g > 135 && b < 100) return "identity";
    if (r > 150 && g < 80) return "signed out";
    if (g > 140 && r < 80) return "signed in";
    if (b > 150 && g < 90) return "typed";
    return [r, g, b].join(",");
  });
  async function check(page, expected) {
    await expect(canvas(page)).toBeVisible();
    await expect.poll(async () => (await page.locator(".browser-message[role=alert]").textContent({ timeout: 100 }).catch(() => null)) ||
      await state(page), { timeout: 15000 }).toBe(expected);
  }
  const preview = "/api/admin/sites/" + id + "/preview";
  expect((await a.request.get(root + preview)).status()).toBe(403);
  expect((await b.request.get(baseURL + preview)).status()).toBe(401);
  expect((await admin.request.get(baseURL + preview, { headers: { Origin: root } })).status()).toBe(403);
  expect((await admin.request.get(baseURL + preview, { headers: { Origin: baseURL } })).status()).toBe(400);

  await test.step("Only a local administrator can publish a sign-in", async () => {
    await main.getByRole("button", { name: "Shared access" }).click();
    await check(admin, "signed out");
    await canvas(admin).click({ position: { x: 55, y: 32 } });
    await check(admin, "signed in");
    await dialog.getByRole("button", { name: "Check sign-in" }).click();
    await expect(dialog.getByText(/Private check/)).toBeVisible();
    await check(admin, "signed in");
    await screenshot(admin, "setup");
    expect((await get()).dashboard.sites.find(site => site.id === id).shared).toBe(false);
    await expect(open(a)).not.toContainText("Shared access");
    await enable.click();
    await expect(dialog).toHaveCount(0);
    await expect(open(a)).toContainText("Shared access");
    await screenshot(admin, "sharing");
  });
  await test.step("Clean, independent browsers receive the same server login, never the site storage", async () => {
    await b.goto(baseURL);
    const native = await browser.newPage({ viewport: { width: 360, height: 720 } });
    await native.goto(root);
    const modes = native.getByRole("group", { name: "Shared workstation" });
    await expect(modes).toContainText("Shared access");
    await expect(modes).toContainText("Use my own sign-in");
    expect(await native.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    // Only stub the external document; exercise the real device-bound
    // grant and require a separate native origin, never the shared tab.
    await native.route("**/start", route => route.fulfill({ contentType: "text/html",
      body: "<button onclick='this.innerText=\"Local response\"'>Independent</button>" }));
    const launched = native.waitForRequest(root + "/launch/web");
    await modes.getByRole("button", { name: /Native/ }).click();
    expect(new URLSearchParams((await launched).postData()).get("address")).toBe(demo);
    await native.getByRole("button", { name: "Independent" }).click();
    await expect(native.getByText("Local response")).toBeVisible();
    await expect(canvas(native)).toHaveCount(0);
    expect(await native.evaluate(() => localStorage.getItem("demo"))).toBeNull();
    const independent = new URL(native.url());
    expect(independent.hostname).toBe(ip);
    expect(independent.origin).not.toBe(root);
    await native.close();
    await Promise.all([open(a).click(), open(b).click()]);
    await check(a, "signed in"); await check(b, "signed in");
    expect(independent.origin).not.toBe(new URL(a.url()).origin);
    // Frame control must also be available on non-Artemis hosts, independently per viewer.
    const quality = page => page.getByRole("combobox", { name: "Stream quality" });
    await quality(a).selectOption("sharp");
    await expect.poll(() => canvas(a).evaluate(c => c.width)).toBeGreaterThan(1152);
    await quality(a).selectOption("saver");
    await expect.poll(() => canvas(a).evaluate(c => c.width)).toBeLessThanOrEqual(1152);
    await expect(quality(b)).toHaveValue("auto");
    await quality(a).selectOption("auto");
    await expect.poll(() => canvas(a).evaluate(c => c.width)).toBeGreaterThan(1152);
    expect(new URL(a.url()).hostname).toBe(ip);
    expect(new URL(b.url()).hostname).toBe("view-" + id + ".localhost");
    for (const page of [a, b]) {
      expect(await page.evaluate(() => localStorage.getItem("demo"))).toBeNull();
      expect((await page.context().cookies()).some(c => c.name === "enabled")).toBe(false);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    }
    await screenshot(b, "mobile");
    const forbidden = async first => a.evaluate(message => new Promise((resolve, reject) => {
      const socket = new WebSocket("ws://" + location.host + "/.locatedesk/view");
      let tried = false;
      socket.onopen = () => socket.send(JSON.stringify({ type: "open", width: 600, height: 450, value: message }));
      socket.onmessage = () => {
        if (message !== "/start") { socket.close(); reject(new Error("Unexpected page")); }
        else if (!tried) { tried = true; socket.send(JSON.stringify({ type: "share" })); }
      };
      socket.onclose = event => resolve([event.code, tried]);
    }), first);
    expect(await forbidden("//another.test")).toEqual([1011, false]);
    expect(await forbidden("/start")).toEqual([1011, true]);
    await canvas(a).click({ position: { x: 60, y: 108 } });
    await a.keyboard.type("tab");
    await check(a, "typed"); await check(b, "signed in");
    await a.reload();
    await check(a, "signed in");
  });
  await test.step("Two live accounts for the same URL have independent grants, permissions and history", async () => {
    const secondId = await newSite("Second profile");
    const second = card("Second profile");
    await card("Second profile").getByRole("button", { name: "Shared access" }).click();
    await check(admin, "signed out");
    await canvas(admin).click({ position: { x: 55, y: 175 } });
    await check(admin, "second");
    await enable.click();
    await expect(dialog).toHaveCount(0);
    const other = await a.context().newPage();
    await other.goto(root);
    const bar = other.getByRole("combobox");
    await bar.fill(demo); await bar.press("Enter");
    const picker = other.getByRole("dialog", { name: "Choose a shortcut" });
    await expect(picker).toBeVisible();
    await screenshot(other, "choose-profile");
    await picker.getByRole("button", { name: /Second profile/ }).click();
    await check(other, "second");
    expect(new URL(other.url()).origin).not.toBe(new URL(a.url()).origin);
    const history = await a.context().newPage();
    await history.goto(root);
    await history.getByRole("button", { name: "History" }).click();
    const rows = history.getByRole("grid", { name: "History" }).getByRole("row");
    await expect(rows).toHaveCount(2);
    await expect(rows.first()).toContainText("Second profile");
    await expect(rows.last()).toContainText("Shared workstation");
    await rows.first().getByRole("button", { name: /Remove from history/ }).click();
    await expect(rows).toHaveCount(1);
    await expect(rows.first()).toContainText("Shared workstation");
    await history.close();

    const audience = second.getByRole("button", { name: /Manage devices/ });
    await audience.click();
    await dialog.getByLabel(/All eligible devices/).uncheck();
    await screenshot(admin, "website-devices");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(other.getByRole("alert")).toContainText("session ended");
    await expect(second.getByText("Shared access on")).toBeVisible();
    const restricted = (await get()).dashboard.sites.find(s => s.id === secondId);
    expect(restricted.deviceIds).toEqual([]);
    await other.goto(root);
    await expect(open(other)).toBeVisible();
    await expect(other.getByRole("button", { name: /Second profile/ })).toHaveCount(0);
    await check(a, "signed in"); await check(b, "signed in");
    await audience.click();
    await dialog.getByLabel(/Local server/).check();
    await dialog.getByRole("button", { name: "Save" }).click();
    await other.getByRole("button", { name: /Second profile/ }).click();
    await check(other, "second");
    const view = await (await other.request.get(root + "/api/client")).json();
    expect(view.device.sites.find(s => s.id === secondId)).not.toHaveProperty("deviceIds");
    await main.getByRole("button", { name: "Sign in again" }).click();
    await check(admin, "signed out");
    await dialog.getByRole("button", { name: "Cancel" }).click();
    await check(a, "signed in"); await check(other, "second");
    await second.getByRole("button", { name: "Turn off" }).click();
    await dialog.getByRole("button", { name: "Confirm" }).click();
    await expect(other.getByRole("alert")).toContainText("session ended");
    await a.reload(); await check(a, "signed in");
    await other.close();
    await screenshot(admin, "two-profiles");
  });
  await test.step("Private sign-in can redirect to another HTTPS host but only share after returning", async () => {
    const redirect = await newSite("Redirect sign-in", "https://shared.locatedesk.test/sso");
    // A disabled button is not the security boundary: even a direct message
    // from the administrator cannot publish the identity provider's page.
    const refused = await admin.evaluate(id => new Promise(resolve => {
      const ws = new WebSocket("ws://" + location.host + "/api/admin/sites/" + id + "/preview");
      ws.onopen = () => ws.send(JSON.stringify({ type: "open", width: 720, height: 480, sharingVersion: 0 }));
      ws.onmessage = e => {
        if (typeof e.data === "string" && e.data.includes("identity.locatedesk.test"))
          ws.send(JSON.stringify({ type: "share" }));
      };
      ws.onclose = e => resolve(e.reason);
    }), redirect);
    expect(refused).toContain("Return to the configured website");
    expect((await get()).dashboard.sites.find(s => s.id === redirect).shared).toBe(false);
    await card("Redirect sign-in").getByRole("button", { name: "Shared access" }).click();
    await check(admin, "identity");
    await expect(dialog.locator(".browser-origin")).toHaveText("identity.locatedesk.test");
    await expect(enable).toBeDisabled();
    await canvas(admin).click({ position: { x: 55, y: 32 } });
    await check(admin, "signed in");
    await expect(dialog.locator(".browser-origin")).toHaveText("shared.locatedesk.test");
    await expect(enable).toBeEnabled();
    await enable.click();
    const tab = await b.context().newPage();
    await tab.goto(baseURL);
    await tab.getByRole("button", { name: /Redirect sign-in/ }).click();
    await check(tab, "signed in");
    await tab.close();
  });
  await test.step("A failed ordinary check can switch to independent tab logins without signing in again", async () => {
    const limited = await newSite("Tab only", "https://shared.locatedesk.test/tab-only");
    const filter = admin.getByRole("searchbox", { name: "Find a website or domain" });
    await filter.fill("tab only");
    await expect(admin.getByRole("article")).toHaveCount(1);
    await card("Tab only").getByRole("button", { name: "Shared access" }).click();
    await check(admin, "signed out");
    await canvas(admin).click({ position: { x: 55, y: 32 } });
    await check(admin, "signed in");
    await dialog.getByRole("button", { name: "Check sign-in" }).click();
    await expect(dialog.getByText(/Private check/)).toBeVisible();
    await check(admin, "signed out");
    expect((await get()).dashboard.sites.find(s => s.id === limited).shared).toBe(false);
    await dialog.getByRole("button", { name: "Try tab mode" }).click();
    await check(admin, "signed in");
    await expect(dialog.getByText(/Tab mode is on/)).toBeVisible();
    await enable.click();
    await expect(dialog).toHaveCount(0);
    expect((await get()).dashboard.sites.find(s => s.id === limited).settings.tabMode).toBe(true);
    const tabs = await Promise.all([desktop.newPage(), mobile.newPage()]);
    await Promise.all(tabs.map(async page => {
      await page.goto(root);
      await page.getByRole("button", { name: /Tab only/ }).click();
      await check(page, "signed in");
      expect(await page.evaluate(() => sessionStorage.getItem("demo"))).toBeNull();
    }));
    await canvas(tabs[0]).click({ position: { x: 55, y: 175 } });
    await check(tabs[0], "second"); await check(tabs[1], "signed in");
    await tabs[0].reload(); await check(tabs[0], "signed in");
    await Promise.all(tabs.map(t => t.close()));
    await filter.clear();
    await screenshot(admin, "manage-websites");
    await admin.setViewportSize({ width: 375, height: 812 });
    await expect(card("Second profile").getByRole("button", { name: /Manage devices/ })).toBeVisible();
    expect(await admin.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await screenshot(admin, "manage-mobile");
    await admin.setViewportSize({ width: 1380, height: 850 });
    await check(a, "signed in");
  });
  await test.step("Real popup sign-in returns to the opener, while viewers only see app windows", async () => {
    await newSite("Popup login", "https://shared.locatedesk.test/popup");
    await card("Popup login").getByRole("button", { name: "Shared access" }).click();
    await check(admin, "signed out");
    const click = page => canvas(page).click({ position: { x: 55, y: 32 } });
    await click(admin);
    await check(admin, "identity");
    await expect(dialog.locator(".browser-origin")).toHaveText("identity.locatedesk.test");
    await expect(enable).toBeDisabled();
    await expect(dialog.getByRole("button", { name: "Check sign-in" })).toBeDisabled();
    await screenshot(admin, "private-popup");
    await dialog.getByRole("button", { name: "Close popup" }).click();
    await check(admin, "signed out");
    await click(admin); await check(admin, "identity");
    await click(admin); await check(admin, "signed in");
    await expect(dialog.locator(".browser-origin")).toHaveText("shared.locatedesk.test");
    await enable.click();
    const client = await desktop.newPage();
    await client.goto(root);
    await client.getByRole("button", { name: /Popup login/ }).click();
    await check(client, "signed in");
    // A provider popup is not authorized by its earlier use for setup.
    await click(client);
    await client.waitForTimeout(450);
    await expect(client.locator(".browser-origin")).toHaveText("shared.locatedesk.test");
    await check(client, "signed in");
    await canvas(client).click({ position: { x: 55, y: 175 } });
    await check(client, "typed");
    await client.getByRole("button", { name: "Close popup" }).click();
    await check(client, "signed in");
    await client.close();
  });
  await test.step("Only explicitly approved app domains extend a single shortcut", async () => {
    const multi = await newSite("Multiple domains", "https://shared.locatedesk.test/multi");
    await card("Multiple domains").getByRole("button", { name: "Shared access" }).click();
    const origin = admin.locator(".browser-origin");
    await expect(origin).toHaveText("app.locatedesk.test");
    await check(admin, "signed out");
    await expect(enable).toBeDisabled();
    await admin.getByRole("button", { name: "Site options" }).click();
    const options = admin.getByRole("dialog", { name: "Site options" });
    const input = options.getByLabel("Additional app domain");
    await input.fill("*.locatedesk.test");
    await options.getByRole("button", { name: "Add", exact: true }).click();
    await expect(options.getByRole("alert")).toContainText("without a path");
    await input.clear();
    await screenshot(admin, "site-options");
    await options.getByRole("button", { name: "Add app.locatedesk.test" }).click();
    await options.getByRole("button", { name: "Apply" }).click();
    await canvas(admin).click({ position: { x: 55, y: 32 } });
    await check(admin, "signed in");
    await dialog.getByRole("button", { name: "Check sign-in" }).click();
    await expect(dialog.getByText(/Private check/)).toBeVisible();
    await expect(origin).toHaveText("app.locatedesk.test");
    await check(admin, "signed in");
    await enable.click(); await expect(dialog).toHaveCount(0);
    expect((await get()).dashboard.sites.find(s => s.id === multi).settings.domains).toEqual(["app.locatedesk.test"]);
    expect((await get()).dashboard.sites.find(s => s.id === id).settings.domains).toEqual([]);
    const client = await mobile.newPage();
    await client.goto(root);
    await client.getByRole("button", { name: /Multiple domains/ }).click();
    await check(client, "signed in");
    await expect(client.locator(".browser-origin")).toHaveText("app.locatedesk.test");
    const view = await (await client.request.get(root + "/api/client")).json();
    expect(view.device.sites.find(s => s.id === multi)).not.toHaveProperty("settings");
    await client.close();
    await card("Multiple domains").getByRole("button", { name: "Sign in again" }).click();
    await expect(origin).toHaveText("app.locatedesk.test");
    await check(admin, "signed out");
    const replace = dialog.getByRole("button", { name: "Replace sign-in" });
    await expect(replace).toBeEnabled();
    await admin.getByRole("button", { name: "Site options" }).click();
    await options.getByRole("button", { name: "Remove app.locatedesk.test" }).click();
    await options.getByRole("button", { name: "Apply" }).click();
    await expect(replace).toBeDisabled();
    await dialog.getByRole("button", { name: "Cancel" }).click();
    expect((await get()).dashboard.sites.find(s => s.id === multi).settings.domains).toEqual(["app.locatedesk.test"]);
  });
  await test.step("An app with a dedicated login URL can open a hash-routed home on devices", async () => {
    const landingId = await newSite("App start page", "https://shared.locatedesk.test/login-form");
    await card("App start page").getByRole("button", { name: "Shared access" }).click();
    await check(admin, "signed out");
    await canvas(admin).click({ position: { x: 55, y: 32 } });
    await check(admin, "signed in");
    await dialog.getByRole("button", { name: "Check sign-in" }).click();
    await check(admin, "signed out");
    await admin.setViewportSize({ width: 375, height: 812 });
    // The previous desktop picture can still be active when setViewportSize
    // returns. Wait for the phone-sized capture before clicking the toolbar:
    // the resize retires the old target and briefly disables its controls.
    await expect.poll(() => canvas(admin).evaluate(c => c.width)).toBeLessThanOrEqual(375);
    await check(admin, "signed out");
    await admin.getByRole("button", { name: "Site options" }).click();
    const options = admin.getByRole("dialog", { name: "Site options" });
    const start = options.getByLabel(/Device start page/);
    await start.fill("https://unlisted.locatedesk.test/app");
    await options.getByRole("button", { name: "Apply" }).click();
    await expect(options.getByRole("alert")).toContainText("listed app domains");
    const home = "https://shared.locatedesk.test/app#/orders";
    await start.fill(home);
    expect(await options.evaluate(d => d.scrollWidth <= d.clientWidth)).toBe(true);
    await screenshot(admin, "site-options-mobile");
    await options.getByRole("button", { name: "Apply" }).click();
    await check(admin, "signed in");
    await enable.click();
    await expect(dialog).toHaveCount(0);
    await admin.setViewportSize({ width: 1380, height: 850 });
    expect((await get()).dashboard.sites.find(s => s.id === landingId).settings.startUrl).toBe(home);
    const tab = await desktop.newPage();
    await tab.goto(root);
    await tab.getByRole("button", { name: /App start page/ }).click();
    await check(tab, "signed in");
    await tab.close();
  });
  await test.step("A link outside this shortcut leaves the active document and other devices intact", async () => {
    const tab = await desktop.newPage();
    await tab.goto(new URL("/external", a.url()).href);
    await check(tab, "signed in");
    await canvas(tab).click({ position: { x: 55, y: 106 } });
    await tab.keyboard.type("tab");
    await check(tab, "typed");
    await canvas(tab).click({ position: { x: 55, y: 32 } });
    const notice = tab.locator(".outside-notice");
    await expect(notice).toContainText("identity.locatedesk.test");
    await expect(notice).not.toContainText("private");
    await expect(tab.locator(".browser-origin")).toHaveText("shared.locatedesk.test");
    await expect(a.locator(".outside-notice")).toHaveCount(0);
    await tab.getByRole("button", { name: "Dismiss notice" }).click();
    await check(tab, "typed"); await check(a, "signed in");
    await tab.close();
  });
  await test.step("A device block interrupts both tabs, restoring permission still needs a new grant", async () => {
    await admin.getByRole("button", { name: "Devices", exact: true }).click();
    await allow.click();
    for (const page of [a, b]) {
      await expect(page.getByRole("alert")).toContainText("session ended");
      expect(await page.evaluate(async () => (await fetch(location.href)).status)).toBe(403);
    }
    await allow.click(); await a.goto(root);
    await open(a).click(); await check(a, "signed in");
    await admin.getByRole("button", { name: "Websites" }).click();
  });
  await test.step("Replace, disable and stop flush the live sign-in and old grants", async () => {
    await main.getByRole("button", { name: "Sign in again" }).click();
    await check(admin, "signed out");
    await canvas(admin).click({ position: { x: 55, y: 32 } });
    await check(admin, "signed in");
    await dialog.getByRole("button", { name: "Replace sign-in" }).click();
    await expect(a.getByRole("alert")).toContainText("session ended");
    await a.goto(root); await open(a).click(); await check(a, "signed in");
    await main.getByRole("switch").click();
    await dialog.getByRole("button", { name: "Confirm" }).click();
    await expect(a.getByRole("alert")).toContainText("session ended");
    await main.getByRole("switch").click();
    await a.goto(root);
    await expect(open(a)).toBeDisabled();
    await expect(open(a)).toContainText("Waiting for server sign-in");
    await main.getByRole("button", { name: "Sign in again" }).click();
    await check(admin, "signed out");
    await enable.click(); await expect(open(a)).toBeEnabled();
    await open(a).click(); await check(a, "signed out");
    await main.getByRole("button", { name: "Turn off" }).click();
    await dialog.getByRole("button", { name: "Confirm" }).click();
    await expect(a.getByRole("alert")).toContainText("session ended");
    expect((await a.request.get(a.url())).status()).toBe(403);
    expect((await get()).dashboard.sites.find(site => site.id === id).shared).toBe(false);
  });
  await test.step("Artemis: constrained networks, display scaling, reconnect and touch", async () => {
    const offline = await newSite("Artemis offline", "https://artemis.locatedesk.test/offline");
    await card("Artemis offline").getByRole("button", { name: "Shared access" }).click();
    await check(admin, "signed out");
    await enable.click();
    await expect(dialog).toHaveCount(0);
    await artemisNetwork(desktop, mobile, root, info);
    await streamModes(desktop, root, async () => {
      expect((await post("sites/" + offline, { action: "disable" })).status()).toBe(204);
    }, info);
  });
  if (process.env.LD_TEST_ARTEMIS === "1") {
    await newSite("Artemis preview", "https://artemis.ralota.com/pay-for-short");
    await card("Artemis preview").getByRole("button", { name: "Shared access" }).click();
    await expect(enable).toBeEnabled({ timeout: 30000 });
    await admin.waitForTimeout(4000);
    await screenshot(admin, "artemis-preview");
    // The public sign-in screen has a "Continue with password" selector.
    // Switch methods only; never fill or submit the external form.
    await canvas(admin).click({ position: { x: 690, y: 585 } });
    await admin.waitForTimeout(1200);
    await screenshot(admin, "artemis-password");
    await dialog.getByRole("button", { name: "Cancel" }).click();
  }
  expect(issues).toEqual([]);
  await desktop.close(); await mobile.close();
});
