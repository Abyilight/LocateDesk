using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Extensions;

namespace LocateDesk;

// Artemis ships an empty Inertia mount point and absolute Vite URLs. Its
// 'self' policy applies to the gateway origin, including HTTP Link preloads.
internal static class ArtemisSite
{
    internal static bool Matches(Uri upstream) =>
        upstream is { Scheme: "https", IdnHost: "artemis.ralota.com", IsDefaultPort: true, UserInfo: "" };

    private const string Asset = @"(?:https:)?//artemis\.ralota\.com(?::443)?/build/assets/";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Tag = new(
        """(<(?:script|link)\b[^<>]*?\s(?:src|href)\s*=\s*["'])""" + Asset, Options);
    private static readonly Regex Preload = new("<" + Asset, Options);
    private static readonly Regex Hint = new(
        """<(/build/assets/[a-z0-9_.-]+)>\s*;\s*rel\s*=\s*["']?(?:module)?preload\b""", Options);
    private static readonly Regex Theme = new(
        """<script\s+src=["'](/build/assets/theme-script-[a-z0-9_-]+\.js)["']""", Options);

    internal static IEnumerable<string> MapLinks(IEnumerable<string> links) =>
        links.Select(value => Preload.Replace(value, "</build/assets/"));

    internal static void WarmHints(IEnumerable<string> links, ArtemisDelivery delivery, string shortcut,
        CancellationToken revoked, bool includeFonts)
    {
        int remaining = 16;
        foreach (var link in links)
        {
            foreach (Match hint in Hint.Matches(link))
            {
                var file = hint.Groups[1].Value;
                if (includeFonts || file.EndsWith(".js", StringComparison.Ordinal) || file.EndsWith(".css", StringComparison.Ordinal))
                    delivery.Warm(shortcut, file, revoked);
                if (--remaining == 0) return;
            }
        }
    }

    internal static Task RewriteAsync(HttpResponseMessage response, CancellationToken stop,
        ArtemisDelivery? delivery = null, string? shortcut = null, CancellationToken revoked = default)
    {
        string[]? mapped = null;
        return HtmlRewrite.ApplyAsync(response, html =>
        {
            // Only edit the Vite tags, not URLs in the Inertia page props.
            var end = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            var head = Tag.Replace(end < 0 ? html : html[..end], "$1/build/assets/");
            if (mapped != null)
            {
                response.Headers.Remove("Link");
                // Otherwise the first parser-blocking script queues behind
                // the entire module graph on a six-connection HTTP/1.1 port.
                var theme = Theme.Match(head);
                var path = theme.Success ? theme.Groups[1].Value : null;
                if (path != null)
                {
                    var tag = "<" + path + ">";
                    if (!mapped.Any(link => link.Contains(tag, StringComparison.Ordinal)))
                        response.Headers.TryAddWithoutValidation("Link", tag + "; rel=preload; as=script");
                }
                response.Headers.TryAddWithoutValidation("Link", mapped);
                if (delivery != null && shortcut != null && path != null) delivery.Warm(shortcut, path, revoked);
            }
            return end < 0 ? head : string.Concat(head, html.AsSpan(end));
        }, stop, beforeRead: () =>
        {
            // Overlap anonymous module fetches with downloading the HTML.
            // Run only after the document has passed the rewrite checks.
            if (!response.Headers.TryGetValues("Link", out var links)) return;
            mapped = MapLinks(links).ToArray();
            if (delivery != null && shortcut != null)
                WarmHints(mapped, delivery, shortcut, revoked, includeFonts: false);
        });
    }

    // Inertia can request a hard navigation via a 409 instead of Location.
    // Keep same-origin application redirects inside the current device grant.
    internal static void MapLocation(IHeaderDictionary headers, Uri local)
    {
        if (headers["X-Inertia-Location"] is not [var value] || value == null ||
            !Uri.TryCreate(value, UriKind.Absolute, out var target) || !Matches(target)) return;
        headers["X-Inertia-Location"] = local.GetLeftPart(UriPartial.Authority) + target.PathAndQuery + target.Fragment;
    }

    private static bool Inertia(HttpRequest request) =>
        request.Headers["X-Inertia"] == "true" && request.Headers["X-Requested-With"] == "XMLHttpRequest";

    // Web Crypto isn't available on plain HTTP LAN addresses. Use Inertia's
    // hard-visit response for page changes instead of storing plaintext history.
    // The following normal navigation still requires the same grant.
    internal static bool TryFullVisit(HttpContext ctx, Uri local)
    {
        var request = ctx.Request;
        if (local.Scheme != "http" || !Hosting.IsIpPortal(local) || local.IsLoopback ||
            !HttpMethods.IsGet(request.Method) || !Inertia(request) ||
            request.Headers.ContainsKey("X-Inertia-Partial-Component") ||
            !request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)) return false;
        ctx.Response.StatusCode = StatusCodes.Status409Conflict;
        ctx.Response.Headers.CacheControl = "private, no-store";
        ctx.Response.Headers["X-Inertia-Location"] = local.GetLeftPart(UriPartial.Authority) + request.GetEncodedPathAndQuery();
        return true;
    }

    internal static bool FormRequest(HttpRequest request) =>
        request.Method is "POST" or "PUT" or "PATCH" or "DELETE" && Inertia(request);

    // On IP ports document.cookie cannot see the grant's site cookies. Mirror
    // Inertia's cookie-to-header step only on verified same-origin form requests.
    internal static void ForwardXsrf(HttpRequestMessage request, CookieContainer? jar)
    {
        if (jar == null || request.RequestUri is not { } target || !Matches(target) ||
            request.Headers.Contains("X-XSRF-TOKEN") || request.Headers.Contains("X-CSRF-TOKEN") ||
            jar.GetCookies(target)["XSRF-TOKEN"] is not { Secure: true, HttpOnly: false } cookie) return;
        var value = Uri.UnescapeDataString(cookie.Value);
        if (value.Length > 0 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/' or '=' or '-' or '_'))
            request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", value);
    }
}
