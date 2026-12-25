using LocateDesk;
using Microsoft.AspNetCore.DataProtection;

// Exercise distinct socket identities without exposing the disposable server to the LAN.
internal static class DeviceRuleTests
{
    public static void Run(string directory)
    {
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        CheckWebsiteUpgrade(Path.Combine(directory, "upgrade"));
        var options = new Hosting { DataDirectory = directory, TestSitesDirectory = Path.Combine(AppContext.BaseDirectory, "sites") };
        using var db = new Database(options);
        DeskState Start() => new(db, options, new EphemeralDataProtectionProvider());
        static void Check(bool success, string message)
        {
            if (!success) throw new Exception(message);
        }
        void Legacy(string address, string name, string status, string[]? sites)
        {
            var id = DeskState.RandomId(16);
            db.Write("device", id, new { Id = id, Name = name, Browser = "Chrome", Address = address,
                Created = DateTimeOffset.UtcNow, Status = status, Sites = sites, Stamp = DeskState.RandomId() }, null);
        }
        const string admin = "127.0.0.1";
        Legacy("::1", "Server", "active", ["pulse", "board"]);
        Legacy("::ffff:127.0.0.1", "", "active", ["board"]);
        Legacy(admin, "", "pending", null);
        Legacy("192.0.2.1", "Old PC", "active", null);
        Legacy("192.0.2.1", "", "blocked", null);
        var state = Start();
        var migrated = state.Overview(admin).Devices;
        var server = migrated.Single(d => d.Address == admin);
        Check(migrated.Length == 2 && server.Name == "Server" && server.Status == "active" &&
            server.Sites is ["board"] && migrated.Single(d => d.Address == "192.0.2.1").Status == "blocked",
            "Loopback, conflicting status, or shortcut migration failed");
        foreach (var d in migrated) state.EditDevice(d.Id, new("remove"), admin);
        state = Start();
        Check(state.Overview(admin).Devices.Length == 0, "A removed permission was imported again");

        var root = new Uri("https://desk.test");
        var peers = Enumerable.Range(10, 20).Select(i => new DevicePeer($"192.0.2.{i}", $"0200000000{i:X2}")).ToArray();
        var ids = new List<string>();
        foreach (var peer in peers)
        {
            state.EditDevice("new", new("edit", "PC " + peer.Address, ["pulse"]), admin, peer with { Mac = null });
            var entry = state.Overview(admin).Devices.Single(d => d.Address == peer.Address);
            Check(entry.Created == null && entry.SeenAt == null && !entry.Online && entry.Status != "active",
                "Saving a discovered name must not grant access or create presence");
            state.EditDevice(entry.Id, new("allow"), admin);
            ids.Add(entry.Id);
        }
        state = Start();
        var grants = new List<(string Cookie, Access Access)>();
        foreach (var peer in peers)
        {
            Check(state.Client(peer) is { Status: "active", Sites: [{Id: "pulse"}] } &&
                state.Client(peer, join: true)?.Status == "active", "Pre-approval was not applied on first contact");
            Check(state.Issue(peer, "board", root, null) == null, "Shortcut scope bypass");
            var ticket = state.Issue(peer, "pulse", root, null)!.Value;
            var grant = state.Redeem(ticket.Code, "pulse", root.Authority, peer, null)!.Value;
            grants.Add((grant.Cookie, state.Access(grant.Cookie, "pulse", root.Authority, peer)!));
        }
        var a = peers[0];
        var b = peers[1];
        Check(state.Overview(admin).Devices.Length == peers.Length && grants.All(g => g.Access != null), "Wrong device count");
        var other = state.Issue(a, "pulse", root, null)!.Value;
        Check(state.Redeem(other.Code, "pulse", root.Authority, b, null) == null &&
            state.Access(grants[0].Cookie, "pulse", root.Authority, b) == null, "A ticket or grant crossed devices");
        var ticket2 = state.Issue(a, "pulse", root, null)!.Value;
        var cookie2 = state.Redeem(ticket2.Code, "pulse", root.Authority, a, null)!.Value.Cookie;
        var browser2 = state.Access(cookie2, "pulse", root.Authority, a)!;
        Check(cookie2 != grants[0].Cookie, "Sessions were shared instead of permissions");
        state.EditDevice(ids[0], new("deny"), admin);
        Check(browser2.Revoked.IsCancellationRequested && grants[0].Access.Revoked.IsCancellationRequested &&
            state.Client(a, join: true)?.Status == "blocked" && state.Issue(a, "pulse", root, null) == null &&
            grants.Skip(1).All(g => !g.Access.Revoked.IsCancellationRequested) &&
            state.Access(grants[1].Cookie, "pulse", root.Authority, b) != null, "Revocation was not isolated to the device");
        var original = state.Overview(admin).Devices.Single(d => d.Id == ids[1]);
        state.EditDevice(ids[1], new("edit", Sites: [], AccessVersion: original.AccessVersion), admin);
        state.EditDevice(ids[1], new("rename", "Other"), admin);
        Check(grants[1].Access.Revoked.IsCancellationRequested && state.Client(b)?.Sites.Length == 0,
            "Removing a device shortcut left an active stream");
        foreach (var stale in new long?[] { original.AccessVersion, null })
        {
            try
            {
                Start().EditDevice(ids[1], new("edit", "Stale name", null, AccessVersion: stale), admin);
                throw new Exception("A stale or unversioned device edit was accepted");
            }
            catch (DeskError error) when (error.Status == 409) { }
        }
        Check(Start().Client(b) is { Name: "Other", Sites.Length: 0 }, "Stale device settings widened access after restart");

        var replaced = peers[2] with { Mac = "0200000000FE" };
        Check(state.Access(grants[2].Cookie, "pulse", root.Authority, replaced) == null &&
            state.Issue(replaced, "pulse", root, null) == null, "Different adapter reused a grant");
        Check(state.Client(replaced)?.Status == "pending" && grants[2].Access.Revoked.IsCancellationRequested,
            "Different adapter inherited the previous device permission");
        state = Start();
        Check(state.Overview(admin).Devices.Length == peers.Length &&
            state.Client(a)?.Status == "blocked" && state.Client(b)?.Status == "active" &&
            state.Client(peers[3] with { Mac = "0200000000FD" })?.Status == "pending",
            "Device policies or MAC binding did not survive restart");
        Console.WriteLine("PASS: migration, 20 distinct simulated LAN devices, pre-approval, isolated grants, address reuse and restart.");

        var extra = new DevicePeer("192.0.2.50", "020000000050", "New-PC");
        var network = new NetworkResponse(null, null, "Desk", null, "dns", DateTimeOffset.UtcNow,
            [new(extra.Address, extra.HostName, false, true, extra.Mac), new(b.Address, "Other", true, true, b.Mac)], null);
        var before = state.Overview(admin);
        string[] targets = [..before.Devices.Where(d => d.Status != "active").Select(d => d.Id), admin, extra.Address];
        try
        {
            state.EditAllDevices(new("allow", targets[..^1]), DevicePeer.Server, network, admin);
            throw new Exception("Stale all-device request was accepted");
        }
        catch (DeskError error) when (error.Status == 409) { }
        Check(state.Client(a)?.Status == "blocked" && state.Overview(admin).Devices.Length == peers.Length &&
            db.Load<Device>("machine").Count == peers.Length, "Stale request partially updated permissions");
        state.EditAllDevices(new("allow", targets), DevicePeer.Server, network, admin);
        state = Start();
        var enabled = state.Overview(admin);
        Check(enabled.Devices.Length == peers.Length + 2 && enabled.Devices.All(d => d.Status == "active") &&
            enabled.Devices.Single(d => d.Address == extra.Address) is { Created: null, Name: "New-PC" } &&
            state.Client(a)?.Sites is [{ Id: "pulse" }] && state.Client(b) is { Name: "Other", Sites.Length: 0 } &&
            state.Client(extra)?.Status == "active", "Bulk approval lost scope, aliases or discovery entries");
        var later = new DevicePeer("192.0.2.51");
        Check(state.Client(later, true)?.Status == "pending", "Future device was implicitly granted access");
        var ticketA = state.Issue(a, "pulse", root, null)!.Value;
        var grantA = state.Redeem(ticketA.Code, "pulse", root.Authority, a, null)!.Value;
        var live = state.Access(grantA.Cookie, "pulse", root.Authority, a)!;
        var pending = state.Issue(extra, "board", root, null)!.Value;
        var all = enabled.Devices.Select(d => d.Id).ToArray();
        state.EditAllDevices(new("deny", all), DevicePeer.Server, null, admin);
        Check(live.Revoked.IsCancellationRequested && state.Overview(admin).Devices.All(d => d.Status != "active") &&
            state.Client(later)?.Status == "pending", "Bulk revocation missed active devices or changed waiting devices");
        state.EditAllDevices(new("allow", [..all, state.Overview(admin).Devices.Single(d => d.Address == later.Address).Id]),
            DevicePeer.Server, network, admin);
        Check(state.Redeem(pending.Code, "board", root.Authority, extra, null) == null &&
            state.Access(grantA.Cookie, "pulse", root.Authority, a) == null, "Re-approval revived an old ticket or grant");
        Console.WriteLine("PASS: atomic bulk changes, saved and discovered devices, stale list rejection, no automatic approval of future devices.");
    }

    private static void CheckWebsiteUpgrade(string directory)
    {
        const string local = "127.0.0.1";
        var options = new Hosting { DataDirectory = Directory.CreateDirectory(directory).FullName, TestSitesDirectory = null };
        using var db = new Database(options);
        DeskState Start() => new(db, options, new EphemeralDataProtectionProvider());
        var state = Start();
        var installed = state.Overview(local).Sites.Single();
        if (installed is not { Name: "Test site", Enabled: true, Url: TestSite.Url, TestLoginCode: null } ||
            Start().Overview(local).Sites.Single().Id != installed.Id)
            throw new Exception("Install the offline diagnostic exactly once, with a signed-out account");
        state.EditSite(installed.Id, new("remove", null, null, null), local, true);
        if (Start().Overview(local).Sites.Length != 0 || db.Load<Site>("site").Count != 0)
            throw new Exception("Deleted test shortcut was reinstalled on restart");

        var now = DateTimeOffset.UtcNow;
        db.Write("site", "pulse", new Site("pulse", "Old monitor", "/", true, null), null);
        db.Write("site", "board", new Site("board", "Old board", "/", false, null), null);
        db.Write("machine", local, new Device("test", "Desk", local, now, "active", ["pulse"]),
            new Audit(now, "全部開啟存取", "1 台設備", local));
        db.Write("site", "s-kept", new Site("s-kept", "Existing", "https://example.test/", true, null),
            new Audit(now, "新增網站", "Existing", local));
        state = Start();
        var view = state.Overview(local);
        if (view.Sites is not [{ Id: "s-kept" }] || view.Devices.Single().Sites is not [] ||
            state.Client(DevicePeer.Server)?.Sites.Length != 0 ||
            state.Issue(DevicePeer.Server, "pulse", new Uri("http://localhost:5180"), null) != null ||
            view.History is not [{ Action: "Website added", Subject: "Existing" }, { Subject: "1 device" },
                { Action: "Website removed", Subject: "Test site" }])
            throw new Exception("Upgrade exposed retired websites, widened permissions or lost activity");
        state.EditDevice("test", new("edit", "Desk", ["s-kept"], AccessVersion: view.Devices.Single().AccessVersion), local);
        if (Start().Client(DevicePeer.Server)?.Sites is not [{ Name: "Existing" }])
            throw new Exception("Saved website assignment was lost after restart");
        Console.WriteLine("PASS: one-time offline test shortcut, durable removal, retired demos, preserved access and English activity.");

        // Upgrade a cookie-based test shortcut in place. Its two approved
        // devices share the test account, not their independent gateway grants.
        const string id = "s-login";
        db.Write("site", id, new { Id = id, Name = "Existing test", Url = TestSite.Url, Enabled = true, Adapter = "proxy" }, null);
        db.Write("site", "s-default", new Site("s-default", "Login test", TestSite.Url, true, null, TestLoginCode: "ABCD-1234"), null);
        db.Write("settings", "testSiteInstalled", null, null); // Simulate a pre-upgrade database.
        var peers = new[] { new DevicePeer("192.0.2.10"), new DevicePeer("192.0.2.11") };
        foreach (var peer in peers)
            db.Write("machine", peer.Address, new Device(peer.Address, "Client", peer.Address, now, "active", [id]), null);
        state = Start();
        var root = new Uri("https://desk.test");
        var newPeer = new DevicePeer("192.0.2.20", "020000000020");
        state.EditDevice("new", new("edit", "First use", []), local, newPeer);
        var rule = state.Overview(local).Devices.Single(d => d.Address == newPeer.Address);
        state.EditDevice(rule.Id, new("allow"), local);
        if (state.Issue(newPeer, id, root, null) != null) throw new Exception("First test ignored shortcut assignments");
        state.EditDevice(rule.Id, new("edit", Sites: [id], AccessVersion: rule.AccessVersion), local);
        state.EditDevice(rule.Id, new("deny"), local);
        if (state.Issue(newPeer, id, root, null) != null) throw new Exception("Blocked device initialized by test");
        state.EditDevice(rule.Id, new("allow"), local);
        if (state.Issue(newPeer with { Mac = null }, id, root, null) != null ||
            state.Issue(newPeer with { Mac = "020000000021" }, id, root, null) != null ||
            state.Issue(newPeer, "web", root, "https://example.test/") != null ||
            state.Overview(local).Devices.Single(d => d.Id == rule.Id).Created != null)
            throw new Exception("Invalid launch initialized a pre-approval");
        var first = state.Issue(newPeer, id, root, null);
        if (first == null || state.Redeem(first.Value.Code, id, root.Authority, newPeer, null) == null ||
            Start().Overview(local).Devices.Single(d => d.Id == rule.Id) is not { Created: not null, SeenAt: not null })
            throw new Exception("First authorized Open test did not register and launch in one step");
        Console.WriteLine("PASS: first-use test launch and stale device edit protection across restarts.");
        var grants = peers.Select(peer =>
        {
            var ticket = state.Issue(peer, id, root, null)!.Value;
            return state.Redeem(ticket.Code, id, root.Authority, peer, null)!.Value.Cookie;
        }).ToArray();
        Site? Current(int i) => state.Access(grants[i], id, root.Authority, peers[i])?.Site;
        if (state.Overview(local).Sites.Count(s => s.Url == TestSite.Url) != 2 ||
            Current(0) is not { Handler: TestSite.AdapterName, Name: "Existing test", TestLoginCode: null } ||
            state.Overview(local).Sites.Single(s => s.Id == "s-default") is not { Name: "Test site", TestLoginCode: "ABCD-1234" })
            throw new Exception("Test site upgrade changed a custom label, missed the default label or lost the login");
        state.EditSite(id, new("test-login", null, null, null), local, true);
        if (Current(0)?.TestLoginCode is not { } code || Current(1)?.TestLoginCode != code ||
            state.Issue(DevicePeer.Server, id, root, null) != null || state.Access(grants[0], id, root.Authority, peers[1]) != null)
            throw new Exception("The shared test login did not respect device permissions");
        state.EditSite(id, new("test-logout", null, null, null), local, true);
        if (Current(0) is not { TestLoginCode: null } || Current(1) is not { TestLoginCode: null })
            throw new Exception("Sign-out should clear the login without disconnecting either test page");
        Console.WriteLine("PASS: existing login test upgraded, two device identities synchronized and grants stayed isolated.");
    }
}
