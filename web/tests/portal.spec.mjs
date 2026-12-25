import { test, expect } from "@playwright/test";
import { randomUUID } from "node:crypto";

// A fresh server is important: no client may touch /api/client before Open test.
test("first contact, localhost tabs, shortcut routing and simultaneous admin edits", async ({ page: admin, context, baseURL }) => {
  test.setTimeout(75_000);
  const password = randomUUID();
  const dashboard = async () => (await (await admin.request.get("/api/admin")).json()).dashboard;
  const client = async () => (await (await admin.request.get("/api/client")).json()).device;
  const post = async (path, data) => (await admin.request.post("/api/admin/" + path,
    { data, headers: { Origin: baseURL, "X-Desk": "1" } })).status();
  const button = (page, name) => page.getByRole("button", { name });
  const dialog = page => page.getByRole("dialog");
  const row = page => page.getByRole("row").filter({ hasText: "This device" });
  const save = async (page, status = 204) => {
    const result = page.waitForResponse(/\/api\/admin\/(devices|sites)\//);
    await button(dialog(page), "Save").click();
    const response = await result;
    expect(response.status()).toBe(status);
    if (status === 204) await expect(dialog(page)).toHaveCount(0);
    else await expect(dialog(page).getByRole("alert")).toContainText("Reopen");
    return response.request().postDataJSON();
  };
  await admin.goto("/admin");
  await admin.locator("[name=password]").fill(password);
  await admin.locator("[name=confirm]").fill(password);
  await button(admin, "Create password and sign in").click();
  await row(admin).getByRole("switch").click();
  await expect(row(admin).getByRole("switch")).toBeChecked();
  await button(admin, "Websites").click();
  await expect(button(admin, "Add test site")).toHaveCount(0);
  const open = admin.getByRole("link", { name: "Open test" });
  await expect(open).toBeVisible();

  await test.step("Pre-approval opens the test site on the first click", async () => {
    expect((await dashboard()).devices[0].created).toBeNull();
    const popup = context.waitForEvent("page");
    await open.click();
    const first = await popup;
    await expect(first.getByRole("heading", { name: "Test site" })).toBeVisible();
    expect((await dashboard()).devices[0].created).not.toBeNull();
    await first.close();
  });

  const name = "Desk.Team";
  const url = "https://demo.example.test/team";
  await test.step("Eight localhost clients and eight admin tabs can still load, fetch and receive updates", async () => {
    const tabs = [];
    for (const path of ["/", "/admin"]) {
      for (let n = 0; n < (path === "/" ? 8 : 7); ++n) {
        const tab = await context.newPage();
        await tab.goto(path, { timeout: 6000 });
        if (path === "/") await expect(tab.getByRole("combobox")).toBeVisible();
        else await button(tab, "Websites").click({ timeout: 6000 });
        tabs.push(tab);
      }
    }
    // Use a browser fetch, not Playwright's out-of-process HTTP client.
    expect(await tabs[0].evaluate(async () => (await fetch("/api/client", { signal: AbortSignal.timeout(3500) })).status)).toBe(200);
    expect(await post("sites/new", { action: "create", name, url })).toBe(204);
    await Promise.all(tabs.map(tab => expect(tab.getByText(name, { exact: true })).toBeVisible()));
    await Promise.all(tabs.map(tab => tab.close()));
  });

  const site = (await dashboard()).sites.find(s => s.name === name);
  await test.step("A dotted shortcut offers both destinations and never guesses the wrong host", async () => {
    const tab = await context.newPage();
    const launches = [];
    await tab.route("**/launch/*", route => {
      const request = route.request();
      launches.push([new URL(request.url()).pathname, new URLSearchParams(request.postData()).get("address")]);
      return route.fulfill({ status: 204 });
    });
    await tab.goto("/");
    const bar = tab.getByRole("combobox");
    const picker = tab.getByRole("dialog", { name: "Choose a destination" });
    for (const [label, via, href] of [[/Standard .*demo.example.test/, site.id, url],
      [/Web address/, "web", "https://desk.team/"]]) {
      await bar.fill("dEsK.Team");
      await bar.press("Enter");
      await expect(picker).toContainText(url);
      await expect(picker).toContainText("https://desk.team/");
      expect(launches).toHaveLength(0);
      await button(picker, label).click();
      await expect.poll(() => launches).toEqual([["/launch/" + via, href]]);
      launches.pop();
    }
    await bar.fill("https://desk.team/");
    await bar.press("Enter");
    await expect.poll(() => launches).toEqual([["/launch/web", "https://desk.team/"]]);
    for (const [label, href] of [["Ops:East", "https://example.test/east"],
      ["Ops/West", "https://example.test/west"], ["same.test", "https://same.test/"]]) {
      launches.pop();
      expect(await post("sites/new", { action: "create", name: label, url: href })).toBe(204);
      const saved = (await dashboard()).sites.find(s => s.name === label);
      await expect(tab.getByRole("region", { name: "Shortcuts" }).getByRole("button").filter({ hasText: label })).toBeVisible();
      await bar.fill(label);
      await bar.press("Enter");
      if (label === "Ops/West") {
        await expect(picker).toContainText("http://ops/West");
        await button(picker, /Standard .*example.test/).click();
      }
      await expect.poll(() => launches).toEqual([["/launch/" + saved.id, href]]);
    }
    await tab.close();
  });

  const other = await context.newPage();
  await other.goto("/admin");
  await test.step("A stale website dialog cannot restore inherited access", async () => {
    await button(other, "Websites").click();
    const audience = "Manage devices for " + name;
    for (const page of [other, admin]) await button(page, audience).click();
    await dialog(admin).getByLabel(/All eligible devices/).uncheck();
    await save(admin);
    await save(other, 409);
    expect((await client()).sites.some(s => s.id === site.id)).toBe(false);
    expect(await post("sites/" + site.id, { action: "inherit-devices" })).toBe(409);
    await button(dialog(other), "Cancel").click();
    await button(other, audience).click();
    await expect(dialog(other).getByLabel(/All eligible devices/)).not.toBeChecked();
    await dialog(other).getByLabel(/All eligible devices/).check();
    await save(other);
    expect((await client()).sites.find(s => s.id === site.id)).not.toHaveProperty("accessVersion");
  });

  await test.step("A stale rename preserves revoked shortcuts and conflicting assignments return 409", async () => {
    const settings = page => button(row(page), /Settings/).click();
    const all = page => dialog(page).getByLabel(/Allow all shortcuts/);
    for (const page of [other, admin]) {
      await button(page, /^Devices/).click();
      await settings(page);
    }
    await all(admin).uncheck();
    await save(admin);
    await dialog(other).getByLabel("Device name").fill("Renamed");
    expect(await save(other)).toEqual({ action: "rename", name: "Renamed" });
    expect(await client()).toMatchObject({ name: "Renamed", sites: [] });
    await expect(row(admin)).toContainText("Renamed");
    for (const page of [other, admin]) await settings(page);
    await all(other).check();
    await dialog(admin).getByLabel("Test site").check();
    await save(admin);
    await save(other, 409);
    const device = (await dashboard()).devices[0];
    expect(await post("devices/" + device.id, { action: "edit", name: "Outdated", sites: null })).toBe(409);
    expect((await client()).sites.map(s => s.name)).toEqual(["Test site"]);
    expect((await client()).name).toBe("Renamed");
  });
});
