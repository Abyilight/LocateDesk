import { test, expect } from "@playwright/test";
import { randomUUID } from "node:crypto";

// The normal verification uses loopback only. An explicit private address
// exercises real HTTP (not a secure browser context), limited to the server /32.
test("literal IP portal, local management, independent site ports and revocation", async ({ page: admin, browser, baseURL }) => {
  const ip = process.env.LD_TEST_IP;
  const port = process.env.LD_TEST_QUICK_PORT ?? (ip === "127.0.0.1" ? 5195 : 5194);
  const root = new URL("http://" + ip + ":" + port).origin;
  const client = await browser.newContext({ baseURL: root });
  const entry = await client.newPage();
  const post = (path, data, origin = root) => client.request.post(path, {
    headers: { Origin: origin, "X-Desk": "1" }, data
  });
  const credentials = { user: "admin", password: randomUUID(), setup: true };
  expect((await post("/api/login", credentials)).status()).toBe(403);
  expect((await client.request.get("/admin")).status()).toBe(403);
  expect((await client.request.get("/api/admin")).status()).toBe(403);
  expect((await post("/api/join", {}, baseURL)).status()).toBe(403);
  expect((await client.request.get("/api/client", { headers: { Host: "localhost:5194" } })).status()).toBe(400);
  await entry.goto("/");
  await expect(entry.getByText("Waiting for approval")).toBeVisible();
  await expect(entry.getByRole("link", {name:/Admin/})).toHaveCount(0);
  expect((await (await client.request.get("/api/client")).json()).local).toBe(false);
  expect((await client.request.post("/launch/web", { headers: { Origin: root },
    form: { address: "https://unlisted.test/" }, maxRedirects: 0 })).status()).toBe(302);
  await admin.goto("/admin");
  await admin.locator("[name=password]").fill(credentials.password);
  await admin.locator("[name=confirm]").fill(credentials.password);
  await admin.getByRole("button", { name: "Create password and sign in" }).click();
  await expect(admin.locator(".server")).toContainText(root);
  await expect(admin.locator(".server a")).toHaveAttribute("href", root + "/");
  await admin.setViewportSize({ width: 390, height: 820 });
  await expect(admin.locator(".server a")).toBeInViewport();
  await expect(admin.getByRole("button", { name: "Copy LAN URL" })).toBeInViewport();
  await admin.setViewportSize({ width: 1380, height: 850 });
  expect((await post("/api/login", { ...credentials, setup: false })).status()).toBe(403);
  const allow = admin.getByRole("row").filter({ hasText: "This device" }).getByRole("switch");
  await allow.click();
  await expect(entry.getByRole("combobox")).toBeVisible();
  await expect(entry.getByRole("link", {name:"Admin console"})).toHaveCount(0);
  const bundle = await entry.locator('script[src^="/assets/app.js?v="]').getAttribute("src");
  expect((await client.request.get(bundle)).headers()["cache-control"]).toContain("immutable");
  for (const path of ["/", "/api/client", "/assets/app.js?v=old"]) {
    expect((await client.request.get(path)).headers()["cache-control"]).toContain("no-store");
  }
  // Six tab-local SSE sockets used to exhaust the browser's HTTP/1.1 pool
  // and stall the next tab and all launch POSTs on the same IP and port.
  const extras = [];
  for (let i = 0; i < 7; ++i) {
    const tab = await client.newPage();
    await tab.goto("/", { timeout: 6000 });
    await expect(tab.getByRole("combobox")).toBeVisible();
    extras.push(tab);
  }
  // After device approval, a clean browser can use the IP address without any setup.
  const fresh = await browser.newPage();
  await fresh.goto(root);
  await expect(fresh.getByRole("combobox")).toBeVisible();
  const shortcuts = page => page.getByRole("region", { name: "Shortcuts" });
  await expect(shortcuts(entry).getByRole("button")).toHaveCount(1);
  await expect(shortcuts(entry)).toContainText("Test site");
  await admin.getByRole("button", { name: "Websites" }).click();
  const dialog = admin.getByRole("dialog");
  await test.step("Admin controls demo login on already open and newly launched browsers", async () => {
    await expect(admin.getByRole("button", { name: "Add test site" })).toHaveCount(0);
    const card = admin.getByRole("article").filter({ hasText: "Test site" });
    const open = card.getByRole("link", { name: "Open test" });
    await expect(card.getByRole("status")).toHaveText("Signed out");
    const next = admin.context().waitForEvent("page");
    await open.click();
    const server = await next;
    const visitTest = async p => {
      await p.goto(root);
      await shortcuts(p).getByRole("button", { name: /Test site/ }).click();
      await expect(p.getByRole("heading", { name: "Test site" })).toBeVisible();
    };
    async function check(p, code) {
      await expect(p.getByRole("status")).toHaveText(code ? "Signed in" : "Signed out");
      await expect(p.locator("#account")).toHaveText(code ? "demo" : "—");
      await expect(p.locator("#code")).toHaveText(code || "—");
      await expect(p.getByRole("region", { name: "Login test" }).getByRole("button")).toHaveCount(0);
    }
    const lan = await client.newPage();
    await lan.setViewportSize({ width: 360, height: 720 });
    await visitTest(lan);
    await check(lan);
    await check(server);
    const site = (await (await client.request.get("/api/client")).json()).device.sites.find(s => s.name === "Test site");
    expect((await post("/api/admin/sites/" + site.id, { action: "test-login" })).status()).toBe(403);
    const siteOrigin = new URL(lan.url()).origin;
    expect((await post(siteOrigin + "/login", {}, siteOrigin)).status()).toBe(405);

    await test.step("Native timing is local; only versioned interface assets are reusable", async () => {
      for (const path of ["/status.js", "/style.css"]) {
        const versioned = await lan.locator(path === "/status.js" ? "script[src]" : 'link[rel="stylesheet"]')
          .getAttribute(path === "/status.js" ? "src" : "href");
        expect(versioned).toMatch(/\?v=[0-9a-f]{16}$/);
        const response = await lan.request.get(siteOrigin + versioned, { headers: { "Accept-Encoding": "gzip" } });
        expect(response.headers()["cache-control"]).toContain("immutable");
        expect(response.headers()["content-encoding"]).toBe("gzip");
        expect((await lan.request.get(siteOrigin + path + "?v=old")).headers()["cache-control"]).toBe("no-store");
      }
      expect((await lan.request.get(siteOrigin + "/session")).headers()["cache-control"]).toBe("no-store");
      const local = lan.getByRole("region", { name: "Local response" });
      const hit = local.getByRole("button", { name: "Tap to test" });
      const traffic = [];
      const record = request => traffic.push(request.url());
      lan.on("request", record);
      await hit.click();
      await expect(local).toContainText("Last 1 tap");
      await hit.press("Enter");
      await expect(local).toContainText("Last 2 taps");
      await expect(local.locator("#local-ms")).toHaveText(/^\d+\.\d$/);
      lan.off("request", record);
      expect(traffic).toEqual([]);
    });

    await test.step("Test only the granted server connection, even with the demo signed out", async () => {
      const paths = [];
      const observe = request => paths.push([request.method(), request.url()]);
      lan.on("request", observe);
      const panel = lan.getByRole("region", { name: "Network test" });
      const run = panel.getByRole("button");
      const result = panel.locator("#result");
      await expect(panel).toContainText("not your internet speed");
      await expect(run).toHaveText("Run test");
      await run.click();
      await panel.getByRole("button", { name: "Stop test" }).click();
      await expect(result).toHaveText("Test stopped.");
      const downloads = () => paths.filter(([, url]) => new URL(url).pathname === "/network/download");
      expect(downloads()).toHaveLength(0);
      await lan.route("**/network/ping", route => route.fulfill({ status: 503 }), { times: 1 });
      await run.click();
      await expect(result).toContainText("Test failed");
      await expect(panel.locator("#speed")).toHaveText("—");
      paths.length = 0;
      await run.click();
      await expect(result).toContainText("Complete · 35 probes · 7 download samples", { timeout: 15000 });
      lan.off("request", observe);
      expect(paths.every(([method, url]) => method === "GET" && new URL(url).origin === siteOrigin)).toBe(true);
      expect(paths.filter(([, url]) => url === siteOrigin + "/network/ping")).toHaveLength(39);
      expect(downloads().length).toBeGreaterThanOrEqual(2);
      expect(downloads().length).toBeLessThanOrEqual(16);
      await expect(panel.locator("#range")).toContainText("HTTP RTT (P10–P90)");
      await expect(panel.locator("#range")).toContainText("Download range");
      expect(Number(await panel.locator("#latency").innerText())).toBeGreaterThan(0);
      expect(Number(await panel.locator("#socket-rtt").innerText())).toBeGreaterThan(0);
      await expect(panel.locator("#socket-detail")).toContainText("15 messages");
      expect(Number(await panel.locator("#jitter").innerText())).toBeGreaterThanOrEqual(0);
      expect(Number(await panel.locator("#speed").innerText())).toBeGreaterThan(0);
      await expect(panel.locator("#rate")).toContainText("MB/s");
      expect(await lan.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      await lan.screenshot({ path: test.info().outputPath("network-result.png"), fullPage: true });
      await lan.getByRole("link", { name: "Check again" }).click();
      await expect(result).toContainText("Complete");
      await check(lan);
    });

    if (ip === "127.0.0.1") await test.step("Repeat on a known link without including browser scheduling or reusing results", async () => {
      test.setTimeout(65000);
      const cdp = await client.newCDPSession(lan);
      try {
        const run = lan.getByRole("button", { name: "Run again" });
        const result = lan.locator("#result");
        const throttle = (latency, mbps) => cdp.send("Network.emulateNetworkConditions", {
          offline: false, latency, downloadThroughput: mbps * 125000, uploadThroughput: -1
        });
        await throttle(25, 16);
        await run.click();
        await expect(result).toContainText("Measuring download", { timeout: 8000 });
        await lan.getByRole("button", { name: "Stop test" }).click();
        await expect(result).toHaveText("Test stopped.");
        await expect(lan.locator("#speed")).toHaveText("—");
        await expect(lan.locator("#range")).toBeEmpty();

        const measure = async (ms, mbps) => {
          await throttle(ms, mbps);
          await run.click();
          await expect(result).toContainText("Complete", { timeout: 16000 });
          await expect(lan.locator("#range")).toContainText("HTTP RTT");
          const latency = Number(await lan.locator("#latency").innerText());
          const speed = Number(await lan.locator("#speed").innerText());
          expect(Math.abs(latency - ms)).toBeLessThan(4);
          expect(Math.abs(speed - mbps)).toBeLessThan(mbps * .12);
          return { latency, speed };
        };
        const first = await measure(25, 16);
        const second = await measure(25, 16);
        expect(Math.abs(first.latency - second.latency)).toBeLessThan(3);
        expect(Math.abs(first.speed - second.speed)).toBeLessThan(1.6);
        await measure(7, 100);
      } finally {
        await cdp.detach();
      }
    });

    // Disable the HTTP fallback for this change to prove the live push works.
    await lan.route("**/session", route => route.abort());
    const signInAt = performance.now();
    await card.getByRole("button", { name: "Sign in as demo" }).click();
    await lan.locator("#badge.in").waitFor({timeout:3000});
    console.log("Test site: admin click to signed-in badge (ms)", Math.round(performance.now() - signInAt));
    await lan.unroute("**/session");
    await expect(card.getByRole("status")).toContainText("Signed in");
    const code = await card.locator("code").innerText();
    expect(code).toMatch(/^[A-F0-9]{4}-[A-F0-9]{4}$/);
    await expect(shortcuts(entry)).toContainText("Signed in as demo");
    await check(lan, code);
    await check(server, code);
    // A browser whose proxy blocks WebSockets still needs login updates.
    await fresh.routeWebSocket("**/session/live", ws => ws.close());
    await visitTest(fresh);
    await check(fresh, code);
    await lan.reload();
    await check(lan, code);
    await expect(lan.locator("body")).toHaveCSS("display", "grid");
    expect(await lan.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    expect((await client.cookies()).some(c => c.name === "test_session")).toBe(false);
    expect((await client.request.get(siteOrigin + "/session")).headers()["cache-control"]).toContain("no-store");
    expect((await post(siteOrigin + "/logout", {}, siteOrigin)).status()).toBe(405);
    await admin.screenshot({ path: test.info().outputPath("test-site-shortcut.png") });
    await lan.screenshot({ path: test.info().outputPath("test-site-client.png"), fullPage: true });
    await server.screenshot({ path: test.info().outputPath("test-site-server.png"), fullPage: true });
    await card.getByRole("button", { name: "Sign out demo" }).click();
    await expect(card.getByRole("status")).toHaveText("Signed out");
    await expect(shortcuts(entry)).toContainText("Signed out");
    await Promise.all([check(server), check(lan), check(fresh)]);
    await visitTest(fresh);
    await check(fresh);
    await fresh.goto(root);
    await card.getByRole("button", { name: "Edit Test site" }).click();
    await expect(dialog.getByText("Manage shared access")).toHaveCount(0);
    await dialog.getByRole("button", { name: "Remove" }).click();
    await dialog.getByRole("button", { name: "Confirm" }).click();
    await expect(shortcuts(entry)).toHaveCount(0);
    await expect(admin.getByRole("button", { name: "Add test site" })).toBeVisible();
    expect((await client.request.get(lan.url())).status()).toBe(403);
    expect((await client.request.get(siteOrigin + "/network/ping")).status()).toBe(403);
    expect((await client.request.get(siteOrigin + "/network/download")).status()).toBe(403);
    await expect(lan.getByText(/do not have access/)).toBeVisible();
    await server.close();
    await lan.close();
  });
  // A newly assigned shortcut reaches open LAN tabs without refreshing.
  // Both browser and non-browser clients get real grants. Stub only the
  // final GET to the public destination so this stays offline.
  await admin.getByRole("button", { name: "Add website" }).click();
  await dialog.getByLabel("Website name").fill("Team reports");
  await dialog.getByLabel("Website URL").fill("https://team.test/reports");
  await dialog.getByRole("button", { name: "Add website" }).click();
  await expect(shortcuts(entry)).toContainText("Team reports");
  await expect(shortcuts(entry)).toContainText("Native");
  await expect(admin.getByText("Native · Separate sign-ins in each browser")).toBeVisible();
  await expect(shortcuts(extras[0])).toContainText("team.test/reports");
  const reports = (await (await client.request.get("/api/client")).json()).device.sites.find(s => s.name === "Team reports");
  const launches = [];
  fresh.on("request", req => { if (req.method() === "POST" && req.isNavigationRequest()) launches.push(req.url()); });
  await fresh.route("**/reports", async route => {
    expect(route.request().method()).toBe("GET");
    await route.fulfill({ contentType: "text/plain", body: "Reports ready" });
  });
  await shortcuts(fresh).getByRole("button", { name: /Team reports/ }).click();
  await expect(fresh.locator("body")).toContainText("Reports ready");
  const target = new URL(fresh.url());
  expect(target.hostname).toBe(ip);
  expect(target.origin).not.toBe(root);
  expect(target.pathname).toBe("/reports");
  expect(launches).toEqual([root + "/launch/" + reports.id]);
  expect((await fresh.context().cookies()).find(c => c.name === "ld-grant-" + target.port)?.httpOnly).toBe(true);
  const form = await client.request.post("/launch/" + reports.id, {
    headers: { Origin: root, Accept: "*/*" }, form: { address: reports.url }
  });
  expect(form.status()).toBe(200);
  const html = await form.text();
  const action = html.match(/action="([^"]+)"/)[1];
  expect(action).toBe(target.origin + "/.locatedesk/enter");
  const redeem = () => client.request.post(action, { headers: { Origin: root },
    form: { ticket: html.match(/name="ticket" value="([^"]+)"/)[1] }, maxRedirects: 0 });
  const handoff = await redeem();
  expect(handoff.status()).toBe(303);
  expect(handoff.headers().location).toBe(target.href);
  expect((await redeem()).status()).toBe(403);
  await admin.getByRole("button", { name: /^Devices/ }).click();
  await fresh.close();
  async function visit(name) {
    const page = await client.newPage();
    await page.goto("/");
    await page.getByRole("combobox").fill(name);
    await page.getByRole("combobox").press("Enter");
    await expect(page.locator("#status")).toContainText(/(WebSocket|SSE) connected/);
    expect(new URL(page.url()).hostname).toBe(ip);
    expect(new URL(page.url()).origin).not.toBe(root);
    return page;
  }
  const [pulse, board] = await Promise.all([visit("Signal monitor"), visit("Team board")]);
  expect(pulse.url()).not.toBe(board.url());
  await pulse.reload();
  await expect(pulse.locator("#count")).toContainText("samples");
  await board.getByRole("textbox").fill("Local message");
  await board.getByRole("button").click();
  await expect(board.locator("article")).toContainText("Local message");
  const wrongHost = await client.request.get(pulse.url(), { headers: { Host: new URL(root).host } });
  expect(wrongHost.status()).toBe(400);
  expect((await post(board.url() + "notes", { text: "wrong origin" }, new URL(pulse.url()).origin)).status()).toBe(403);
  const launch = async address => {
    const response = await client.request.post("/launch/web", { headers: { Origin: root }, form: { address } });
    expect(response.status()).toBe(200);
    return new URL((await response.text()).match(/action="([^"]+)"/)[1]);
  };
  const free = await launch("https://example.test/one");
  expect(free.hostname).toBe(ip);
  expect(free.origin).toBe((await launch("https://example.test/two")).origin);
  expect([root, new URL(pulse.url()).origin, new URL(board.url()).origin,
    (await launch("https://different.test/")).origin]).not.toContain(free.origin);
  expect((await client.request.get(free.origin)).status()).toBe(403);

  // Keep the actual authorized launch POST. Only the first upstream
  // GET is simulated: a redirect to another port must not inherit form-action.
  const web = await client.newPage();
  const posted = [];
  web.on("request", req => { if (req.method() === "POST" && req.isNavigationRequest()) posted.push(req.url()); });
  await web.route(free.origin + "/one", route => {
    expect(route.request().method()).toBe("GET");
    return route.fulfill({ status: 302, headers: { Location: pulse.url() }, body: "" });
  });
  await web.goto("/");
  await web.getByRole("combobox").fill("example.test/one");
  await web.getByRole("button", { name: "Go" }).click();
  await expect(web).toHaveURL(pulse.url());
  expect(posted).toEqual([root + "/launch/web"]);
  const grant = (await client.cookies()).find(c => c.name === "ld-grant-" + free.port);
  expect(grant?.httpOnly).toBe(true);
  await expect(web.locator("#status")).toContainText(/(WebSocket|SSE) connected/);
  await web.close();

  // The bare video home pages can use their canonical site grants immediately,
  // without changing the route for arbitrary URLs or granting a CDN a browser port.
  for (const domain of ["youtube.com", "tiktok.com"]) {
    const bare = await launch("https://" + domain + "/");
    expect(bare.origin).toBe((await launch("https://www." + domain + "/")).origin);
    expect(bare.origin).not.toBe((await launch("https://" + domain + "/other")).origin);
    expect((await client.request.get(bare.origin + "/.locatedesk/media/i.ytimg.com/vi/test")).status()).toBe(403);
  }
  if (process.env.LD_TEST_PUBLIC === "1") {
    test.setTimeout(120_000);
    for (const [address, title] of [["google.com", /Google/i], ["baidu.com", /百度/], ["github.com", /GitHub/i]]) {
      const site = await client.newPage();
      await site.goto("/");
      const input = site.getByRole("combobox");
      await input.fill(address);
      if (address === "baidu.com") await site.getByRole("button", { name: "Go" }).click();
      else await input.press("Enter");
      await expect(site).toHaveTitle(title, { timeout: 30_000 });
      await expect(site.locator("body")).toBeVisible();
      expect(new URL(site.url()).hostname).toBe(ip);
      expect(new URL(site.url()).origin).not.toBe(root);
      await site.close();
    }
  }
  const mediaUrls = [];
  const youtubeOnly = process.env.LD_TEST_YOUTUBE === "1";
  if (youtubeOnly || process.env.LD_TEST_MEDIA === "1") {
    test.setTimeout(220_000);
    async function openMedia(address) {
      const tab = await client.newPage();
      await tab.goto("/");
      if (youtubeOnly) {
        // A LAN client can reach the gateway but never receive a response
        // from Google Fonts. Leave stylesheets pending until the tab closes.
        const cdp = await client.newCDPSession(tab);
        await cdp.send("Fetch.enable", { patterns: [{ urlPattern: "*://fonts.googleapis.com/*" }] });
      }
      const box = tab.getByRole("combobox");
      await box.fill(address);
      await box.press("Enter", { noWaitAfter: true });
      await tab.waitForURL(url => url.hostname === ip && url.origin !== root, { waitUntil: "commit", timeout: 35_000 });
      return tab;
    }
    const youtube = await openMedia("youtube.com");
    const search = youtube.locator('input[name="search_query"]');
    // The skeleton contains an input before the masthead has wired Enter.
    await expect(youtube.getByRole("banner").getByRole("link", { name: /登入|Sign in/i }).first())
      .toBeVisible({ timeout: 35_000 });
    await expect(search).toBeVisible({ timeout: 35_000 });
    if (youtubeOnly) {
      const home = youtube.locator('ytd-browse[page-subtype="home"]:visible');
      const cards = home.locator('a[href^="/watch?v="]:visible');
      await expect(cards.first()).toBeVisible({ timeout: 20_000 });
      expect(new URL(await cards.first().evaluate(a => a.href)).origin).toBe(new URL(youtube.url()).origin);
      await expect.poll(() => home.evaluate(h => [...h.querySelectorAll("img")].some(img =>
        img.naturalWidth > 100 && img.src.startsWith(location.origin + "/.locatedesk/media/i.ytimg.com/"))),
        { timeout: 15_000 }).toBe(true);
    }
    await search.fill("NASA");
    await search.press("Enter", { noWaitAfter: true });
    await youtube.waitForURL(url => url.hostname === ip && url.pathname === "/results", { waitUntil: "commit" });
    await expect(youtube.locator('[data-ld-videos]')).toBeHidden();
    await expect(youtube.locator('ytd-search a[href^="/watch?v="]:visible').first()).toBeVisible({ timeout: 25_000 });
    await expect.poll(() => youtube.evaluate(() => [...document.querySelectorAll("ytd-search img")].some(img =>
      img.naturalWidth > 50 && img.src.startsWith(location.origin + "/.locatedesk/media/i.ytimg.com/"))),
      { timeout: 25_000 }).toBe(true);
    const playerFile = await youtube.locator('script[src^="/s/"]').first().evaluate(script => script.src);
    expect(new URL(playerFile).origin).toBe(new URL(youtube.url()).origin);
    mediaUrls.push(playerFile);
    if (youtubeOnly && process.env.LD_TEST_PLAYBACK === "1") {
      // A 403 on get_watch used to force a full document reload per click.
      const origin = new URL(youtube.url()).origin;
      const start = await youtube.evaluate(() => performance.timeOrigin);
      const link = youtube.locator('ytd-search a#video-title[href^="/watch?v="]:visible, ' +
        'ytd-search yt-lockup-view-model a[href^="/watch?v="]:visible, ytd-video-renderer a#thumbnail[href^="/watch?v="]:visible').first();
      await Promise.all([
        youtube.waitForResponse(r => new URL(r.url()).origin === origin &&
          new URL(r.url()).pathname === "/youtubei/v1/get_watch" && r.ok(), { timeout: 30_000 }),
        link.click({ timeout: 10_000 })
      ]);
      await youtube.waitForURL(url => url.origin === origin && url.pathname === "/watch", { waitUntil: "commit" });
      expect(await youtube.evaluate(() => performance.timeOrigin)).toBe(start);
      await youtube.waitForFunction(() => [...document.querySelectorAll("#movie_player video")].some(v =>
        v.videoWidth > 0 && v.clientWidth > 100 && v.currentTime > 1 && !v.paused &&
        v.getVideoPlaybackQuality().totalVideoFrames > 1), undefined, { timeout: 40_000 });
    }
    await youtube.close();

    const addresses = ["youtu.be/jNQXAC9IVRw"];
    if (!youtubeOnly) {
      const tiktok = await openMedia("tiktok.com");
      // Some desktop layouts reveal the input only after opening Search.
      await expect(tiktok.getByText(/^(探索|Explore)$/i).filter({ visible: true }).first())
        .toBeVisible({ timeout: 45_000 });
      await expect(tiktok.locator("body")).toContainText(/搜尋|Search/, { useInnerText: true });
      const mediaUrl = await tiktok.locator('script[src^="/.locatedesk/media/"]').first().evaluate(script => script.src);
      expect(new URL(mediaUrl).origin).toBe(new URL(tiktok.url()).origin);
      mediaUrls.push(mediaUrl);
      await tiktok.close();
      addresses.push("www.tiktok.com/@scout2015/video/6718335390845095173");
    }

    if (process.env.LD_TEST_PLAYBACK === "1") {
      test.setTimeout(330_000);
      for (const address of addresses) {
        const tab = await openMedia(address);
        if (address.startsWith("youtu.be/")) {
          expect(new URL(tab.url()).pathname).toBe("/watch");
          await Promise.all([
            tab.waitForResponse(r => r.url().includes(".googlevideo.com/videoplayback?") &&
              r.ok() && new URL(r.url()).origin === new URL(tab.url()).origin, { timeout: 45_000 }),
            tab.locator(".ytp-large-play-button").first().click({ timeout: 30_000 })
          ]);
        }
        // Ignore TikTok's offscreen capability-probe MP4. Verify decoded frames and playback time.
        await tab.waitForFunction(() => [...document.querySelectorAll("video")].some(video =>
          video.videoWidth > 0 && video.currentTime > 3 && video.getVideoPlaybackQuality().totalVideoFrames > 1 &&
          !video.paused && video.clientWidth > 100 &&
          !video.currentSrc.includes("playback1.mp4")), undefined, { timeout: 45_000 });
        expect(new URL(tab.url()).hostname).toBe(ip);
        await tab.close();
      }
    }
  }
  await allow.click();
  await expect(entry.getByText("Access disabled")).toBeVisible();
  await Promise.all(extras.map(tab => expect(tab.getByText("Access disabled")).toBeVisible()));
  expect((await client.request.get(free.origin)).status()).toBe(403);
  for (const mediaUrl of mediaUrls) expect((await client.request.get(mediaUrl)).status()).toBe(403);
  await expect(pulse.locator("#status")).toContainText("Disconnected");
  await expect(board.locator("#status")).toContainText("Disconnected");
  expect((await client.request.get(pulse.url())).status()).toBe(403);
  await client.close();
});
