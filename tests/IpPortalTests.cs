using System.Net;
using System.Net.Sockets;
using LocateDesk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

internal static class IpPortalTests
{
    // Simulate Windows port reservations and a competing bind without opening sockets.
    private sealed class FakeTransport(Func<int, Task> bind) : IConnectionListenerFactory
    {
        public async ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken stop = default)
        {
            await bind(((IPEndPoint)endpoint).Port);
            return new Listener(endpoint);
        }

        private sealed class Listener(EndPoint endpoint) : IConnectionListener
        {
            public EndPoint EndPoint => endpoint;
            public ValueTask<ConnectionContext?> AcceptAsync(CancellationToken stop = default) => default;
            public ValueTask UnbindAsync(CancellationToken stop = default) => default;
            public ValueTask DisposeAsync() => default;
        }
    }

    public static async Task CheckRedirects()
    {
        var local = new Uri("http://192.168.39.190:21000/");
        var bare = new Uri("https://example.test/");
        var www = new Uri("https://www.example.test/path?q=a%20b#test");
        async Task<SiteTransformer> Redirect(Uri from, Uri to, bool free = true, string method = "GET", string? dest = null,
            string? cache = null, bool cookie = false)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = method;
            ctx.Request.Headers.Accept = "text/html,application/xhtml+xml";
            if (dest != null) ctx.Request.Headers["Sec-Fetch-Dest"] = dest;
            var transform = new SiteTransformer(from, local, null, free, new CookieContainer());
            using var request = new HttpRequestMessage(new HttpMethod(method), from);
            using var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently) { RequestMessage = request };
            response.Headers.Location = to;
            if (cache != null) response.Headers.Add("Cache-Control", cache);
            if (cookie) response.Headers.Add("Set-Cookie", "session=private; Path=/");
            var forward = await transform.TransformResponseAsync(ctx, response, CancellationToken.None);
            if (forward || ctx.Response.Headers.ContainsKey("Location"))
                throw new Exception("Upstream redirect escaped site handling");
            return transform;
        }

        // Plain HTTP LAN browsers do not send Sec-Fetch-* headers.
        if ((await Redirect(bare, www)).WebRedirect?.AbsoluteUri != www.AbsoluteUri ||
            (await Redirect(www, bare)).WebRedirect != bare ||
            !(await Redirect(bare, www, free: false)).BlockedRedirect ||
            !(await Redirect(bare, www, method: "POST")).BlockedRedirect ||
            !(await Redirect(bare, www, dest: "image")).BlockedRedirect)
            throw new Exception("Only an ordinary browser navigation may switch web origins");
        Console.WriteLine("PASS: HTTP LAN www redirects without Fetch Metadata and managed site isolation.");
        const string allowed = "public, max-age=900";
        var home = new Uri("https://www.example.test/");
        if ((await Redirect(bare, home, cache: allowed)).HomeRedirectTtl != TimeSpan.FromMinutes(5) ||
            (await Redirect(bare, home)).HomeRedirectTtl != null ||
            (await Redirect(bare, www, cache: allowed)).HomeRedirectTtl != null ||
            (await Redirect(bare, home, cache: "private, max-age=900")).HomeRedirectTtl != null ||
            (await Redirect(bare, home, cache: allowed, cookie: true)).HomeRedirectTtl != null)
            throw new Exception("Only public canonical home redirects may be reused");
    }

    public static async Task Run(string directory)
    {
        foreach (var (origin, port) in new[] { ("", 0), ("", 65536), ("https://desk.test/", 8000) })
        {
            var invalid = new Hosting { DataDirectory = directory, LanOrigin = origin };
            try
            {
                invalid.Configure(WebApplication.CreateBuilder(), port);
                throw new Exception("Invalid quick start port or HTTPS downgrade accepted");
            }
            catch (InvalidOperationException e) when (e.Message.StartsWith("Invalid LAN port") ||
                e.Message.StartsWith("Quick start cannot replace")) { }
        }

        const string server = "192.168.39.190", remote = "192.168.39.191";
        var config = new Hosting
        {
            DataDirectory = directory, LocalPort = 5180, EnableDiscovery = false, TestSitesDirectory = null,
            LanOrigin = $"http://{server}:5180/", LanNetworks = "192.168.39.0/24"
        };
        // Exercise the same port on two interfaces without binding the real network.
        config.Configure(WebApplication.CreateBuilder());
        var root = config.Lan!;
        Uri? Endpoint(string from, string to, int port = 5180)
        {
            var c = new DefaultHttpContext();
            c.Connection.LocalIpAddress = IPAddress.Parse(to);
            c.Connection.LocalPort = port;
            c.Connection.RemoteIpAddress = IPAddress.Parse(from);
            c.Request.Headers["X-Forwarded-For"] = remote;
            c.Request.Host = new HostString("localhost", 5180);
            return config.Endpoint(c);
        }
        const string loopback = "127.0.0.1";
        if (Endpoint(remote, server) != root || Endpoint("::ffff:" + remote, server) != root ||
            Endpoint(loopback, loopback) != config.Local || Endpoint(remote, loopback) != null ||
            Endpoint("192.168.40.1", server) != null || Endpoint("192.168.40.1", server, config.LanSitePortStart) != null ||
            Endpoint(remote, "192.168.39.189") != null || Endpoint(remote, server, 5181) != null)
            throw new Exception("LAN socket, local interface or CIDR isolation failed");

        using var db = new Database(config);
        DeskState Start() => new(db, config, new EphemeralDataProtectionProvider());
        var state = Start();
        var peer = new DevicePeer(remote);
        state.Client(peer, true, root);
        state.EditDevice(state.Overview(loopback).Devices.Single().Id, new("allow"), loopback);
        const string site = "https://example.test/book";
        var a = state.Issue(peer, "web", root, site)!.Value;
        var b = state.Issue(peer, "web", root, "https://second.test/")!.Value;
        var again = state.Issue(peer, "web", root, site)!.Value;
        int first = config.LanSitePortStart;
        var attempts = new List<int>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport(port =>
        {
            attempts.Add(port);
            if (port == first) throw new SocketException((int)SocketError.AccessDenied);
            if (port == first + 1) throw new SocketException((int)SocketError.AddressAlreadyInUse);
            return ready.Task;
        });
        Uri originA, originB;
        await using (var listeners = new LanListeners(root, state, transport))
        {
            var opening = listeners.OpenSite(a.SiteId, default);
            var same = listeners.OpenSite(again.SiteId, default);
            var otherSite = listeners.OpenSite(b.SiteId, default);
            if (db.Load<int>("lan-port").Count != 0 || listeners.SiteAt(first + 2) != null)
                throw new Exception("Site port published before binding");
            ready.SetResult();
            originA = await opening;
            originB = await otherSite;
            if (originA != await same || originA.Port != first + 2 || originB.Port != first + 3 ||
                !attempts.SequenceEqual([first, first + 1, first + 2, first, first + 1, first + 3]) ||
                listeners.SiteAt(originA.Port)?.Id != a.SiteId || listeners.SiteAt(originB.Port)?.Id != b.SiteId)
                throw new Exception("Failed bind or simultaneous first use changed site origins");
        }
        var grant = state.Redeem(a.Code, a.SiteId, root.Authority, peer, null)!.Value;
        var cookies = state.Access(grant.Cookie, a.SiteId, root.Authority, peer)!.UpstreamCookies!;
        cookies.SetCookies(new Uri(site), "pref=1; Path=/");
        var other = state.Redeem(b.Code, b.SiteId, root.Authority, peer, grant.Cookie)!.Value;
        var fresh = state.Redeem(again.Code, a.SiteId, root.Authority, peer, null)!.Value;
        if (originA == originB || originA.Port == root.Port || originA.Host != server ||
            Endpoint(remote, server, originA.Port) != root ||
            state.Access(grant.Cookie, b.SiteId, root.Authority, peer) != null ||
            state.Access(other.Cookie, b.SiteId, root.Authority, peer)!.UpstreamCookies?.Count != 0 ||
            state.Access(fresh.Cookie, a.SiteId, root.Authority, peer)!.UpstreamCookies?.Count != 0)
            throw new Exception("IP site or browser cookies were not isolated");
        state = Start();
        attempts.Clear();
        await using (var blocked = new LanListeners(root, state, new FakeTransport(port =>
        {
            attempts.Add(port);
            throw new SocketException((int)SocketError.AccessDenied);
        })))
        {
            try
            {
                await blocked.OpenSite(a.SiteId, default);
                throw new Exception("Saved site silently moved to a different port");
            }
            catch (DeskError e) when (e.Status == 503) { }
            if (!attempts.SequenceEqual([originA.Port]) || db.Load<int>("lan-port")[a.SiteId] != originA.Port)
                throw new Exception("Saved site port reservation was lost");
            try
            {
                await blocked.OpenSite("unavailable", default);
                throw new Exception("Opened a site without a free port");
            }
            catch (DeskError e) when (e.Status == 503) { }
            if (db.Load<int>("lan-port").Count != 2) throw new Exception("Failed binds consumed site ports");
        }
        await using var restored = new LanListeners(root, state, new FakeTransport(_ => Task.CompletedTask));
        var next = state.Issue(peer, "web", root, "https://new.test/")!.Value;
        var nextOrigin = await restored.OpenSite(next.SiteId, default);
        if (await restored.OpenSite(state.Issue(peer, "web", root, site)!.Value.SiteId, default) != originA ||
            nextOrigin.Port != first ||
            state.Access(grant.Cookie, a.SiteId, root.Authority, peer) != null)
            throw new Exception("IP origin was reassigned or admission survived restart");

        var pending = state.Issue(peer, "web", root, "https://pending.test/")!.Value;
        using var stop = new CancellationTokenSource();
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cancelling = new LanListeners(root, state, new FakeTransport(_ => delayed.Task));
        var binding = cancelling.OpenSite(pending.SiteId, stop.Token);
        state.EditDevice(state.Overview(loopback).Devices.Single().Id, new("deny"), loopback);
        stop.Cancel();
        delayed.SetResult();
        try
        {
            await binding;
            throw new Exception("Cancelled listener was published");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (db.Load<int>("lan-port").ContainsKey(pending.SiteId) ||
            state.Redeem(pending.Code, pending.SiteId, root.Authority, peer, null) != null)
            throw new Exception("Cancelled opening persisted or survived device revocation");
        Console.WriteLine("PASS: IP portal, subnet, bind retries, concurrent site origins, durable reservations and isolated cookies.");
    }

    // Called only by the opt-in LAN test. No sockets are bound by this configuration check.
    public static void CheckQuickStart(string directory, string server, string remote)
    {
        var config = new Hosting { DataDirectory = directory, LanAddress = server, LanOrigin = $"http://{server}:5180/" };
        config.Configure(WebApplication.CreateBuilder(), 8000);
        var c = new DefaultHttpContext();
        c.Connection.LocalIpAddress = IPAddress.Parse(server);
        c.Connection.LocalPort = 8000;
        c.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (config.Endpoint(c)?.AbsoluteUri != $"http://{server}:8000/" || config.Local.Port != 5180)
            throw new Exception("Quick start failed to separate the user port from local management");
        c.Connection.RemoteIpAddress = IPAddress.Parse(server.StartsWith("10.") ? "192.168.1.33" : "10.0.0.33");
        if (config.Endpoint(c) != null) throw new Exception("Quick start admitted a client on another private subnet");
        Console.WriteLine("PASS: quick start kept the configured interface, local admin port and on-link scope.");
    }
}
