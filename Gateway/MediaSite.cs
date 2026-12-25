using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Forwarder;

namespace LocateDesk;

// Only freely typed, uncredentialed video sites on the literal-IP portal.
// Script URLs in markup, preload lists and bootstrap data must resolve identically.
internal sealed class MediaSite
{
    internal const string Prefix = "/.locatedesk/media";
    private static readonly MediaSite YouTube = new(), TikTok = new();
    private MediaSite() { }

    internal bool IsYouTube => this == YouTube;
    private static readonly string Loader = ReadLoader("MediaUrls.js");
    private static readonly string YouTubeHome = ReadLoader("YouTubeHome.js");
    private static readonly string LoaderHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Loader)));
    private static string ReadLoader(string name)
    {
        using var reader = new StreamReader(typeof(MediaSite).Assembly.GetManifestResourceStream("LocateDesk." + name)!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    internal static MediaSite? For(Site site, Uri local) =>
        site.OnDemand && !site.Shared && Hosting.IsIpPortal(local) ? site.Url switch
        {
            "https://www.youtube.com/" => YouTube,
            "https://www.tiktok.com/" => TikTok,
            _ => null
        } : null;

    private static readonly Regex ResourceUrl = new(
        """(["'(])(?:https:)?//([a-z0-9.-]+)/""", RegexOptions.NonBacktracking);
    private static readonly Regex TikTokFiles = new(
        @"^lf[0-9]+-(?:tiktok-web|cdn-tos|tiktok-common)\.tiktokcdn(?:-us|-eu)?\.com\z", RegexOptions.NonBacktracking);
    private static readonly Regex TikTokImages = new(
        @"^p[0-9]+-(?:common|sign|webcast)(?:-sign)?\.tiktokcdn(?:-us|-eu)?\.com\z", RegexOptions.NonBacktracking);
    private static readonly Regex TikTokVideo = new(
        @"^v[0-9]+-webapp-prime(?:\.(?:us|eu))?\.tiktok\.com\z", RegexOptions.NonBacktracking);
    internal enum Kind { None, Image, Static, Font, Video, YouTubeStream, YouTubeScript, YouTubeIcon, YouTubeProbe }
    private Kind Classify(string host, ReadOnlySpan<char> path)
    {
        if (this == YouTube)
        {
            if (host is "i.ytimg.com" or "i1.ytimg.com" or "i2.ytimg.com" or "i3.ytimg.com" or
                "i4.ytimg.com" or "yt3.ggpht.com" or "yt3.googleusercontent.com") return Kind.Image;
            if (host == "www.google.com" && YouTubeDelivery.IsPlayerScript(path)) return Kind.YouTubeScript;
            if (YouTubeDelivery.IsIcon(host, path)) return Kind.YouTubeIcon;
            if (path is "/generate_204" && YouTubeDelivery.VideoHost(host)) return Kind.YouTubeProbe;
            if ((path.StartsWith("/videoplayback?") || path.StartsWith("/initplayback?")) &&
                YouTubeDelivery.VideoHost(host)) return Kind.YouTubeStream;
        }
        else
        {
            if (path.StartsWith("/video/tos/") && TikTokVideo.IsMatch(host)) return Kind.Video;
            if (path.StartsWith("/tos-") && TikTokImages.IsMatch(host)) return Kind.Image;
            if ((path.StartsWith("/obj/tiktok-web-") || path.StartsWith("/obj/static-")) &&
                TikTokFiles.IsMatch(host)) return Kind.Static;
            if (host == "sf16-website-login.neutral.ttwstatic.com" &&
                path.StartsWith("/obj/tiktok_web_login_static/tiktok_fonts/")) return Kind.Font;
        }
        return Kind.None;
    }

    // Only site-issued guest state in this grant's upstream jar. YouTube's
    // rollout must stay stable across visits or the browser redownloads the
    // whole desktop build. It is never sent to the player CDN or /s/ files.
    internal bool GuestCookie(string name, string? domain) => this == YouTube
        ? domain is ".youtube.com" or "youtube.com" &&
          name is "YSC" or "VISITOR_INFO1_LIVE" or "VISITOR_PRIVACY_METADATA" or "__Secure-ROLLOUT_TOKEN"
        : name is "ttwid" or "tt_chain_token" && domain is ".tiktok.com" or "tiktok.com";

    internal MediaAsset? Asset(HttpRequest request, PathString resource, CookieContainer? jar)
    {
        if (request.Headers.ContainsKey("Transfer-Encoding") ||
            request.Headers.ContainsKey("Upgrade") ||
            (SiteTransformer.IsDocument(request) && request.Headers["Sec-Purpose"] != "prefetch") ||
            resource.Value is not { Length: > 2 } value) return null;
        var split = value.IndexOf('/', 1);
        if (split < 2) return null;
        var host = value[1..split];
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '.'))
            return null;
        var target = RequestUtilities.MakeDestinationAddress("https://" + host, new PathString(value[split..]), request.QueryString);
        if (target.Scheme != "https" || target.Authority != host || target.UserInfo.Length != 0 ||
            target.AbsolutePath.StartsWith("//", StringComparison.Ordinal)) return null;
        var kind = Classify(host, target.PathAndQuery);
        if (kind == Kind.YouTubeProbe && (!HttpMethods.IsGet(request.Method) || request.Headers.ContainsKey("Range"))) return null;
        // The YouTube player uses small binary POSTs for its UMP segment reads.
        if (HttpMethods.IsPost(request.Method))
        {
            if (kind != Kind.YouTubeStream || target.AbsolutePath != "/videoplayback" ||
                request.ContentLength is not (> 0 and <= 65536) ||
                request.ContentType is not (null or "application/octet-stream")) return null;
        }
        else if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) ||
                 request.ContentLength is > 0) return null;
        if (kind == Kind.None) return null;
        string? playback = null;
        if (this == TikTok && kind == Kind.Video && jar != null)
            playback = string.Join("; ", jar.GetCookies(target).Cast<Cookie>()
                .Where(c => GuestCookie(c.Name, c.Domain)).Select(c => $"{c.Name}={c.Value}"));
        return new MediaAsset(target, kind, playback);
    }

    // get_watch is the in-page navigation API. Without an exact same-origin
    // mapping the server rejects it and every video needs a full page load.
    internal bool YouTubeApi(PathString path) => this == YouTube &&
        path.StartsWithSegments("/youtubei/v1", out var api) &&
        api.Value is "/search" or "/guide" or "/browse" or "/next" or "/player" or "/get_watch" or "/navigation/resolve_url" or
            "/reel/reel_item_watch" or "/reel/reel_watch_sequence" or "/att/log" or "/log_event";

    internal bool AnonymousFiles(HttpRequest request) => this == YouTube &&
        (request.Path.StartsWithSegments("/s") || request.Path == "/feeds/videos.xml") &&
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && !SiteTransformer.IsDocument(request);

    internal PublicAssets.FileKind PublicFile(HttpRequest request) =>
        this != YouTube ? PublicAssets.FileKind.Generic :
        YouTubeDelivery.IsFeed(request) ? PublicAssets.FileKind.YouTubeFeed :
        YouTubeDelivery.IsBundle(request) ? PublicAssets.FileKind.YouTubeBundle : PublicAssets.FileKind.Generic;

    internal bool Document(HttpRequest request)
    {
        if (!SiteTransformer.IsDocument(request)) return false;
        var path = request.Path;
        if (path == "/" || path.Value?.StartsWith("/@", StringComparison.Ordinal) == true) return true;
        return this == YouTube
            ? path.Value is "/watch" or "/results" or "/playlist" ||
              path.StartsWithSegments("/shorts") || path.StartsWithSegments("/channel") || path.StartsWithSegments("/live")
            : path.StartsWithSegments("/explore") || path.StartsWithSegments("/foryou") ||
              path.StartsWithSegments("/search") || path.StartsWithSegments("/tag");
    }

    private string Rewrite(string html, HashSet<string> scripts) => ResourceUrl.Replace(html, match =>
    {
        var host = match.Groups[2].Value;
        var path = html.AsSpan(match.Index + match.Length - 1);
        if (this == YouTube && host == "www.youtube.com" && path.StartsWith("/s/"))
            return match.Groups[1].Value + "/";
        // The player script and icon rules validate the entire path, not the
        // rest of the document. Keep any query or extra suffix in the check.
        if (this == YouTube && host is "www.google.com" or "fonts.gstatic.com" or "www.gstatic.com")
        {
            var open = html[match.Index];
            var end = path.IndexOfAny("\"'()<> \t\r\n");
            if (end < 0 || path[end] != (open == '(' ? ')' : open)) return match.Value;
            path = path[..end];
        }
        var kind = Classify(host, path);
        if (kind == Kind.Static) scripts.Add(host);
        // Leave video URLs intact in player configuration. Map at fetch time only.
        return kind is not (Kind.None or Kind.Video or Kind.YouTubeStream) ? match.Groups[1].Value + Prefix + "/" + host + "/" : match.Value;
    });

    // IP listeners are HTTP. Upgrade-insecure-requests would send TLS to this plain
    // HTTP socket. Keep HTTPS mandatory off the listener with a second (intersected)
    // policy, and translate only the script paths covered by the original CDN rule.
    private static void MapPolicy(HttpResponseMessage response, Uri local, HashSet<string> scripts)
    {
        const string csp = "Content-Security-Policy";
        if (!response.Headers.TryGetValues(csp, out var policies)) return;
        var mapped = new List<string>();
        foreach (var policy in policies)
        {
            var directives = new List<string>();
            foreach (var part in policy.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Equals("upgrade-insecure-requests", StringComparison.OrdinalIgnoreCase)) continue;
                var directive = part;
                if (part.StartsWith("script-src ", StringComparison.OrdinalIgnoreCase))
                {
                    directive += " 'sha256-" + LoaderHash + "'";
                    var sources = part.Split(' ');
                    foreach (var host in scripts)
                        if (sources.Contains(host) || sources.Contains("*" + host[host.IndexOf('.')..]))
                            directive += " " + local.GetLeftPart(UriPartial.Authority) + Prefix + "/" + host + "/obj/";
                }
                directives.Add(directive);
            }
            mapped.Add(string.Join("; ", directives));
        }
        mapped.Add("default-src 'self' https: wss: data: blob: 'unsafe-inline' 'unsafe-eval'");
        response.Headers.Remove(csp);
        response.Headers.TryAddWithoutValidation(csp, mapped);
    }

    internal Task RewriteAsync(HttpResponseMessage response, Uri local, CancellationToken stop,
        YouTubeDelivery? delivery = null, CancellationToken revoked = default) =>
        HtmlRewrite.ApplyAsync(response, raw => RewriteDocument(raw, response, local, delivery, revoked), stop);

    private string RewriteDocument(string raw, HttpResponseMessage response, Uri local,
        YouTubeDelivery? delivery, CancellationToken revoked)
    {
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        if (this == YouTube && delivery != null && response.RequestMessage?.RequestUri?.AbsolutePath == "/watch" &&
            YouTubeDelivery.PlayerHost(raw) is { } host)
            delivery.Warm(host, revoked);
        var html = Rewrite(raw, scripts);
        var head = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        if (head >= 0 && response.Headers.TryGetValues("Content-Security-Policy", out var policies))
        {
            if (this == TikTok && scripts.Count > 0)
            {
                MapPolicy(response, local, scripts);
                html = html.Insert(head + 6, $"<script data-site=\"tiktok\">{Loader}</script>");
            }
            else if (this == YouTube)
            {
                var nonce = Regex.Match(string.Join(";", policies), @"'nonce-([a-zA-Z0-9_+/-]+=*)'");
                if (nonce.Success)
                {
                    var value = nonce.Groups[1].Value;
                    var emptyHome = response.RequestMessage?.RequestUri?.AbsolutePath == "/" && YouTubeDelivery.EmptyHome(raw);
                    var early = emptyHome ? " data-ld-empty" : "";
                    html = YouTubeDelivery.DeferFonts(html).Insert(head + 6, YouTubeDelivery.Preload(html, value) +
                        $"<script data-site=\"youtube\"{early} nonce=\"{value}\">{Loader}\n{YouTubeHome}</script>");
                }
            }
        }
        return html;
    }
}

// The path is bound to the authenticated site's CDN list, not an arbitrary
// URL or a new browsing origin. No credentials come from the browser.
internal sealed class MediaAsset(Uri target, MediaSite.Kind kind, string? playback) : HttpTransformer
{
    internal string Origin => target.GetLeftPart(UriPartial.Authority);
    internal bool YouTubeStream => kind == MediaSite.Kind.YouTubeStream;
    internal bool YouTubeIcon => kind == MediaSite.Kind.YouTubeIcon;
    internal bool PublicPoster { get; } = kind == MediaSite.Kind.Image && YouTubeDelivery.IsPoster(target);
    private static readonly Regex Versioned = new(@"\.[0-9a-f]{8,32}\.(?:js|css)\z", RegexOptions.NonBacktracking);
    internal bool VersionedBundle { get; } = kind == MediaSite.Kind.YouTubeIcon ||
        kind == MediaSite.Kind.Static && target.Query.Length == 0 &&
        target.AbsolutePath.Contains("/tiktok/webapp/main/", StringComparison.Ordinal) && Versioned.IsMatch(target.AbsolutePath);
    private static readonly string[] RequestHeaders = ["Accept", "Accept-Encoding", "User-Agent", "Range", "If-Range"];

    public override ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage request,
        string destinationPrefix, CancellationToken cancellationToken)
    {
        request.RequestUri = target;
        // An empty GET may warm the CDN, never relay cookies, a page URL or other metadata.
        if (kind == MediaSite.Kind.YouTubeProbe) return ValueTask.CompletedTask;
        foreach (var name in RequestHeaders)
            if (ctx.Request.Headers.TryGetValue(name, out var value))
                request.Headers.TryAddWithoutValidation(name, value.ToArray());
        // Restore the site's public origin for cross-origin video. Never send
        // the LAN address, the user's page path/query or any grant to a CDN.
        if (YouTubeStream && ctx.Request.Headers.Origin == $"{ctx.Request.Scheme}://{ctx.Request.Host}")
            request.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
        if ((playback != null || YouTubeStream) &&
            Uri.TryCreate(ctx.Request.Headers.Referer.ToString(), UriKind.Absolute, out var from) &&
            from.Scheme == ctx.Request.Scheme && from.Authority == ctx.Request.Host.Value)
        {
            if (YouTubeStream) request.Headers.Referrer = new Uri("https://www.youtube.com/");
            else if (playback != null)
            {
                request.Headers.Referrer = new Uri("https://www.tiktok.com/");
                request.Headers.TryAddWithoutValidation("Origin", "https://www.tiktok.com");
                if (playback.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", playback);
            }
        }
        return ValueTask.CompletedTask;
    }

    private bool Allowed(string? type) => type switch
    {
        "image/jpeg" or "image/webp" or "image/gif" or "image/png" or "image/avif"
            => kind is MediaSite.Kind.Image or MediaSite.Kind.Static,
        "image/svg+xml" => kind == MediaSite.Kind.YouTubeIcon,
        "font/woff" or "font/woff2" or "application/font-woff" => kind is MediaSite.Kind.Font or MediaSite.Kind.Static,
        "text/css" => kind == MediaSite.Kind.Static,
        "application/javascript" or "text/javascript" => kind is MediaSite.Kind.Static or MediaSite.Kind.YouTubeScript,
        "application/vnd.yt-ump" => YouTubeStream,
        "audio/mp4" or "audio/webm" or "video/mp4" or "video/webm" or "audio/mpeg" or "application/octet-stream"
            => kind is MediaSite.Kind.Video or MediaSite.Kind.YouTubeStream or MediaSite.Kind.Static,
        _ => false
    };

    public override ValueTask<bool> TransformResponseAsync(HttpContext ctx, HttpResponseMessage? response,
        CancellationToken cancellationToken)
    {
        if (response == null) return ValueTask.FromResult(false);
        var headers = ctx.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox; frame-ancestors 'none'";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            ctx.Response.StatusCode = 204;
            return ValueTask.FromResult(false);
        }
        if (YouTubeStream && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
            response.Content.Headers.ContentRange is { } unsatisfied)
            headers.ContentRange = unsatisfied.ToString();
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent) ||
            !Allowed(response.Content.Headers.ContentType?.MediaType))
        {
            ctx.Response.StatusCode = (int)response.StatusCode >= 400 ? (int)response.StatusCode : 502;
            return ValueTask.FromResult(false);
        }
        var content = response.Content.Headers;
        ctx.Response.StatusCode = (int)response.StatusCode;
        ctx.Response.ContentLength = content.ContentLength;
        ctx.Response.ContentType = content.ContentType!.ToString();
        if (content.ContentEncoding.Count > 0) headers.ContentEncoding = content.ContentEncoding.ToString();
        if (content.ContentRange != null) headers.ContentRange = content.ContentRange.ToString();
        if (response.Headers.AcceptRanges.Count > 0) headers.AcceptRanges = response.Headers.AcceptRanges.ToString();
        if (response.StatusCode == HttpStatusCode.OK && kind != MediaSite.Kind.Video && !YouTubeStream &&
            !response.Headers.Contains("Set-Cookie") && response.Headers.CacheControl is
                { NoStore: false, NoCache: false, Private: false, MaxAge: { } age } &&
            PublicAssets.Lifetime(response, age, YouTubeIcon) is { } ttl)
        {
            if (response.Headers.Vary.Count > 0) headers.Vary = response.Headers.Vary.ToString();
            headers.CacheControl = $"private, max-age={(int)ttl.TotalSeconds}";
            // Never share signed image URLs, video segments or user media.
            if (VersionedBundle && content.ContentType.MediaType is ("text/css" or "text/javascript" or "application/javascript") ||
                (YouTubeIcon || PublicPoster) && response.Headers.CacheControl.Public)
                PublicAssets.Admit(ctx, response, ttl, this);
        }
        return ValueTask.FromResult(true);
    }
}
