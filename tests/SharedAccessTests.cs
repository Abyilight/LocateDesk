using LocateDesk;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Playwright;

internal static class SharedAccessTests
{
    public static async Task Run(string directory)
    {
        const string admin = "127.0.0.1";
        const string start = "https://shared.locatedesk.test/start";
        var portal = new Uri("https://desk.test");
        var hosting = new Hosting { DataDirectory = directory, TestSitesDirectory = Path.Combine(AppContext.BaseDirectory, "sites") };
        using var db = new Database(hosting);
        DeskState Start() => new(db, hosting, new EphemeralDataProtectionProvider());
        var state = Start();
        var session = state.Login(new Login("admin", DeskState.RandomId(), true), true, admin);
        state.EditSite("new", new("create", "Shared", start, null), admin, true);
        var id = state.Overview(admin).Sites.Single(s => s.Name == "Shared").Id;
        var a = new DevicePeer("192.0.2.11");
        var b = new DevicePeer("192.0.2.12");
        var other = new DevicePeer("192.0.2.13");
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }
        static void Denied(Action action, int status)
        {
            try { action(); }
            catch (DeskError e) when (e.Status == status) { return; }
            throw new Exception("Unexpected shared browser permission");
        }
        string DeviceId(DevicePeer peer) => state.Overview(admin).Devices.Single(d => d.Address == peer.Address).Id;
        foreach (var peer in new[] { a, b, other })
        {
            state.Client(peer, true);
            var row = state.Overview(admin).Devices.Single(d => d.Address == peer.Address);
            state.EditDevice(row.Id, new("edit", "Desk", peer == other ? [] : [id], AccessVersion: row.AccessVersion), admin);
            state.EditDevice(DeviceId(peer), new("allow"), admin);
        }
        (string Key, Access Value) Open(DevicePeer peer)
        {
            var handoff = state.Issue(peer, id, portal, null)!.Value;
            var grant = state.Redeem(handoff.Code, handoff.SiteId, portal.Authority, peer, null)!.Value;
            return (grant.Cookie, state.Access(grant.Cookie, handoff.SiteId, portal.Authority, peer)!);
        }
        var old = Open(a);
        var pending = state.Issue(b, id, portal, null)!.Value;
        Denied(() => state.PreviewSite(id, session, false), 403);
        Denied(() => state.PreviewSite(id, null, true), 403);
        Denied(() => state.PreviewSite("pulse", session, true), 409);
        var site = state.PreviewSite(id, session, true);
        await using var host = new BrowserHost(hosting);
        var login = await host.Create(site, state, CancellationToken.None);
        var setup = await login.NewTab(privateSetup: true);
        Check(!state.HasBrowserSites && !login.WarmTab(), "Private setup started a spare viewer");
        await setup.GotoAsync(start);
        await setup.Locator("#enter").ClickAsync();
        Denied(() => state.Publish(site, session, admin, login), 409);
        await setup.CloseAsync();
        state.Publish(site, session, admin, login);
        Check(state.HasBrowserSites && Start().HasBrowserSites, "No browser warmup after restart");
        var prepared = setup.Context.WaitForPageAsync(new() { Timeout = 5000 });
        Check(login.WarmTab() && !login.WarmTab(), "Unbounded speculative tabs");
        var blank = await prepared;
        Check(blank.Url == "about:blank" && await login.NewTab() == blank, "Did not consume the blank page");
        var independent = await login.NewTab();
        Check(independent != blank && independent.Url == "about:blank", "Two opens used the same speculative tab");
        await Task.WhenAll(blank.CloseAsync(), independent.CloseAsync());
        Console.WriteLine("PASS: blank prewarm, single-use claim, private preview exclusion and startup eligibility.");
        Check(old.Value.Revoked.IsCancellationRequested && state.Redeem(pending.Code, id, portal.Authority, b, null) == null,
            "Standard sessions survived the switch to a shared browser");
        Denied(() => state.Publish(site, session, admin, login), 409);
        Denied(() => state.EditSite(id, new("stop-sharing", null, null, null), admin, false), 403);
        var first = Open(a);
        var second = Open(b);
        var viewer = first.Value.Site.OriginId;
        Check(viewer != id && first.Key != second.Key && first.Value.Login == login && second.Value.Login == login &&
            state.Access(first.Key, viewer, portal.Authority, b) == null &&
            state.Access(first.Key, id, portal.Authority, a) == null &&
            state.Issue(other, id, portal, null) == null && state.Issue(other, viewer, portal, null) == null &&
            state.Client(other)!.Sites.Length == 0, "Grant, origin or device scopes overlapped");
        var typed = state.Issue(other, "web", portal, start)!.Value;
        var direct = state.Redeem(typed.Code, typed.SiteId, portal.Authority, other, null)!.Value;
        Check(state.Access(direct.Cookie, typed.SiteId, portal.Authority, other) is { Login: null, Site.Shared: false },
            "An unlisted visit borrowed the server browser");

        // A site selection is an additional limit, not a shortcut around the
        // device's own rules. Changing it only revokes the removed viewers.
        var pendingA = state.Issue(a, id, portal, null)!.Value;
        long? Version() => state.Overview(admin).Sites.Single(s => s.Id == id).AccessVersion;
        void Limit(string[]? ids) => state.EditSite(id, new("limit-devices", null, null, null, ids, Version()), admin, true);
        var originalVersion = Version();
        Denied(() => Limit(null), 400);
        Denied(() => Limit([DeviceId(a), DeviceId(a)]), 400);
        Denied(() => Limit(["removed"]), 409);
        Check(!first.Value.Revoked.IsCancellationRequested && !second.Value.Revoked.IsCancellationRequested,
            "Invalid device selection partially applied");
        Limit([DeviceId(b), DeviceId(other)]);
        var selected = state.Overview(admin).Sites.Single(s => s.Id == id).DeviceIds;
        Check(selected != null && selected.SequenceEqual([DeviceId(b), DeviceId(other)]) &&
            state.Client(b)!.Sites is [{ DeviceIds: null, AccessVersion: null }] && state.Client(a)!.Sites.Length == 0 &&
            state.Client(other)!.Sites.Length == 0 && state.Issue(other, id, portal, null) == null &&
            state.Issue(a, id, portal, null) == null && first.Value.Revoked.IsCancellationRequested &&
            !second.Value.Revoked.IsCancellationRequested &&
            state.Access(second.Key, viewer, portal.Authority, b)?.Login == login,
            "A per-site selection leaked IDs, expanded device scope, or cleared the wrong session");
        var reloaded = Start();
        Denied(() => reloaded.EditSite(id, new("inherit-devices", null, null, null, AccessVersion: originalVersion), admin, true), 409);
        Denied(() => reloaded.EditSite(id, new("limit-devices", null, null, null, [DeviceId(a)], originalVersion), admin, true), 409);
        Denied(() => reloaded.EditSite(id, new("inherit-devices", null, null, null), admin, true), 409);
        Check(reloaded.Client(a)!.Sites.Length == 0 && reloaded.Client(b)!.Sites is [{ BrowserStatus: "waiting" }],
            "Device selection was lost at restart");
        state.EditSite(id, new("inherit-devices", null, null, null, AccessVersion: Version()), admin, true);
        Check(state.Redeem(pendingA.Code, viewer, portal.Authority, a, null) == null &&
            state.Access(first.Key, viewer, portal.Authority, a) == null, "A stale ticket or grant came back");
        first = Open(a);
        state.EditDevice(DeviceId(a), new("deny"), admin);
        Check(first.Value.Revoked.IsCancellationRequested && !second.Value.Revoked.IsCancellationRequested,
            "Stopping one device affected another");
        var tab = await second.Value.Login!.NewTab();
        await tab.GotoAsync(start);
        Check(await tab.Locator("#enter").InnerTextAsync() == "Signed in", "Second device lost the shared login");
        await tab.CloseAsync();
        var restored = Start();
        Check(restored.Client(b)!.Sites is [{ BrowserStatus: "waiting" }] && restored.Issue(b, id, portal, null) == null,
            "Restart must not silently fall back to the standard proxy");
        Limit([]);
        Check(second.Value.Revoked.IsCancellationRequested && state.Client(b)!.Sites.Length == 0 &&
            Start().Client(b)!.Sites.Length == 0, "Empty site selection was treated as all devices");
        Limit([DeviceId(b)]);
        second = Open(b);
        Check(second.Value.Login == login, "Selecting a device reset a shared login");
        state.EditSite(id, new("remove", null, null, null), admin, true);
        Check(!state.HasBrowserSites && second.Value.Revoked.IsCancellationRequested && state.Issue(b, id, portal, null) == null,
            "Site removal left the shared browser accessible");
        Console.WriteLine("PASS: private preview, shared login, per-site device selections, isolated revocation and restart.");
        await CheckCastRecovery(host, state);
        await CheckStorage(host, state);
        await CheckCompatibility(host, state, Start, session, admin);
        await ArtemisTests.CheckBrowserPreloads(hosting, state);
    }

    private static async Task CheckCastRecovery(BrowserHost host, DeskState state)
    {
        const string origin = "https://artemis.locatedesk.test/";
        await using var login = await host.Create(new("screen", "Screen", origin, true, null), state, default);
        var tab = await login.NewTab();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await tab.RouteAsync(origin + "**", async route =>
        {
            if (route.Request.Url == origin + "gate.js")
            {
                await ready.Task;
                await route.FulfillAsync(new() { ContentType = "text/javascript", Body = "document.body.style.background='green'" });
            }
            else await route.FulfillAsync(new() { ContentType = "text/html", Body = "<body><script defer src='/gate.js'></script></body>" });
        });
        var flow = new BrowserFrames();
        flow.Select("saver", true);
        flow.Begin();
        await using var display = new BrowserDisplay(login, tab, flow);
        await display.Start(origin, 1440, 840, default);
        // Simulate Chromium losing capture between navigation commit and DOM ready.
        await tab.Screencast.StopAsync();
        while (display.Frames.TryRead(out _)) { }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        ready.SetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var first = await display.Frames.ReadAsync(timeout.Token);
        var elapsed = timer.ElapsedMilliseconds;
        // Check a real downscaled JPEG, not a one-off full-size screenshot.
        var marker = first.Data.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xff, 0xc0]);
        if (marker < 0 || System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(first.Data.AsSpan(marker + 7)) != 1152)
            throw new Exception("Lost the adaptive capture size during recovery");
        await tab.EvaluateAsync("document.body.style.background='red'");
        var second = await display.Frames.ReadAsync(timeout.Token);
        if (first.View != second.View || first.Data.AsSpan().SequenceEqual(second.Data))
            throw new Exception("Display did not resume live updates after a missed cast");
        await tab.CloseAsync();
        Console.WriteLine($"PASS: recovered missing Artemis cast in {elapsed} ms, preserved scale and delivered subsequent changes.");
    }

    private static async Task CheckCompatibility(BrowserHost host, DeskState state, Func<DeskState> restart,
        string session, string admin)
    {
        const string address = "https://shared.locatedesk.test/tab-only";
        const string app = "app.locatedesk.test";
        state.EditSite("new", new("create", "Tab test", address, null), admin, true);
        var id = state.Overview(admin).Sites.Single(s => s.Name == "Tab test").Id;
        var site = state.PreviewSite(id, session, true);
        await using var login = await host.Create(site, state, CancellationToken.None);
        foreach (var invalid in new[] { "*", "*.locatedesk.test", "localhost", "127.0.0.1", "https://app.locatedesk.test",
            "a.example:443", "a.example/path", "a.example?q", "x@a.example", "app..example", "a.example." })
        {
            try { login.Configure(new(false, [invalid])); }
            catch (DeskError e) when (e.Status == 400) { continue; }
            throw new Exception("Invalid app domain was accepted");
        }
        var setup = await login.NewTab(privateSetup: true);
        await setup.GotoAsync(address);
        await setup.Locator("#enter").ClickAsync();
        await setup.Locator("input").FillAsync("private");
        await setup.EvaluateAsync("history.pushState({}, '', '/private-setup')");
        foreach (var invalid in new[] { "https://other.locatedesk.test/", "https://app.locatedesk.test/?user=1",
            "https://app.locatedesk.test/#code", "https://app.locatedesk.test/#/orders?user=1" })
        {
            try { login.Configure(new(true, [app], invalid)); }
            catch (DeskError e) when (e.Status == 400) { continue; }
            throw new Exception("Unsafe landing page was accepted");
        }
        const string landing = "https://app.locatedesk.test/#/home";
        login.Configure(new(true, [app.ToUpperInvariant(), app], landing));
        if (login.StartPage(address) != landing || login.StartPage(address + "#/deep") != address + "#/deep")
            throw new Exception("Landing page ignored or overrode a typed deep link");
        await login.FinishPreviewTab(setup, check: false);
        if (!login.Approved(app) || login.Approved("other." + app) || login.Approved("identity.locatedesk.test"))
            throw new Exception("App scope was not an exact host match");
        state.Publish(site, session, admin, login);
        var fresh = restart().Overview(admin).Sites.Single(s => s.Id == id);
        if (fresh is not { BrowserStatus: "waiting", Settings: { TabMode: true, Domains: [app], StartUrl: landing } })
            throw new Exception("Compatibility settings or sign-in lifetime changed across restart");
        if (!login.WarmTab()) throw new Exception("Tab mode did not reserve an isolated blank page");
        var pages = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => login.NewTab()));
        if (pages.Distinct().Count() != pages.Length) throw new Exception("Concurrent opens shared a page");
        await Task.WhenAll(pages.Select(async page =>
        {
            await page.GotoAsync(address);
            if (await page.Locator("#enter").InnerTextAsync() != "Signed in" ||
                !await page.EvaluateAsync<bool>("!window.opener && history.length === 1 && !document.querySelector('input').value"))
                throw new Exception("Tab mode lost the session or exposed the setup page");
            await page.CloseAsync();
        }));
        state.EditSite(id, new("stop-sharing", null, null, null), admin, true);
        if (state.Overview(admin).Sites.Single(s => s.Id == id) is not { Settings: null, Shared: false })
            throw new Exception("Turning off shared access retained extended domain permissions");
        Console.WriteLine("PASS: exact app domains, isolated concurrent tabs without private history, persisted options and reset.");
    }

    private static async Task CheckStorage(BrowserHost host, DeskState state)
    {
        // Offline synthetic website: one fixed non-secret marker in a server
        // session cookie and another in IndexedDB. No requests leave the test.
        const string origin = "https://storage.locatedesk.test/";
        var site = new Site("s-one", "Storage", origin, true, null);
        await using var first = await host.Create(site, state, CancellationToken.None);
        await using var other = await host.Create(site with { Id = "s-two" }, state, CancellationToken.None);
        static async Task Visit(BrowserLogin context, bool enter, bool expected)
        {
            var page = await context.NewTab(privateSetup: enter);
            await page.RouteAsync(origin + "**", async route =>
            {
                var signedIn = await route.Request.HeaderValueAsync("cookie") == "fixture=on";
                var reply = new RouteFulfillOptions { ContentType = "text/html", Body = signedIn ? "demo" : "visitor" };
                if (route.Request.Url == origin + "enter")
                    reply.Headers = new Dictionary<string, string> { ["Set-Cookie"] = "fixture=on; Secure; HttpOnly; Path=/; SameSite=Lax" };
                await route.FulfillAsync(reply);
            });
            await page.GotoAsync(enter ? origin + "enter" : origin);
            var dbMarker = await page.EvaluateAsync<bool>("""
                write => new Promise((resolve, reject) => {
                  const request = indexedDB.open("demo", 1);
                  request.onupgradeneeded = () => request.result.createObjectStore("markers");
                  request.onerror = () => reject(request.error);
                  request.onsuccess = () => {
                    const db = request.result;
                    const tx = db.transaction("markers", "readwrite");
                    const records = tx.objectStore("markers");
                    const old = records.get("active");
                    if (write) records.put(true, "active");
                    tx.oncomplete = () => { db.close(); resolve(old.result === true); };
                    tx.onabort = () => reject(tx.error);
                  };
                })
                """, enter);
            if (dbMarker != expected || (await page.Locator("body").InnerTextAsync() == "demo") != expected ||
                !await page.EvaluateAsync<bool>("document.cookie === ''"))
                throw new Exception("Dedicated browser storage lost, exposed or shared between shortcuts");
            await page.CloseAsync();
        }
        await Visit(first, enter: true, expected: false);
        await Visit(first, enter: false, expected: true);
        await Visit(other, enter: false, expected: false);
        Console.WriteLine("PASS: HttpOnly session and IndexedDB survive new tabs but not a second same-origin shortcut.");
    }
}
