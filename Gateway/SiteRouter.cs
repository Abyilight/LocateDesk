using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http.Features;

namespace LocateDesk;

public static class SiteRouter
{
    private static string GrantPurpose(Uri site) => Hosting.IsIpPortal(site) ? $"grant-{site.Port}" : "grant";

    internal static string? Redeem(HttpContext c, DeskState state, DevicePeer peer, Uri site, string id, string code)
    {
        var purpose = GrantPurpose(site);
        var current = c.Request.Cookies[Portal.CookieName(c, purpose)];
        if (state.Redeem(code, id, Portal.Origin(c).Authority, peer, current) is not { } grant) return null;
        Portal.Cookie(c, purpose, grant.Cookie, TimeSpan.FromHours(24));
        c.Response.Headers.CacheControl = "no-store";
        return site.GetLeftPart(UriPartial.Authority) + grant.Start;
    }

    // End the tightly restricted form submission before following a change
    // of host or port. Never place an admission secret in the destination URL.
    internal static IResult ContinueWeb(HttpContext c, string start)
    {
        var nonce = DeskState.RandomId(16);
        Portal.SecurityHeaders(c);
        c.Response.Headers["Content-Security-Policy"] =
            $"default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; script-src 'nonce-{nonce}'";
        c.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content($"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="color-scheme" content="dark light">
            <title>Opening website · LocateDesk</title><p>Connecting through the server…</p>
            <a id="next" href="{HtmlEncoder.Default.Encode(start)}">Continue to website</a>
            <a href="{HtmlEncoder.Default.Encode(Portal.Origin(c).AbsoluteUri)}">Back to LocateDesk</a>
            <script nonce="{nonce}">location.replace(document.getElementById("next").href)</script></html>
            """, "text/html; charset=utf-8");
    }

    // A redirect to the www (or bare) hostname still needs its own uncredentialed
    // site, cookie jar and grant. IP-mode cookies are shared across ports, so we
    // can set the destination port's HttpOnly grant before redirecting the browser.
    internal static async Task<bool> RedirectWeb(HttpContext c, DeskState state, Uri destination)
    {
        var root = Portal.Origin(c);
        var peer = Portal.Peer(c);
        if (!Hosting.IsIpPortal(root) || state.Issue(peer, "web", root, destination.AbsoluteUri) is not { } ticket)
            return false;
        var site = await c.RequestServices.GetRequiredService<LanListeners>()
            .OpenSite(ticket.SiteId, c.RequestAborted);
        c.Response.Clear();
        if (Redeem(c, state, peer, site, ticket.SiteId, ticket.Code) is not { } start) return false;
        c.Response.Headers["Referrer-Policy"] = "no-referrer";
        c.Response.Redirect(start);
        return true;
    }

    internal static async Task Run(HttpContext c, Uri root, DeskState state,
        IReadOnlyDictionary<string,ISiteAdapter> handlers, LanListeners.SiteEndpoint? portSite)
    {
        var r = c.Request;
        string id;
        Uri local;
        if (Hosting.IsIpPortal(root))
        {
            if (portSite == null) { c.Response.StatusCode = 400; return; }
            (id, local) = portSite;
        }
        else
        {
            var host = r.Host.Host;
            var dot = host.IndexOf('.');
            id = dot < 0 ? "" : host[..dot].ToLowerInvariant();
            if (!Hosting.ValidSiteId(id)) { c.Response.StatusCode = 400; return; }
            local = Hosting.SiteUri(root, id, c.Connection.LocalPort);
        }
        if (!Hosting.SameHost(c, local)) { c.Response.StatusCode = 400; return; }
        var origin = r.Headers.Origin;
        var peer = Portal.Peer(c);
        var entering = r.Path == "/.locatedesk/enter";
        if (entering)
        {
            if (HttpMethods.IsPost(r.Method) && origin == root.GetLeftPart(UriPartial.Authority) &&
                r.HasFormContentType && r.ContentLength is > 0 and < 512)
            {
                var form = await r.ReadFormAsync(c.RequestAborted);
                if (Redeem(c, state, peer, local, id, form["ticket"].ToString()) is { } start)
                {
                    if (id.StartsWith("web-", StringComparison.Ordinal) &&
                        r.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                    {
                        await ContinueWeb(c, start).ExecuteAsync(c);
                        return;
                    }
                    c.Response.StatusCode = 303;
                    c.Response.Headers.Location = start;
                    return;
                }
            }
        }

        // An invalid or expired handoff must never fall through to the upstream.
        var cookie = r.Cookies[Portal.CookieName(c, GrantPurpose(local))];
        var access = entering ? null : state.Access(cookie, id, root.Authority, peer);
        if (access == null)
        {
            Portal.SecurityHeaders(c);
            c.Response.StatusCode = 403;
            if (r.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                c.Response.ContentType = "text/html; charset=utf-8";
                await c.Response.WriteAsync($"""
                    <!doctype html><html lang="en"><meta charset="utf-8"><meta name="color-scheme" content="dark light"><title>LocateDesk</title>
                    <p>You do not have access to this site or your session has expired.</p>
                    <a href="{HtmlEncoder.Default.Encode(root.AbsoluteUri)}" rel="noreferrer">Back to LocateDesk</a></html>
                    """);
            }
            return;
        }
        var socket = r.Headers.ContainsKey("Upgrade") || c.Features.Get<IHttpExtendedConnectFeature>()?.IsExtendedConnect == true;
        var read = HttpMethods.IsGet(r.Method) || HttpMethods.IsHead(r.Method);
        if ((socket || !read || origin.Count > 0) && origin != local.GetLeftPart(UriPartial.Authority)
            || r.Headers["Sec-Fetch-Dest"] == "serviceworker" || r.Headers.ContainsKey("Service-Worker")
            || (r.Headers["Sec-Fetch-Site"].ToString() is "same-site" or "cross-site" && r.Headers["Sec-Fetch-Mode"] != "navigate")
            || (HttpMethods.IsConnect(r.Method) && !socket) || HttpMethods.IsTrace(r.Method))
        {
            c.Response.StatusCode = 403;
            return;
        }
        if (!handlers.TryGetValue(access.Site.Handler, out var handler))
        {
            c.Response.StatusCode = 503;
            return;
        }
        using var stream = socket || r.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? state.Track(peer, access.Device) : null;
        await handler.Serve(c, access, local);
    }
}
