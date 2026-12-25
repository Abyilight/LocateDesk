import { expect } from "@playwright/test";

const button = (page, name) => page.getByRole("button", { name, exact: true });
const bar = page => page.getByRole("combobox");
const rows = page => page.getByRole("grid", { name: "History" }).getByRole("row");
const legacyKey = "locatedesk-history-v1";

// Exercise the real UI, including previously saved data the new API would reject.
async function fixture(page, path, legacy = []) {
  await page.addInitScript(({ legacyKey, legacy }) => {
    const sites = [
      { id: "ok", name: "Reports", url: "https://reports.test/", enabled: true },
      { id: "bad", name: "Legacy", url: "https://example.123/", enabled: true }
    ];
    const devices = [
      { id: "server", name: "Server", address: "127.0.0.1", status: "active", sites: null },
      { id: "tablet", name: "Tablet", address: "192.168.1.12", status: "blocked", sites: null }
    ];
    if (legacy.length && !sessionStorage.seeded) {
      sessionStorage.seeded = "true";
      localStorage.setItem(legacyKey, JSON.stringify(legacy.map(href => ({ href, via: "web", at: Date.now() }))));
    }
    const discovery = new Promise(resolve => { window.finishDiscovery = resolve; });
    const save = new Promise(resolve => { window.finishSave = resolve; });
    window.fetch = async (path, init) => {
      if (path === "/api/admin") return Response.json({ local: true,
        dashboard: { sites, devices, currentAddress: "127.0.0.1", history: [] } });
      if (path === "/api/client") return Response.json({ device: { status: "active", sites } });
      if (path === "/api/admin/network") {
        await discovery;
        return Response.json({ devices: [{ address: "192.168.1.15", name: "Printer" }],
          source: "dns", serverName: "Server", updatedAt: new Date() });
      }
      if (path === "/api/admin/devices/server" && JSON.parse(init.body).action === "deny") {
        await save;
        devices[0].status = "blocked";
        return new Response(null, { status: 204 });
      }
      if (path === "/api/admin/sites/bad" && JSON.parse(init.body).action === "remove") {
        sites.pop();
        return new Response(null, { status: 204 });
      }
      throw new Error("Unexpected API call: " + path);
    };
    window.launches = [];
    HTMLFormElement.prototype.submit = function () { window.launches.push(new FormData(this).get("address")); };
  }, { legacyKey, legacy });
  await page.goto(path);
}

async function checkAdmin(page) {
  await fixture(page, "/admin");
  const dialog = page.getByRole("dialog");
  const access = page.getByRole("row").filter({ hasText: "This device" }).getByRole("switch");
  await expect(access).toBeChecked();
  await expect(button(page, "Allow all")).toBeDisabled();
  await button(page, "Block all").click();
  await expect(dialog).toContainText("1 device");
  await button(dialog, "Cancel").click();
  await access.click();
  await expect(access).toBeDisabled();
  await button(page, "Change password").click();
  await dialog.getByLabel("Current password").fill("draft123");
  await page.evaluate(() => window.finishSave());
  await expect(button(dialog, "Save")).toBeEnabled();
  await expect(dialog.getByLabel("Current password")).toHaveValue("draft123");
  await button(dialog, "Cancel").click();
  await expect(access).not.toBeChecked();
  await page.evaluate(() => window.finishDiscovery());
  await expect(page.getByText("Printer")).toBeVisible();
  await expect(button(page, "Allow all")).toBeEnabled();

  await button(page, "Websites").click();
  await expect(page.getByText("Invalid website URL")).toBeVisible();
  await button(page, "Manage devices for Legacy").click();
  await expect(dialog).toContainText("Invalid website URL");
  await button(dialog, "Cancel").click();
  await button(page, "Edit Legacy").click();
  await button(dialog, "Remove").click();
  await button(dialog, "Confirm").click();
  await expect(page.getByText("Invalid website URL")).toHaveCount(0);
  await expect(button(page, "Edit Reports")).toBeVisible();
  await page.context().close();
}

async function history(page) {
  await bar(page).fill("");
  await bar(page).press("Escape");
  await button(page, "History").click();
}

async function checkHistory(page, newPage) {
  const privateUrls = ["?%74oken=fake", "?p%61ssword=fake", "#api%5fkey=fake", "#/login?%61ccess_token=fake"]
    .map(suffix => "https://reports.test/" + suffix);
  const ordinary = "https://ordinary.test/?filter=%26token%3Dvalue#section";
  await fixture(page, "/", [...privateUrls, ordinary]);
  expect(await page.evaluate(() => isSecureContext)).toBe(false);
  await expect(page.getByRole("button", { name: /Legacy/ })).toBeDisabled();
  await history(page);
  await expect(rows(page)).toHaveCount(1);
  await expect(rows(page)).toContainText(ordinary);
  expect(await page.evaluate(key => localStorage.getItem(key), legacyKey)).toBeNull();
  for (const url of privateUrls) {
    await bar(page).fill(url);
    await bar(page).press("Enter");
  }
  await expect.poll(() => page.evaluate(() => window.launches)).toEqual(privateUrls);
  // Check what was persisted, not just what the next render filters out.
  expect(await page.evaluate(async () => {
    const db = await new Promise((resolve, reject) => {
      const open = indexedDB.open("locatedesk-history");
      open.onsuccess = () => resolve(open.result);
      open.onerror = () => reject(open.error);
    });
    const read = db.transaction("visits").objectStore("visits").get("recent");
    db.close();
    return new Promise((resolve, reject) => {
      read.onsuccess = () => resolve(read.result.map(entry => entry.href));
      read.onerror = () => reject(read.error);
    });
  })).toEqual([ordinary]);
  await page.reload();
  await bar(page).press("ArrowDown");
  await expect(rows(page)).toHaveAttribute("aria-selected", "true");
  await expect(rows(page)).toHaveCount(1);
  await expect(rows(page)).toContainText(ordinary);

  // Concurrent HTTP writers must not lose either visit, or resurrect cleared entries.
  const other = await newPage(page.context());
  await fixture(other, "/");
  const launch = async (tab, path) => {
    const href = "https://reports.test/" + path;
    await bar(tab).fill(href);
    await bar(tab).press("Enter");
    await expect.poll(() => tab.evaluate(() => window.launches)).toContain(href);
  };
  await Promise.all([launch(page, "one"), launch(other, "two")]);
  for (const tab of [page, other]) {
    await history(tab);
    await expect(rows(tab)).toHaveCount(3);
  }
  await button(page, "Clear all").click();
  await Promise.all([button(page, "Clear history").click(), launch(other, "three")]);
  await expect(rows(page).filter({ hasText: /ordinary|one|two/ })).toHaveCount(0);
  await other.reload();
  await history(other);
  await expect(rows(other).filter({ hasText: /ordinary|one|two/ })).toHaveCount(0);
  await page.context().close();
}

async function checkRouting(page) {
  // A browser without persistent storage still needs to be able to navigate.
  await page.addInitScript(() => Object.defineProperty(window, "indexedDB", { value: undefined }));
  await fixture(page, "/");
  await history(page);
  await expect(page.getByText("History is unavailable in this browser.")).toBeVisible();
  const target = "https://reports.test//folder";
  await page.route("https://reports.test/**", route => route.fulfill({ body: "Local fixture" }));
  for (const url of ["https://reports.test/.locatedesk/reserved", "https://reports.test/" + "x".repeat(4096), target]) {
    await bar(page).fill(url);
    await bar(page).press("Enter");
    await expect(page.getByRole("alert")).toContainText(/server/);
    await expect(button(page, "Open directly")).toBeVisible();
  }
  expect(await page.evaluate(() => window.launches)).toEqual([]);
  await button(page, "Open directly").click();
  await expect(page).toHaveURL(target);
  await page.context().close();
}

export async function checkPortal(newPage) {
  await checkAdmin(await newPage());
  await checkHistory(await newPage(), newPage);
  await checkRouting(await newPage());
  console.log("PASS portal: legacy URLs, sensitive history, concurrent HTTP tabs, direct choice, discovery and stale saves");
}
