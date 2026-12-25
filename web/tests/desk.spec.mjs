import { test, expect } from "@playwright/test";
import { randomUUID } from "node:crypto";

test("administrator, isolated new tabs, shared upstream and live revocation", async ({ page: admin, browser, baseURL }, info) => {
  if (process.env.LD_TEST_PUBLIC === "1") info.setTimeout(90_000);
  const desktop = await browser.newContext({ baseURL, viewport: { width: 1320, height: 820 },
    userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/134.0.0.0 Safari/537.36 Edg/134.0.0.0" });
  const a = await desktop.newPage();
  const b = await browser.newPage({ baseURL, viewport: { width: 390, height: 820 }, isMobile: true,
    userAgent: "Mozilla/5.0 (Linux; Android 14) Chrome/134.0.0.0 Mobile Safari/537.36" });
  const firstPassword = randomUUID().slice(0, 6);
  const password = randomUUID().slice(0, 6);
  async function screenshot(page, name) {
    // The first mobile layout can exist before Chrome has a surface to capture.
    await page.bringToFront();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await page.screenshot({ path: info.outputPath(name + ".png"), fullPage: true });
  }
  async function launch(page, name) {
    const pending = page.waitForEvent("popup");
    await page.getByRole("link", { name }).click();
    const tab = await pending;
    await tab.waitForLoadState();
    return tab;
  }
  const addressBar = page => page.getByRole("combobox", { name: "Enter a URL or site name" });
  const historyButton = page => page.getByRole("button", { name: "History", exact: true });
  const records = page => page.getByRole("grid", { name: "History" }).getByRole("row");
  const shortcuts = page => page.getByRole("region", { name: "Shortcuts" });
  const dialog = admin.getByRole("dialog");
  async function addWebsite(name, url) {
    await admin.getByRole("button", { name: "Add website" }).click();
    await dialog.getByLabel("Website name").fill(name);
    await dialog.getByLabel("Website URL").fill(url);
    await dialog.getByRole("button", { name: "Add website" }).click();
    await expect(admin.getByRole("heading", { name, exact: true })).toBeVisible();
  }
  async function visit(page, target) {
    const tab = await launch(page, /New tab/);
    await expect(addressBar(tab)).toBeVisible();
    await addressBar(tab).fill(target);
    await addressBar(tab).press("Enter");
    return tab;
  }
  const clientErrors = [];
  for (const p of [admin, a, b]) p.on("pageerror", err => clientErrors.push(err.message));
  const extra = await desktop.newPage();
  await Promise.all([a.goto("/"), extra.goto("/")]);
  await expect(a.getByText("Waiting for approval")).toBeVisible();
  await expect(extra.getByText("Waiting for approval")).toBeVisible();
  const theme = (page, color) => expect(page.locator("html")).toHaveCSS("color-scheme", color);
  await theme(a, "dark");
  await a.getByRole("button", {name:"Switch to light mode"}).click();
  await theme(a, "light");
  await theme(extra, "light");
  await extra.reload();
  await theme(extra, "light");
  await extra.getByRole("button", {name:"Switch to dark mode"}).click();
  await theme(a, "dark");
  await expect(a.locator("body")).not.toContainText(/Device ID|[0-9A-F]{4}-[0-9A-F]{4}/);
  await screenshot(a, "welcome");
  await admin.goto("/admin");
  await theme(admin, "dark");
  await expect(admin.getByText("Create admin password")).toBeVisible();
  await screenshot(admin, "setup");
  await expect(admin.locator("[name=password]")).toHaveAttribute("minlength", "6");
  await admin.locator("[name=password]").fill(firstPassword);
  await admin.locator("[name=confirm]").fill(firstPassword);
  await admin.getByRole("button", {name: "Create password and sign in"}).click();
  await admin.getByRole("main").getByRole("button", {name: "Change password"}).click();
  await expect(admin.getByRole("dialog")).toHaveCSS("color-scheme", "dark");
  await admin.locator("[name=currentPassword]").fill(firstPassword);
  await admin.locator("[name=newPassword]").fill(password);
  await admin.locator("[name=confirm]").fill("different");
  await admin.getByRole("button", {name: "Save"}).click();
  await expect(admin.getByRole("alert")).toContainText("do not match");
  await admin.locator("[name=confirm]").fill(password);
  await admin.getByRole("button", {name: "Save"}).click();
  await expect(admin.locator(".notice")).toContainText("password updated");
  await admin.getByRole("button", { name: /Devices/ }).click();
  const row = admin.getByRole("row").filter({ hasText: "This device" });
  await expect(admin.locator(".devices tbody tr")).toHaveCount(1);
  await expect(admin.getByRole("main")).not.toContainText(/Manage browsers|Manage individually|browsers|Edge|Android/);
  await expect(row.getByText("Online")).toBeVisible();
  await expect(row.getByRole("switch")).not.toBeChecked();
  const bulk = admin.getByRole("group", { name: "Access for all devices" });
  const allowAll = bulk.getByRole("button", {name: "Allow all", exact:true});
  const denyAll = bulk.getByRole("button", {name: "Block all", exact:true});
  await expect(denyAll).toBeDisabled();
  await allowAll.click();
  await expect(admin.getByRole("dialog")).toContainText("1 device");
  await admin.getByRole("button", {name:"Cancel"}).click();
  await expect(row.getByRole("switch")).not.toBeChecked();
  await row.getByRole("switch").click();
  await expect(allowAll).toBeDisabled();
  await expect(addressBar(a)).toBeFocused();
  await expect(a.locator("body")).not.toContainText("Workspace");
  await expect(shortcuts(a).getByRole("button")).toHaveCount(1);
  await expect(shortcuts(a)).toContainText("Test site");
  await admin.getByRole("button", { name: "Websites" }).click();
  await admin.getByRole("button", { name: "Edit Test site" }).click();
  await dialog.getByRole("button", { name: "Remove" }).click();
  await dialog.getByRole("button", { name: "Confirm" }).click();
  await expect(admin.getByRole("button", { name: "Add test site" })).toBeVisible();
  await admin.getByRole("button", { name: /^Devices/ }).click();
  await expect(shortcuts(a)).toHaveCount(0);
  await historyButton(a).click();
  await expect(a.getByText("No history yet")).toBeVisible();
  await expect(a.locator(".omnibox")).not.toContainText(/Team board|Signal monitor/);
  await addressBar(a).press("Escape");
  await expect(historyButton(a)).toHaveAttribute("aria-expanded", "false");
  await expect(addressBar(extra)).toBeVisible();
  await addressBar(extra).fill("Signal monitor");
  await addressBar(extra).press("Enter");
  await expect(extra.locator("#status")).toContainText("connected");
  await extra.close();
  // The second tab's actual visit is visible here. No other preset appears.
  await historyButton(a).click();
  await expect(records(a)).toHaveCount(1);
  await expect(records(a)).toContainText("Signal monitor");
  await records(a).getByRole("button", { name: /Remove from history/ }).click();
  await expect(a.getByText("No history yet")).toBeVisible();
  await addressBar(a).press("Escape");
  await expect(row.getByRole("switch")).toBeChecked();
  await expect(row.getByText("Online")).toBeVisible();
  // A new browser context on this device needs no second approval or device cookie.
  await b.goto("/");
  await expect(addressBar(b)).toBeVisible();
  await expect(admin.locator(".devices tbody tr")).toHaveCount(1);
  await expect(row.getByRole("switch")).toBeChecked();
  await expect(row.getByRole("switch")).toHaveCount(1);
  await expect(admin.locator("body")).not.toContainText(/Device ID|Approve|[0-9A-F]{4}-[0-9A-F]{4}/);
  await screenshot(b, "mobile");
  await screenshot(admin, "devices");
  await admin.setViewportSize({ width: 390, height: 860 });
  await expect(admin.getByRole("main").getByRole("button", { name: "Change password" })).toBeInViewport();
  await expect(row.getByRole("switch")).toBeInViewport();
  await expect(row.getByRole("button", {name: /Settings/})).toBeInViewport();
  await screenshot(admin, "devices-mobile");
  await admin.setViewportSize({ width: 1380, height: 850 });
  // Simulate gateway responses without exposing a real LAN in the screenshots or CI.
  const snapshot = {
    gateway: "192.168.1.1", gatewayName: "office-router", serverAddress: "192.168.1.8", serverName: "Office-Desk",
    source: "dns", updatedAt: new Date().toISOString(), notice: null,
    devices: [
      { address: "192.168.1.18", name: "Office-Printer", reachable: true, neighbor: true },
      { address: "192.168.1.21", name: "Studio-PC", reachable: false, neighbor: true },
      { address: "192.168.1.36", name: "Meeting-Room", reachable: false, neighbor: false },
    ]
  };
  await admin.route("**/api/admin/network*", route => route.fulfill({ json: snapshot }));
  await admin.reload();
  await expect(row).toContainText("Office-Desk");
  await expect(admin.locator(".devices").getByRole("switch")).toHaveCount(4);
  await expect(admin.getByRole("button", {name:/All devices/})).toContainText("4");
  await expect(admin.locator(".stats button")).toHaveCount(3);
  await expect(admin.getByRole("main")).not.toContainText("Unconfirmed");
  await expect(admin.getByRole("button", {name:/Online devices/})).toContainText("2");
  await expect(admin.getByRole("button", {name:/Offline devices/})).toContainText("2");
  await expect(admin.getByRole("row").filter({hasText:"Office-Printer"})).toContainText("Online");
  const unopened = admin.getByRole("row").filter({hasText:"Meeting-Room"});
  await expect(unopened).toContainText("Offline");
  await expect(unopened.getByRole("switch")).not.toBeChecked();
  await unopened.getByRole("button", {name:/Settings/}).click();
  await expect(admin.getByRole("dialog")).toContainText("set permissions in advance");
  await expect(admin.getByRole("button",{name: "Remove", exact: true})).toHaveCount(0);
  await admin.keyboard.press("Escape");
  await admin.getByLabel("Filter by access").selectOption("locked");
  await expect(row).toHaveCount(0);
  await expect(admin.locator(".devices tbody tr")).toHaveCount(3);
  await expect(unopened).toBeVisible();
  await admin.getByLabel("Filter by access").selectOption("allowed");
  await expect(row.getByRole("switch")).toBeChecked();
  await expect(admin.locator(".devices tbody tr")).toHaveCount(1);
  await admin.getByLabel("Filter by access").selectOption("all");
  await admin.setViewportSize({ width: 827, height: 820 });
  await screenshot(admin, "network");
  await admin.getByRole("button", {name:"Switch to light mode"}).click();
  await theme(admin, "light");
  await theme(a, "dark");
  await screenshot(admin, "network-light");
  await admin.getByRole("button", {name:"Switch to dark mode"}).click();
  await admin.setViewportSize({ width: 390, height: 820 });
  await screenshot(admin, "network-mobile");
  await admin.setViewportSize({ width: 1380, height: 850 });
  await admin.getByRole("button", {name:/Offline devices/}).click();
  await expect(row).toHaveCount(0);
  await expect(admin.locator(".devices tbody tr")).toHaveCount(2);
  Object.assign(snapshot.devices[2], { reachable: true, verifiedBy: "arp", neighbor: true });
  await admin.getByRole("button", {name:"Refresh LAN devices"}).click();
  await expect(unopened).toHaveCount(0);
  await admin.getByRole("button", {name:/Online devices/}).click();
  await expect(unopened.locator(".presence")).toHaveAttribute("title", /ARP/);
  await expect(unopened.getByRole("switch")).not.toBeChecked();
  Object.assign(snapshot.devices[2], { reachable: false, verifiedBy: null });
  await admin.getByRole("button", {name:"Refresh LAN devices"}).click();
  await expect(unopened).toHaveCount(0);
  await admin.getByRole("button", {name:/Offline devices/}).click();
  await admin.getByRole("searchbox").fill("192.168.1.36");
  await expect(unopened).toBeVisible();
  await expect(admin.getByText("Studio-PC")).toHaveCount(0);
  snapshot.devices.pop();
  await admin.getByRole("button", {name:"Refresh LAN devices"}).click();
  await expect(unopened).toHaveCount(0);
  await admin.unroute("**/api/admin/network*");
  await admin.reload();
  const script = await admin.locator('script[type="module"]').getAttribute("src");
  expect(script).toMatch(/^\/assets\/app\.js\?v=[0-9a-f]{16}$/);
  const css = await admin.locator('link[rel="stylesheet"]').getAttribute("href");
  expect(css.split("?v=")[1]).toBe(script.split("?v=")[1]);
  // An already-open SPA must replace its document when the server announces a different build.
  await admin.route("**/api/admin", async route => {
    const response = await route.fetch();
    await route.fulfill({response, headers: {...response.headers(), "x-desk-ui": "1122334455667788"}});
  }, {times: 1});
  await admin.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await admin.waitForURL(/ui=1122334455667788/);
  await expect(row.getByRole("switch")).toBeChecked();
  await admin.getByRole("searchbox").fill("127.0.0.1");
  await expect(row).toBeVisible();
  await admin.getByRole("searchbox").clear();
  await b.goto("about:blank");
  await expect(row.getByText("Online")).toBeVisible();
  await admin.getByRole("button", {name: /Offline devices/}).click();
  await expect(row).toHaveCount(0);
  await admin.getByRole("button", {name: /All devices/}).click();
  await b.goto("/");
  await expect(admin.locator(".devices tbody tr")).toHaveCount(1);
  await row.getByRole("button", {name: /Settings/}).click();
  await admin.getByLabel("Device name", { exact: true }).fill("Conference PC");
  await admin.getByLabel(/Allow all shortcuts/).uncheck();
  await admin.getByRole("button", { name: "Save" }).click();
  await expect(row.getByText("Conference PC")).toBeVisible();
  for (const page of [a, b]) {
    const device = (await (await page.request.get("/api/client")).json()).device;
    expect(device.name).toBe("Conference PC");
    expect(device.sites).toEqual([]);
  }
  await expect(addressBar(b)).toBeVisible();
  await expect(shortcuts(b)).toHaveCount(0);
  await expect(historyButton(b)).toBeVisible();
  await expect(b.locator("body")).not.toContainText("contact an administrator");
  await screenshot(a, "new-tab");
  await screenshot(b, "new-tab-mobile");
  for (const invalid of ["javascript:alert(1)", "file:///C:/test", "https://name:password@example.com/", "ftp://example.com/"]) {
    await addressBar(b).fill(invalid);
    await addressBar(b).press("Enter");
    await expect(b.getByRole("alert")).toContainText("valid HTTP");
  }
  await addressBar(b).clear();
  // Even a device with no shared shortcuts can browse unrelated URLs. Stop
  // at the form handoff to avoid contacting an external origin in CI.
  const free = await launch(b, /New tab/);
  await free.route("**/.locatedesk/enter", route =>
    route.fulfill({contentType: "text/html", body: "<h1>Unlisted site</h1>"}));
  const posted = free.waitForRequest("**/launch/web");
  await addressBar(free).fill("unlisted.test/report?x=1&n=2#chart");
  await addressBar(free).press("Enter");
  await expect(free.getByRole("heading", {name:"Unlisted site"})).toBeVisible();
  expect(new URLSearchParams((await posted).postData()).get("address")).toBe("https://unlisted.test/report?x=1&n=2#chart");
  expect(free.url()).toMatch(/^http:\/\/web-[a-f0-9]{28}\.localhost:5194\/\.locatedesk\/enter$/);
  // Reopening must issue a fresh handoff for the original path, not replay a ticket.
  await free.goto("/");
  await addressBar(free).press("ArrowDown");
  await expect(records(free)).toHaveAttribute("aria-selected", "true");
  const reopened = free.waitForRequest("**/launch/web");
  await addressBar(free).press("Enter");
  await expect(free.getByRole("heading", {name:"Unlisted site"})).toBeVisible();
  expect((await reopened).postData()).toBe((await posted).postData());
  await free.close();
  await test.step("Managed shortcuts follow permissions and open through their own grants", async () => {
    for (const p of [admin, a, b]) {
      await expect(p.locator("html")).toHaveAttribute("lang", "en");
      await expect(p.locator("body")).not.toContainText(/\p{Script=Han}/u);
    }
    const websites = admin.getByRole("button", { name: "Websites" });
    const devices = admin.getByRole("button", { name: /^Devices/ });
    await websites.click();
    await expect(admin.getByText("No websites yet")).toBeVisible();
    await expect(admin.locator(".tile")).toHaveCount(0);
    await screenshot(admin, "empty-websites");
    await addWebsite("Project hub", "https://team.test/projects");
    await addWebsite("Reports", "https://team.test/reports");
    await expect(shortcuts(a)).toHaveCount(0);
    await devices.click();
    await row.getByRole("button", { name: /Settings/ }).click();
    await dialog.getByLabel("Reports").check();
    await dialog.getByRole("button", { name: "Save" }).click();
    for (const p of [a, b]) {
      await expect(shortcuts(p).getByRole("button")).toHaveCount(1);
      await expect(shortcuts(p)).toContainText("Reports");
      await expect(shortcuts(p)).not.toContainText("Project hub");
    }
    await row.getByRole("button", { name: /Settings/ }).click();
    await dialog.getByLabel(/Allow all shortcuts/).check();
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(shortcuts(a).getByRole("button")).toHaveCount(2);
    await websites.click();
    await addWebsite("Knowledge base", "https://docs.test/");
    await addWebsite("Support", "https://help.test/");
    for (const p of [a, b]) {
      await expect(shortcuts(p).getByRole("button")).toHaveCount(4);
      const box = await addressBar(p).boundingBox();
      expect((await shortcuts(p).boundingBox()).y).toBeGreaterThan(box.y + box.height);
      expect(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    }
    await screenshot(a, "shortcuts");
    await screenshot(b, "shortcuts-mobile");
    await b.getByRole("button", {name:"Switch to light mode"}).click();
    await screenshot(b, "shortcuts-light");
    await b.getByRole("button", {name:"Switch to dark mode"}).click();
    const tab = await launch(a, /New tab/);
    const sites = (await (await tab.request.get("/api/client")).json()).device.sites;
    const reports = sites.find(s => s.name === "Reports");
    await tab.route("**/.locatedesk/enter", route =>
      route.fulfill({contentType: "text/html", body: "<h1>Reports handoff</h1>"}));
    await historyButton(tab).click();
    await expect(tab.getByText("No history yet")).toBeVisible();
    const request = tab.waitForRequest("**/launch/" + reports.id);
    await shortcuts(tab).getByRole("button", { name: /Reports/ }).click();
    await expect(tab.getByRole("heading", {name:"Reports handoff"})).toBeVisible();
    expect(new URLSearchParams((await request).postData()).get("address")).toBe("https://team.test/reports");
    await tab.close();
    await historyButton(a).click();
    await expect(records(a)).toHaveCount(1);
    await expect(records(a)).toContainText("Reports");
    await records(a).getByRole("button", {name:/Remove from history/}).click();
    await addressBar(a).press("Escape");
    await admin.getByRole("button", { name: "Edit Reports" }).click();
    await dialog.getByLabel("Website name").fill("Monthly reports");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(shortcuts(b)).toContainText("Monthly reports");
    const toggle = admin.getByRole("switch", { name: "Enable Monthly reports" });
    await toggle.click();
    await dialog.getByRole("button", { name: "Confirm" }).click();
    await expect(shortcuts(b)).not.toContainText("Monthly reports");
    await toggle.click();
    await expect(shortcuts(a)).toContainText("Monthly reports");
    await admin.getByRole("button", { name: "Edit Monthly reports" }).click();
    await dialog.getByRole("button", { name: "Remove" }).click();
    await dialog.getByRole("button", { name: "Confirm" }).click();
    await expect(shortcuts(a).getByRole("button")).toHaveCount(3);
    await expect(shortcuts(b)).not.toContainText("Monthly reports");
    await devices.click();
  });
  await b.reload();
  await historyButton(b).click();
  await expect(records(b)).toHaveCount(1);
  await expect(records(b)).toContainText("https://unlisted.test/report?x=1&n=2#chart");
  await expect(b.locator(".omnibox")).not.toContainText(/Team board|Signal monitor|\.locatedesk\/enter/);
  await screenshot(b, "history-mobile");
  for (const target of ["http://intranet.test:8044/status?x=1#today", "https://original.test/path?a=1#section",
    "https://original.test/callback#access_token=example"]) {
    const direct = await launch(a, /New tab/);
    await direct.route(url => url.hostname === new URL(target).hostname, route =>
      route.fulfill({contentType: "text/html", body: "<h1>Original</h1>"}));
    await addressBar(direct).fill(target);
    if (target.startsWith("http:")) await addressBar(direct).press("Enter");
    else await direct.getByRole("button", {name:"Open directly"}).click();
    await expect(direct.getByRole("heading", {name:"Original"})).toBeVisible();
    expect(direct.url()).toBe(target);
    await direct.close();
  }
  await a.reload();
  await historyButton(a).click();
  await expect(records(a)).toHaveCount(2);
  await expect(records(a).first()).toContainText("https://original.test/path?a=1#section");
  await expect(records(a).last()).toContainText("http://intranet.test:8044/status?x=1#today");
  await screenshot(a, "history");
  const other = await launch(a, /New tab/);
  // An HTTPS address explicitly opened directly must stay direct on replay.
  await other.route("https://original.test/**", route => route.fulfill({contentType:"text/html", body:"Original"}));
  await addressBar(other).fill("original");
  await expect(records(other)).toHaveCount(1);
  await records(other).locator(".visit-open").click();
  await expect(other).toHaveURL("https://original.test/path?a=1#section");
  await other.goto("/");
  await other.route("http://intranet.test:8044/**", route => route.fulfill({body:"Direct history"}));
  await addressBar(other).fill("intranet");
  await expect(records(other)).toHaveCount(1);
  await records(other).locator(".visit-open").click();
  await expect(other).toHaveURL("http://intranet.test:8044/status?x=1#today");
  await other.close();
  await historyButton(a).click();
  await expect(records(a).first()).toContainText("intranet.test");
  await expect(records(a)).toHaveCount(2);
  const synced = await launch(a, /New tab/);
  await historyButton(a).click();
  await historyButton(synced).click();
  await records(a).first().getByRole("button", {name:/Remove from history/}).click();
  await expect(records(synced)).toHaveCount(1);
  await expect(records(synced)).toContainText("original.test");
  await synced.getByRole("button", {name:"Clear all"}).click();
  await synced.getByRole("button", {name:"Cancel"}).click();
  await expect(records(synced)).toHaveCount(1);
  await synced.getByRole("button", {name:"Clear all"}).click();
  await synced.getByRole("button", {name:"Clear history"}).click();
  await expect(synced.getByText("No history yet")).toBeVisible();
  await expect(a.getByText("No history yet")).toBeVisible();
  await expect(records(b)).toHaveCount(1);
  await synced.close();
  await a.reload();
  await historyButton(a).click();
  await expect(a.getByText("No history yet")).toBeVisible();
  await addressBar(a).press("Escape");
  await addressBar(a).fill("github.com");
  await expect(a.getByRole("alert")).toHaveCount(0);
  await screenshot(a, "omnibox");
  if (process.env.LD_TEST_PUBLIC === "1") {
    const github = await visit(a, "github.com");
    await expect(github).toHaveTitle(/GitHub/i, {timeout: 20000});
    await expect(github.locator("main").first()).toBeVisible();
    const heading = github.locator("main h1").first();
    await expect(heading).toBeVisible({timeout: 15000});
    await github.waitForLoadState("load", {timeout: 20000});
    expect(new URL(github.url()).hostname).toMatch(/^web-[a-f0-9]+\.localhost$/);
    // A transparent heading still counts as visible to the browser test runner.
    await expect.poll(() => heading.evaluate(el => {
      for (let parent = el; parent; parent = parent.parentElement)
        if (Number(getComputedStyle(parent).opacity) < .95) return false;
      return true;
    }), {timeout: 12000}).toBe(true);
    await github.screenshot({path: info.outputPath("github.png")});
    await github.close();
  }
  await addressBar(a).clear();
  const pulse = await visit(a, baseURL.replace("localhost", "pulse.localhost") + "/?channel=12#chart");
  await expect(pulse.getByText(/WebSocket connected/)).toBeVisible();
  expect(pulse.url()).toContain("/?channel=12#chart");
  await expect(pulse.locator("#count")).toContainText("samples");
  await expect(pulse.locator("#count")).toHaveText(/Received \d{2,} samples/);
  await screenshot(pulse, "live");
  const first = await visit(a, "Team board");
  const second = await visit(b, "Team board");
  await expect(first.locator("#status")).toContainText("connected");
  await expect(second.locator("#status")).toContainText("connected");
  await expect(first.locator("#team")).toHaveText(/Team [A-F0-9]+/);
  await expect(second.locator("#team")).toHaveText(await first.locator("#team").innerText());
  await first.getByRole("textbox").fill("Private draft");
  await expect(second.getByRole("textbox")).toHaveValue("");
  await second.getByRole("textbox").fill("Shared message");
  await second.getByRole("button").click();
  await expect(first.locator("article")).toContainText("Shared message");
  await expect(first.getByRole("textbox")).toHaveValue("Private draft");
  await b.goto("about:blank");
  await expect(row.getByText("Online")).toBeVisible(); // An open website stream keeps it online.
  await b.goto("/");
  await expect(addressBar(b)).toBeVisible();
  await row.getByRole("switch").click();
  await expect(a.getByText("Access disabled")).toBeVisible();
  await expect(row.getByRole("switch")).not.toBeChecked();
  await expect(row.getByText("Online")).toBeVisible();
  await expect(pulse.locator("#status")).toContainText("Disconnected");
  await expect(first.locator("#status")).toContainText("Disconnected");
  await expect(second.locator("#status")).toContainText("Disconnected");
  await expect(b.getByText("Access disabled")).toBeVisible();
  await b.context().clearCookies();
  await b.reload();
  await expect(b.getByText("Access disabled")).toBeVisible();
  await a.reload();
  await expect(a.getByText("Access disabled")).toBeVisible();
  await admin.getByRole("button", { name: "Websites" }).click();
  await expect(admin.locator(".tile")).toHaveCount(3);
  await addWebsite("External test site", "https://httpbin.org/html");
  await expect(shortcuts(a)).toHaveCount(0);
  await screenshot(admin, "sites");
  if (process.env.LD_TEST_PUBLIC === "1") {
    await admin.getByRole("button", { name: /Devices/ }).click();
    await row.getByRole("switch").click();
    await expect(addressBar(a)).toBeVisible();
    const external = await visit(a, "httpbin.org/html");
    await expect(external.getByRole("heading", { name: /Moby-Dick/ })).toBeVisible({ timeout: 18000 });
    expect(new URL(external.url()).hostname).toMatch(/^s-[a-f0-9]+\.localhost$/);
    await screenshot(external, "public");
  }
  await admin.getByRole("button", { name: "Activity log" }).click();
  await expect(admin.getByText("Access blocked")).toBeVisible();
  await expect(admin.locator("tbody")).not.toContainText(/Access request|[0-9A-F]{4}-[0-9A-F]{4}|[a-f0-9]{32}/);
  await admin.getByRole("button", { name: "Sign out" }).click();
  await expect(admin.getByText("Admin sign-in")).toBeVisible();
  await admin.locator("[name=password]").fill(password);
  await admin.getByRole("button", { name: "Sign in" }).click();
  await expect(row).toBeVisible();
  await row.getByRole("button", { name: /Settings/ }).click();
  await admin.getByRole("button", { name: "Remove", exact: true }).click();
  await admin.getByRole("button", { name: "Confirm", exact: true }).click();
  for (const page of [a,b]) await expect(page.getByRole("button", { name: "Reconnect" })).toBeVisible();
  await expect(row.getByRole("switch")).not.toBeChecked();
  await expect(row).not.toContainText("Conference PC");
  await expect(second.locator("#status")).toContainText("Disconnected");
  // Pre-approve from the list, without a single browser enrolled.
  await allowAll.click();
  await dialog.getByRole("button", {name:"Allow all"}).click();
  await expect(admin.locator(".notice")).toContainText("Access enabled for 1 device");
  await expect(row.getByRole("switch")).toBeChecked();
  const own = await launch(admin, /User portal/);
  await expect(addressBar(own)).toBeVisible();
  await b.reload();
  await expect(addressBar(b)).toBeVisible();
  await expect(admin.locator(".devices tbody tr")).toHaveCount(1);
  await denyAll.click();
  await dialog.getByRole("button", {name:"Block all"}).click();
  await expect(denyAll).toBeDisabled();
  for (const page of [own,b]) await expect(page.getByText("Access disabled")).toBeVisible();
  await own.close();
  await desktop.close();
  await b.context().close();
  expect(clientErrors).toEqual([]);
});
