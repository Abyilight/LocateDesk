using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http.Features;

namespace LocateDesk;

/// <summary>Portal state for the requesting device only.</summary>
public sealed record ClientView(ClientDevice? Device, bool Setup, bool Local);

/// <summary>Initial setup and login state, with details only for a signed-in administrator.</summary>
public sealed record AdminView(bool Setup, bool Local, Dashboard? Dashboard);

public static class Portal
{
    public static string Address(HttpContext c)
    {
        var ip = c.Connection.RemoteIpAddress;
        return ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4().ToString() : ip?.ToString() ?? "-";
    }
    internal static Uri Origin(HttpContext c) => (Uri)c.Items["portal"]!;
    private static bool Local(HttpContext c) => Origin(c).Host == "localhost";
    public static string CookieName(HttpContext c, string purpose) => (c.Request.IsHttps ? "__Host-" : "") + "ld-" + purpose;
    public static void Cookie(HttpContext c, string purpose, string value, TimeSpan age) =>
        c.Response.Cookies.Append(CookieName(c, purpose), value, new CookieOptions
        {
            Path = "/", HttpOnly = true, Secure = c.Request.IsHttps, MaxAge = age,
            SameSite = purpose == "admin" ? SameSiteMode.Strict : SameSiteMode.Lax, IsEssential = true
        });
    private static string? Admin(HttpContext c) =>
        Hosting.IsIpPortal(Origin(c)) ? null : c.Request.Cookies[CookieName(c, "admin")];
    public static DevicePeer Peer(HttpContext c) => c.RequestServices.GetRequiredService<GatewayInventory>().Connection(c);

    public static void SecurityHeaders(HttpContext c)
    {
        var h = c.Response.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "strict-origin";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        h["Content-Security-Policy"] = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";
        h.CacheControl = "no-store";
    }

    public static bool ValidApi(HttpContext c, Uri endpoint)
    {
        var r = c.Request;
        if (r.Headers["Sec-Fetch-Site"] is { Count: > 0 } site && site != "same-origin") return false;
        if (r.Headers.Origin.Count != 0 && r.Headers.Origin != endpoint.GetLeftPart(UriPartial.Authority)) return false;
        if (HttpMethods.IsGet(r.Method)) return true;
        if (c.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = r.Path == "/api/admin/devices/all" || r.Path.StartsWithSegments("/api/admin/sites")
                ? 32768 : 16384;
        return r.Headers["X-Desk"] == "1" && r.HasJsonContentType() &&
            r.Headers.Origin == endpoint.GetLeftPart(UriPartial.Authority);
    }

    internal static string AssetVersion(string root, params ReadOnlySpan<string> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files) hash.AppendData(File.ReadAllBytes(Path.Combine(root, file)));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    public static void MapPortal(this WebApplication app)
    {
        // A tab may keep running the previous bundle through a server restart, even with no-store.
        var rootPath = app.Environment.WebRootPath;
        var version = AssetVersion(rootPath, "index.html", "assets/app.js", "assets/display-worker.js", "assets/app.css", "events.js");
        var page = File.ReadAllText(Path.Combine(rootPath, "index.html"))
            .Replace("/assets/app.js", "/assets/app.js?v=" + version)
            .Replace("/assets/app.css", "/assets/app.css?v=" + version);
        app.Use(async (c, next) =>
        {
            if (c.Request.Path.StartsWithSegments("/api")) c.Response.Headers["X-Desk-UI"] = version;
            // Only the current, content-versioned portal files may be reused.
            // Keep documents, API data and unversioned requests out of the cache.
            else if (c.Request.Path.Value is "/assets/app.js" or "/assets/display-worker.js" or "/assets/app.css" or "/events.js" &&
                     c.Request.Query["v"] == version)
                c.Response.OnStarting(static state =>
                {
                    var response = (HttpResponse)state;
                    if (response.StatusCode == StatusCodes.Status200OK)
                        response.Headers.CacheControl = "private, max-age=31536000, immutable";
                    return Task.CompletedTask;
                }, c.Response);
            await next(c);
        });
        app.MapGet("/", () => Results.Content(page, "text/html; charset=utf-8"));
        app.MapGet("/admin", () => Results.Content(page, "text/html; charset=utf-8"));
        app.MapGet("/api/admin", (HttpContext c, DeskState state) =>
            TypedResults.Ok(new AdminView(state.NeedsSetup, Local(c),
                state.IsAdmin(Admin(c)) ? state.Overview(Peer(c).Address) : null)))
            .WithName("GetAdminView").WithSummary("Get the admin dashboard and device connection status");
        app.MapPost("/api/login", (HttpContext c, DeskState state, Login body) =>
        {
            var key = state.Login(body, Local(c), Address(c));
            Cookie(c, "admin", key, TimeSpan.FromHours(8));
            return Results.NoContent();
        }).RequireRateLimiting("login");

        var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (args, next) =>
        {
            var ctx = args.HttpContext;
            if (!ctx.RequestServices.GetRequiredService<DeskState>().IsAdmin(Admin(ctx)))
                return Results.Json(new { error = "Sign in to the admin console again." }, statusCode: 401);
            return await next(args);
        });
        admin.MapPost("/logout", (HttpContext c, DeskState state) =>
        {
            state.Logout(Admin(c));
            Cookie(c, "admin", "", TimeSpan.Zero);
            return Results.NoContent();
        });
        admin.MapPost("/password", (HttpContext c, DeskState state, UpdatePasswordRequest body) =>
        {
            var key = state.UpdatePassword(Admin(c), body, Address(c));
            Cookie(c, "admin", key, TimeSpan.FromHours(8));
            return TypedResults.NoContent();
        }).RequireRateLimiting("login").WithName("UpdateAdminPassword").WithSummary("Change the admin password and sign out other admin sessions");
        admin.MapGet("/network", async (GatewayInventory inventory, bool? refresh, CancellationToken stop) =>
            TypedResults.Ok(await inventory.Read(refresh == true, stop)))
            .WithName("GetNetwork").WithSummary("Get the LAN gateway and device list");
        admin.MapPost("/devices/all", async (UpdateAllDevicesRequest body, HttpContext c, DeskState state,
            GatewayInventory inventory, CancellationToken stop) =>
        {
            // Closing all access must not wait for discovery or create rules for unknown devices.
            var network = body.Action == "allow" ? await inventory.Read(false, stop) : null;
            state.EditAllDevices(body, Peer(c), network, Address(c));
            return TypedResults.NoContent();
        }).WithName("UpdateAllDevices").WithSummary("Allow or block access for all listed devices");
        admin.MapPost("/devices/{id}", async (string id, DeviceChange body, HttpContext c, DeskState state,
            GatewayInventory inventory, CancellationToken stop) =>
        {
            var listed = id == "new" ? await inventory.ListedPeer(body.Address, Peer(c), stop) : null;
            state.EditDevice(id, body, Address(c), listed);
            return TypedResults.NoContent();
        }).WithName("ManageDevice").WithSummary("Preapprove a LAN device, change its access or update settings")
            .Produces(204).Produces(400).Produces(401).Produces(404).Produces(409);
        admin.MapPost("/sites/{id}", (string id, SiteChange body, HttpContext c, DeskState state) =>
        {
            state.EditSite(id, body, Address(c), Local(c));
            return TypedResults.NoContent();
        }).WithName("ManageWebsite").WithSummary("Manage a shortcut, restrict its devices or end its shared session")
            .Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        admin.MapGet("/sites/{id}/preview", (string id, HttpContext c, BrowserAdapter browser, CancellationToken stop) =>
            browser.Preview(c, id, Admin(c), Local(c), stop))
            .WithName("PreviewSharedWebsite")
            .WithSummary("Open an isolated server-local sign-in preview over WebSocket")
            .Produces(101).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(429);

        static async Task<ClientView> View(HttpContext c, DeskState state, bool join = false)
        {
            var root = Origin(c);
            var device = state.Client(Peer(c), join, root);
            // The test-only fixtures advertise the gateway URL instead of an
            // external website. Do not expose an unbound, tentative address.
            if (device != null && Hosting.IsIpPortal(root))
                for (int i = 0; i < device.Sites.Length; i++)
                {
                    if (device.Sites[i] is not { Demo: true } demo) continue;
                    var url = await c.RequestServices.GetRequiredService<LanListeners>().OpenSite(demo.Id, c.RequestAborted);
                    device.Sites[i] = demo with { Url = url.AbsoluteUri };
                }
            return new(device, state.NeedsSetup, Local(c));
        }

        app.MapGet("/api/client", async (HttpContext c, DeskState state) => TypedResults.Ok(await View(c, state)))
            .WithName("GetClientView").WithSummary("Get this device’s website access status");
        app.MapPost("/api/join", async (HttpContext c, DeskState state) => TypedResults.Ok(await View(c, state, join: true)))
            .RequireRateLimiting("enroll").WithName("ConnectDevice").WithSummary("Add the connecting device to the device list");
        app.MapGet("/api/events", async (HttpContext c, DeskState state) =>
        {
            // No device data is broadcast. A version signal triggers an authorized re-read.
            var isAdmin = c.Request.Query["admin"] == "1";
            using var connection = isAdmin ? null : state.Track(Peer(c));
            if (isAdmin ? !state.IsAdmin(Admin(c)) : connection == null)
            {
                c.Response.StatusCode = 401;
                return;
            }
            var stop = c.RequestAborted;
            c.Response.ContentType = "text/event-stream";
            c.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            while (!stop.IsCancellationRequested)
            {
                var changed = state.Changes(isAdmin);
                await c.Response.WriteAsync("data: refresh\n\n", stop);
                await c.Response.Body.FlushAsync(stop);
                try { await changed.WaitAsync(TimeSpan.FromSeconds(20), stop); }
                catch (TimeoutException) { }
            }
        });
        app.MapMethods("/launch/{id}", ["GET", "POST"], async (string id, HttpContext c, DeskState state) =>
        {
            var root = Origin(c);
            if (c.Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site" ||
                (Hosting.IsIpPortal(root) && !HttpMethods.IsPost(c.Request.Method)))
                return Results.Redirect("/");
            string? requested = null;
            if (HttpMethods.IsPost(c.Request.Method))
            {
                // Keep the typed URL (including any query string) out of gateway request URLs.
                if (c.Request.Headers.Origin != root.GetLeftPart(UriPartial.Authority) || !c.Request.HasFormContentType ||
                    c.Request.ContentLength is not (> 0 and <= 16384))
                    return Results.StatusCode(403);
                var form = await c.Request.ReadFormAsync(c.RequestAborted);
                requested = form["address"].ToString();
                // Avoid leaving the gateway on a YouTube share link or a known home page redirect.
                if (id == "web" && Hosting.IsIpPortal(root))
                    requested = requested == "https://tiktok.com/" ? "https://www.tiktok.com/" : YouTubeDelivery.Canonical(requested);
            }
            var peer = Peer(c);
            if (state.Issue(peer, id, root, requested) is not { } ticket)
                return Results.Redirect("/");
            Uri site;
            if (Hosting.IsIpPortal(root))
            {
                site = await c.RequestServices.GetRequiredService<LanListeners>().OpenSite(ticket.SiteId, c.RequestAborted);
                // IP cookies span ports. Both typed URLs and assigned shortcuts
                // can redeem on the authorized browser POST, without a second
                // navigation and ticket POST. Keep the form protocol for API clients.
                if (c.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    var start = SiteRouter.Redeem(c, state, peer, site, ticket.SiteId, ticket.Code);
                    return start == null ? Results.Redirect("/") : SiteRouter.ContinueWeb(c, start);
                }
            }
            else site = Hosting.SiteUri(root, ticket.SiteId, root.Port);
            var origin = site.GetLeftPart(UriPartial.Authority);
            var nonce = DeskState.RandomId(16);
            c.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action {origin}; script-src 'nonce-{nonce}'";
            return Results.Content($"""
                <!doctype html><html lang="en"><meta charset="utf-8"><meta name="color-scheme" content="dark light"><title>LocateDesk</title>
                <p>Opening website…</p><a href="/">Back to LocateDesk</a>
                <form action="{HtmlEncoder.Default.Encode(origin)}/.locatedesk/enter" method="post">
                <input type="hidden" name="ticket" value="{ticket.Code}"><noscript><button>Open website</button></noscript></form>
                <script nonce="{nonce}">document.forms[0].submit()</script></html>
                """, "text/html; charset=utf-8");
        }).RequireRateLimiting("launch");
    }
}
