import { test, expect } from "@playwright/test";
import { randomUUID } from "node:crypto";

// Run separately from the deterministic suite. Use real Windows discovery with a fresh,
// disposable application database, never the operator's admin credentials or grants.
test("real gateway list matches all displayed device rows after admin login", async ({ page, browser, baseURL }, info) => {
  await page.setViewportSize({ width: 827, height: 820 });
  const first = await page.context().newPage();
  const other = await browser.newPage({ baseURL });
  await Promise.all([first.goto("/"), other.goto("/")]);
  for (const p of [first, other]) await expect(p.getByText("Waiting for approval")).toBeVisible();
  await page.goto("/admin");
  const password = randomUUID();
  await page.locator("[name=password]").fill(password);
  await page.locator("[name=confirm]").fill(password);
  await page.getByRole("button", { name: "Create password and sign in" }).click();
  const main = page.getByRole("main");
  await expect(main.getByRole("button", { name: "Change password" })).toBeVisible();
  await page.getByRole("button", { name: "Sign out" }).click();
  await page.locator("[name=password]").fill(password);
  const loaded = page.waitForResponse(r => r.url() === baseURL + "/api/admin/network" && r.status() === 200);
  await page.getByRole("button", { name: "Sign in" }).click();
  const inventory = await (await loaded).json();
  expect(inventory.gateway).toBeTruthy();
  expect(inventory.devices.length).toBeGreaterThan(0);
  await expect(main.getByRole("button", { name: "Change password" })).toBeInViewport();
  await expect(main.locator(".gateway")).toContainText("LAN devices: " + inventory.devices.length);
  await expect(main).not.toContainText(/Manage browsers|Manage individually|browsers|Unconfirmed/);
  const online = inventory.devices.filter(d => d.reachable).length;
  await expect(main.locator(".stats strong")).toHaveText([
    String(inventory.devices.length + 1), String(online + 1), String(inventory.devices.length - online)
  ]);
  const rows = main.locator(".devices tbody tr");
  await expect(rows).toHaveCount(inventory.devices.length + 1);
  await expect(rows.getByRole("switch")).toHaveCount(inventory.devices.length + 1);
  const rendered = await rows.allInnerTexts();
  for (const device of inventory.devices) {
    expect(rendered.some(row => row.includes(device.address) && (!device.name || row.includes(device.name))
      && row.includes(device.reachable ? "Online" : "Offline"))).toBe(true);
  }
  const names = inventory.devices.filter(d => d.name).length;
  console.log("PASS: " + inventory.source + ": " + names + " names, " + inventory.devices.length +
    " LAN devices (" + online + " online) + server = " + rendered.length + " rows, each with one device switch.");
  // Keep the verification image private to this machine and mask the identifying text.
  await main.screenshot({path: info.outputPath("inventory.png"), mask: [
    main.locator(".devices .device strong"), main.locator(".devices td.address"), main.locator(".gateway b:first-of-type")
  ], maskColor: "#c9d6ea"});
  await main.getByRole("button", { name: "Change password" }).click();
  await expect(page.getByRole("dialog", {name:"Change admin password"})).toBeVisible();
  await page.keyboard.press("Escape");
  const mine = rows.filter({hasText:"This device"});
  const peer = inventory.devices.find(d => !d.neighbor) ?? inventory.devices[0];
  const unopened = rows.filter({has: page.getByText(peer.address, {exact:true})});
  await expect(unopened.getByRole("switch")).not.toBeChecked();
  await unopened.getByRole("switch").click();
  await expect(unopened.getByRole("switch")).toBeChecked();
  await expect(mine.getByRole("switch")).not.toBeChecked();
  await unopened.getByRole("button", { name: /Settings/ }).click();
  await expect(page.getByRole("dialog")).toContainText("set permissions in advance");
  await page.getByLabel("Device name", {exact:true}).fill("Preapproved PC");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(unopened).toContainText("Preapproved PC");
  await page.reload();
  await expect(unopened.getByRole("switch")).toBeChecked();
  await expect(rows).toHaveCount(inventory.devices.length + 1);
  await unopened.getByRole("switch").click();
  await expect(unopened.getByRole("switch")).not.toBeChecked();
  await mine.getByRole("switch").click();
  for (const p of [first, other]) await expect(p.getByRole("combobox", { name: "Enter a URL or site name" })).toBeVisible();
  await expect(unopened.getByRole("switch")).not.toBeChecked();
  await mine.getByRole("switch").click();
  for (const p of [first, other]) await expect(p.getByText("Access disabled")).toBeVisible();
  const count = inventory.devices.length + 1;
  await main.getByRole("searchbox").fill("Preapproved PC");
  await expect(rows).toHaveCount(1);
  await main.getByRole("button", {name:"Allow all"}).click();
  await expect(page.getByRole("dialog")).toContainText(count + " devices");
  await page.getByRole("dialog").getByRole("button", {name:"Allow all"}).click();
  await expect(main.locator(".notice")).toContainText("Access enabled for " + count + " devices");
  await main.getByRole("searchbox").clear();
  await expect(rows.getByRole("switch", {checked:true})).toHaveCount(count);
  await expect(main.getByRole("button", {name:"Allow all"})).toBeDisabled();
  for (const p of [first,other]) await expect(p.getByRole("combobox")).toBeVisible();
  await unopened.getByRole("switch").click();
  await expect(unopened.getByRole("switch")).not.toBeChecked();
  await main.getByLabel("Filter by access").selectOption("locked");
  await expect(rows).toHaveCount(1);
  await main.getByRole("button", {name:"Block all"}).click();
  await expect(page.getByRole("dialog")).toContainText((count - 1) + " device");
  await page.getByRole("dialog").getByRole("button", {name:"Block all"}).click();
  await expect(rows.getByRole("switch", {checked:false})).toHaveCount(count);
  for (const p of [first,other]) await expect(p.getByText("Access disabled")).toBeVisible();
  await page.reload();
  await expect(rows.getByRole("switch", {checked:false})).toHaveCount(count);
  await expect(unopened).toContainText("Preapproved PC");
  await expect(main.getByRole("button", {name:"Block all"})).toBeDisabled();
  await other.close();
});
