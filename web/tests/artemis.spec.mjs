import { test, expect } from "@playwright/test";
import { randomUUID } from "node:crypto";

// Opt-in only. The password is for the disposable local admin, never Artemis.
test("Artemis loads its own assets and navigates between signed-out pages", async ({ page: admin, browser, baseURL }) => {
  test.setTimeout(150_000);
  const ip = process.env.LD_TEST_IP;
  const roots = [baseURL];
  if (ip) roots.push("http://" + ip + ":" + (process.env.LD_TEST_QUICK_PORT ?? (ip === "127.0.0.1" ? 5195 : 5194)));
  const password = randomUUID();
  await admin.goto("/admin");
  await admin.locator("[name=password]").fill(password);
  await admin.locator("[name=confirm]").fill(password);
  await admin.getByRole("button", { name: "Create password and sign in" }).click();
  await admin.getByRole("row").filter({ hasText: "This device" }).getByRole("switch").click();

  for (const root of roots) {
    const page = await browser.newPage();
    const problems = [];
    page.on("requestfailed", req => {
      if (req.url().includes("/build/assets/") || req.failure()?.errorText === "csp") problems.push(req.url());
    });
    page.on("response", res => {
      if (res.url().includes("/build/assets/") && !res.ok()) problems.push(res.url());
    });
    await page.goto(root);
    const address = page.getByRole("combobox");
    await address.fill("artemis.ralota.com");
    await address.press("Enter");
    const openForm = page.getByText("Continue with password", { exact: true });
    await expect(openForm).toBeVisible({ timeout: 30_000 });
    const site = new URL(page.url());
    expect(site.origin).not.toBe(root);
    expect(site.pathname).toBe("/login");
    if (root === baseURL) expect(site.hostname).toMatch(/^web-.*\.localhost$/);
    else expect(site.hostname).toBe(ip);
    const assets = await page.locator('script[src], link[rel="modulepreload"], link[rel="stylesheet"], link[rel="preload"]')
      .evaluateAll(nodes => nodes.map(node => node.src || node.href));
    expect(assets.some(url => url.endsWith(".js"))).toBe(true);
    expect(assets.some(url => url.endsWith(".css"))).toBe(true);
    expect(assets.every(url => new URL(url).origin === site.origin)).toBe(true);
    await openForm.click();
    await expect(page.locator("input[type=password]")).toBeVisible();
    await page.locator('a[href$="/forgot-password"]').click();
    const back = page.getByText("Back to sign in", { exact: true });
    await expect(back).toBeVisible({ timeout: 25_000 });
    await expect(page).toHaveURL(site.origin + "/forgot-password");
    await back.click();
    await expect(openForm).toBeVisible({ timeout: 25_000 });
    await expect(page).toHaveURL(site.href);
    await page.reload();
    await expect(openForm).toBeVisible({ timeout: 25_000 });
    expect(problems).toEqual([]);
    await page.close();
  }
});
