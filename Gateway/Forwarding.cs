using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Forwarder;

namespace LocateDesk;

// Site dispatch is deliberately separate from admission. A future API-based site
// adapter can reuse authorization, audit and revocation without running YARP.
public interface ISiteAdapter
{
    string Kind { get; }
    Task Serve(HttpContext context, Access access, Uri browserOrigin);
}

public sealed class ProxyAdapter(IHttpForwarder forwarder, DeskState state, Examples demos, Hosting hosting,
    IServiceProvider services) : ISiteAdapter, IDisposable
{
    public string Kind => "proxy";
    private static readonly ForwarderRequestConfig Options = new()
    {
        ActivityTimeout = TimeSpan.FromMinutes(15),
        AllowResponseBuffering = false
    };
    // Do not make the player wait for the general-purpose 15-minute idle
    // timeout on an unresponsive CDN. Active downloads have no duration cap.
    private static readonly ForwarderRequestConfig SegmentOptions = Options with { ActivityTimeout = TimeSpan.FromSeconds(25) };
    private static readonly ForwarderRequestConfig ArtemisPageOptions = Options with { ActivityTimeout = TimeSpan.FromSeconds(35) };
    internal static HttpMessageInvoker CreateInvoker(bool external, int proxyPort = 0)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None, ConnectTimeout = TimeSpan.FromSeconds(proxyPort > 0 ? 20 : 10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10), PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
            ActivityHeadersPropagator = null
        };
        // Allow every external HTTP/2 stream to keep a high-latency link
        // busy from the first flight. This is receive credit, not a buffer
        // to fill before forwarding data or a bytes-per-second limit.
        if (external) handler.InitialHttp2StreamWindowSize = 16 * 1024 * 1024;
        if (proxyPort > 0)
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}");
            handler.ConnectCallback = (context, token) => Destinations.ConnectProxy(context, proxyPort, token);
            return new HttpMessageInvoker(new Destinations.LocalProxyGuard(handler));
        }
        if (external) handler.ConnectCallback = Destinations.Connect;
        return new HttpMessageInvoker(handler);
    }

    private readonly HttpMessageInvoker _public = CreateInvoker(true);
    private readonly HttpMessageInvoker? _viaProxy = hosting.LocalWebProxyPort > 0
        ? CreateInvoker(true, hosting.LocalWebProxyPort) : null;
    private readonly HttpMessageInvoker _demo = CreateInvoker(false);
    private readonly YouTubeDelivery _youtube = new(CreateInvoker(true, hosting.LocalWebProxyPort));
    private readonly ArtemisDelivery _artemis = services.GetRequiredService<ArtemisDelivery>();
    private readonly MemoryCache _homeRedirects = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly RequestDelegate _assets = PublicAssets.Pipeline(services);
    private readonly RequestDelegate _bundles = PublicAssets.Pipeline(services, largeFiles: true);
    // Reuse just the parsed address for the lifetime of the immutable site.
    // Grants, credentials and the DNS check for each new socket stay separate.
    private readonly ConditionalWeakTable<Site, Uri> _origins = new();

    public async Task Serve(HttpContext ctx, Access access, Uri browserOrigin)
    {
        using var stop = access.Revoked.Register(static c => ((HttpContext)c!).Abort(), ctx);
        if (!access.Site.Shared && access.Site.Url.StartsWith(ArtemisDelivery.Origin + "/", StringComparison.Ordinal) &&
            ArtemisDelivery.Candidate(ctx.Request) &&
            await _artemis.Fetch(access.Site.Id, ctx.Request.Path.Value!, access.Revoked).WaitAsync(ctx.RequestAborted) is { } fileData)
        {
            await fileData.Write(ctx);
            return;
        }
        var media = MediaSite.For(access.Site, browserOrigin);
        MediaAsset? asset = null;
        if (media != null && ctx.Request.Path.StartsWithSegments(MediaSite.Prefix, out var resource))
        {
            // Validate before any cache lookup, including on a warm CDN hit.
            asset = media.Asset(ctx.Request, resource, access.UpstreamCookies);
            if (asset == null)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
        var client = media?.IsYouTube == true ? _youtube.Client :
            access.Site.Demo ? _demo : !access.Site.Shared && _viaProxy != null ? _viaProxy : _public;
        Task Send() => asset == null ? Forward(ctx, access, browserOrigin, media, client) :
            forwarder.SendAsync(ctx, asset.Origin, client,
                asset.YouTubeStream ? SegmentOptions : Options, asset, access.Revoked).AsTask();
        if (PublicAssets.Candidate(ctx.Request, access, asset, media) is { } file)
        {
            ctx.Features.Set(new PublicAssets.Fetch(access.Site.Id, Send, file));
            await (file is PublicAssets.FileKind.YouTubeBundle or PublicAssets.FileKind.Fingerprinted ? _bundles : _assets)(ctx);
        }
        else await Send();
    }

    private async Task Forward(HttpContext ctx, Access access, Uri browserOrigin, MediaSite? media, HttpMessageInvoker client)
    {
        var site = access.Site;
        var upstream = site.Demo ? demos.Origin : _origins.GetValue(site, static s => new Uri(s.Url));
        var bearer = site.Demo ? demos.Secret(site.Id) : state.Bearer(site);
        // Reuse only an explicitly public, permanent "/" -> "www.../" decision.
        // A hit still goes through device authorization and a fresh destination grant.
        var home = site.OnDemand && Hosting.IsIpPortal(browserOrigin) && access.UpstreamCookies?.Count == 0 &&
            SiteTransformer.IsDocument(ctx.Request) && ctx.Request.Path == "/" && !ctx.Request.QueryString.HasValue &&
            ctx.Request.Headers.CacheControl.Count == 0 && ctx.Request.Headers.Pragma.Count == 0;
        if (home && _homeRedirects.TryGetValue<Uri>(site.Id, out var target) && target != null)
        {
            if (await SiteRouter.RedirectWeb(ctx, state, target)) return;
            _homeRedirects.Remove(site.Id);
        }
        var artemis = bearer == null && ArtemisSite.Matches(upstream);
        if (artemis) client = _artemis.Client;
        var transform = new SiteTransformer(upstream, browserOrigin, bearer, site.OnDemand, access.UpstreamCookies,
            media, _youtube, access.Revoked, artemis ? _artemis : null, site.Id);
        if (transform.IsArtemis && ArtemisSite.TryFullVisit(ctx, browserOrigin)) return;
        if (media?.IsYouTube == true && media.Document(ctx.Request))
            _youtube.WarmPage(access.Revoked);
        // A stalled initial page should return an actionable error, not a
        // 15-minute blank tab. Never cut short API streams or retry a form.
        var options = transform.ArtemisDocument(ctx.Request) ? ArtemisPageOptions : Options;
        var error = await forwarder.SendAsync(ctx, upstream.GetLeftPart(UriPartial.Authority),
            client, options, transform, access.Revoked);
        if (ctx.Response.HasStarted || ctx.RequestAborted.IsCancellationRequested) return;
        if (error == ForwarderError.None && transform.WebRedirect is { } destination)
        {
            try
            {
                if (await SiteRouter.RedirectWeb(ctx, state, destination))
                {
                    if (home && transform.HomeRedirectTtl is { } ttl)
                        _homeRedirects.Set(site.Id, destination, new MemoryCacheEntryOptions
                            { Size = 1, AbsoluteExpirationRelativeToNow = ttl });
                    return;
                }
            }
            catch (DeskError) { /* Invalid destination or unavailable LAN port. */ }
        }
        if (error != ForwarderError.None || transform.BlockedRedirect || transform.WebRedirect != null)
        {
            var reason = transform.WebRedirect != null ? "Could not open the redirected site. Try again from the portal." :
                FailureMessage(ctx, error, transform.BlockedRedirect);
            ctx.Response.Clear();
            ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
            if (!site.Shared && SiteTransformer.IsDocument(ctx.Request))
            {
                var url = upstream.GetLeftPart(UriPartial.Authority) + ctx.Request.GetEncodedPathAndQuery();
                Portal.SecurityHeaders(ctx);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync($"""
                    <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
                    <meta name="color-scheme" content="dark light"><title>Connection failed · LocateDesk</title>
                    <h1>The server could not open {HtmlEncoder.Default.Encode(upstream.IdnHost)}</h1><p>{reason}</p>
                    <p><a rel="noreferrer" href="{HtmlEncoder.Default.Encode(url)}">Open directly</a> using this device’s connection</p>
                    <a rel="noreferrer" href="{HtmlEncoder.Default.Encode(Portal.Origin(ctx).AbsoluteUri)}">Back to LocateDesk</a></html>
                    """);
                return;
            }
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("Could not connect to the configured site. Check that it is available and supports access through the gateway.");
        }
    }

    private static string FailureMessage(HttpContext ctx, ForwarderError error, bool redirect)
    {
        if (redirect) return "The website redirected to an unsupported URL.";
        if (error == ForwarderError.RequestTimedOut) return "The connection timed out. Try again later.";
        var exception = ctx.GetForwarderErrorFeature()?.Exception;
        if (exception is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
            return "Could not establish a secure connection to the site.";
        return exception?.GetBaseException() switch
        {
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }
                => "Domain not found. Check the URL and the server’s DNS settings.",
            TimeoutException or OperationCanceledException => "The connection timed out. Try again later.",
            System.Security.SecurityException => "The server can only connect to public HTTPS sites.",
            _ => "Check the URL or the server’s internet connection."
        };
    }

    public void Dispose()
    {
        _homeRedirects.Dispose();
        _public.Dispose();
        _viaProxy?.Dispose();
        _demo.Dispose();
        _youtube.Dispose();
    }
}

sealed class SiteTransformer(Uri upstream, Uri local, string? bearer, bool onDemand, CookieContainer? upstreamCookies,
    MediaSite? media = null, YouTubeDelivery? delivery = null, CancellationToken revoked = default,
    ArtemisDelivery? artemis = null, string? shortcut = null) : HttpTransformer
{
    internal bool IsArtemis { get; } = bearer == null && ArtemisSite.Matches(upstream);
    internal bool ArtemisDocument(HttpRequest request) =>
        IsArtemis && !request.Headers.ContainsKey("X-Inertia") && IsDocument(request);

    internal bool BlockedRedirect { get; private set; }
    internal Uri? WebRedirect { get; private set; }
    internal TimeSpan? HomeRedirectTtl { get; private set; }

    private static bool IsWwwPair(string host, string other) =>
        host.StartsWith("www.", StringComparison.Ordinal)
            ? host == "www." + other && !other.StartsWith("www.", StringComparison.Ordinal)
            : other == "www." + host;

    // Chrome omits Fetch Metadata on a plain HTTP LAN address. Use Accept for
    // document handling only, never for authentication or grant validation.
    internal static bool IsDocument(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method)) return false;
        var dest = request.Headers["Sec-Fetch-Dest"];
        if (dest.Count > 0) return dest == "document";
        if (request.Headers["Sec-Fetch-Mode"].Count > 0) return request.Headers["Sec-Fetch-Mode"] == "navigate";
        return !request.IsHttps && request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    public override async ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage request,
        string destinationPrefix, CancellationToken cancellationToken)
    {
        await base.TransformRequestAsync(ctx, request, destinationPrefix, cancellationToken);
        if (media?.Document(ctx.Request) == true || ArtemisDocument(ctx.Request))
        {
            var gzip = request.Headers.AcceptEncoding.Any(e => e.Value == "gzip" && e.Quality != 0);
            request.Headers.Remove("Accept-Encoding");
            request.Headers.AcceptEncoding.ParseAdd(gzip ? "gzip" : "identity");
        }
        // The router has validated the local origin. Map only exact same-origin
        // calls to the site's API or forms, never cross-origin requests.
        var mapOrigin = (media?.YouTubeApi(ctx.Request.Path) == true || IsArtemis && ArtemisSite.FormRequest(ctx.Request)) &&
            ctx.Request.Headers.Origin == local.GetLeftPart(UriPartial.Authority);
        if (mapOrigin)
        {
            request.Headers.Remove("Origin");
            request.Headers.TryAddWithoutValidation("Origin", upstream.GetLeftPart(UriPartial.Authority));
            if (request.Headers.Referrer is { IsAbsoluteUri: true } referer &&
                referer.GetLeftPart(UriPartial.Authority) == local.GetLeftPart(UriPartial.Authority))
                request.Headers.Referrer = new Uri(upstream.GetLeftPart(UriPartial.Authority) + referer.PathAndQuery);
        }
        request.Headers.Host = null;
        request.Headers.Remove("Cookie");
        request.Headers.Remove("Authorization");
        request.Headers.Remove("Proxy-Authorization");
        request.Headers.Remove("Forwarded");
        List<string>? remove = null;
        foreach (var header in request.Headers.NonValidated)
        {
            var key = header.Key;
            if (key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("X-Desk", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase))
                (remove ??= []).Add(key);
        }
        if (remove != null)
            foreach (var key in remove) request.Headers.Remove(key);

        if (bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        else if (Hosting.IsIpPortal(local))
        {
            request.RequestUri ??= RequestUtilities.MakeDestinationAddress(destinationPrefix, ctx.Request.Path, ctx.Request.QueryString);
            var cookies = media?.AnonymousFiles(ctx.Request) == true ? null : upstreamCookies?.GetCookieHeader(request.RequestUri);
            if (!string.IsNullOrEmpty(cookies)) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            if (IsArtemis && mapOrigin) ArtemisSite.ForwardXsrf(request, upstreamCookies);
        }
        else
        {
            // Public websites may set their own per-browser preference cookies. Never
            // forward portal, device or site admission credentials to the upstream.
            if (BrowserCookies(ctx.Request) is { } filtered) request.Headers.TryAddWithoutValidation("Cookie", filtered);
        }
    }

    private static string? BrowserCookies(HttpRequest request)
    {
        StringBuilder? result = null;
        foreach (var header in request.Headers.Cookie)
        {
            var cookies = header.AsSpan();
            foreach (var range in cookies.Split(';'))
            {
                var pair = cookies[range].Trim();
                var equals = pair.IndexOf('=');
                if (equals <= 0 || Reserved(pair[..equals])) continue;
                if (result == null) result = new StringBuilder();
                else result.Append("; ");
                result.Append(pair);
            }
        }
        return result?.ToString();
    }

    private static bool Reserved(ReadOnlySpan<char> name) =>
        name.StartsWith("__Host-ld-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ld-", StringComparison.OrdinalIgnoreCase);

    public override async ValueTask<bool> TransformResponseAsync(HttpContext ctx, HttpResponseMessage? response,
        CancellationToken cancellationToken)
    {
        if (response != null && media?.Document(ctx.Request) == true)
            await media.RewriteAsync(response, local, cancellationToken, delivery, revoked);
        else if (response != null && ArtemisDocument(ctx.Request))
            await ArtemisSite.RewriteAsync(response, cancellationToken,
                ctx.Request.Headers.CacheControl.Count == 0 && ctx.Request.Headers.Pragma.Count == 0 ? artemis : null,
                shortcut, revoked);
        var body = await base.TransformResponseAsync(ctx, response, cancellationToken);
        if (response == null) return body;
        var headers = ctx.Response.Headers;
        if (IsArtemis && response.StatusCode == HttpStatusCode.Conflict)
            ArtemisSite.MapLocation(headers, local);
        var cookies = headers.SetCookie;
        headers.Remove("Set-Cookie");
        if (bearer == null)
        {
            foreach (var cookie in cookies)
            {
                if (!SetCookieHeaderValue.TryParse(cookie, out var parsed) || Reserved(parsed.Name.Value!) ||
                    parsed.Domain.HasValue && media?.GuestCookie(parsed.Name.Value!, parsed.Domain.Value) != true) continue;
                if (!Hosting.IsIpPortal(local)) headers.Append("Set-Cookie", cookie);
                else
                {
                    try { upstreamCookies?.SetCookies(response.RequestMessage!.RequestUri!, cookie!); }
                    catch (CookieException) { /* Ignore invalid upstream cookies. */ }
                }
            }
        }

        headers.Remove("Alt-Svc");
        headers.Remove("Access-Control-Allow-Origin");
        headers.Remove("Access-Control-Allow-Credentials");
        headers.Remove("Clear-Site-Data");
        headers.Remove("Refresh");
        headers.Remove("WWW-Authenticate");
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["X-Frame-Options"] = "DENY";
        headers.Append("Content-Security-Policy", "frame-ancestors 'none'");
        // Keep the browser's native cache only for explicitly public static resources.
        // Do not cache any service-authorized, personalized or navigable response.
        var cache = response.Headers.CacheControl;
        var publicAge = bearer == null && cookies.Count == 0 &&
            response.RequestMessage?.Headers.Contains("Cookie") == false &&
            response.RequestMessage.Headers.Authorization == null &&
            cache is { Public: true, NoCache: false, NoStore: false, Private: false } &&
            cache.MaxAge is { TotalSeconds: > 0 } age ? age : TimeSpan.Zero;
        var file = ctx.Features.Get<PublicAssets.Fetch>()?.Kind ?? media?.PublicFile(ctx.Request) ?? PublicAssets.FileKind.Generic;
        if (publicAge > TimeSpan.Zero && response.StatusCode == HttpStatusCode.OK &&
            response.Content.Headers.ContentDisposition == null && response.Headers.Location == null &&
            (file == PublicAssets.FileKind.YouTubeFeed ? PublicAssets.IsFeedResponse(response) : PublicAssets.IsStatic(ctx.Request, response)))
        {
            // Compute remaining freshness *before* imposing our local cap.
            // Passing the CDN's Age on with a shorter max-age would cause the
            // browser to revalidate even a file with days of freshness left.
            var ttl = PublicAssets.Lifetime(response, publicAge,
                file is PublicAssets.FileKind.YouTubeBundle or PublicAssets.FileKind.Fingerprinted);
            if (ttl.HasValue) PublicAssets.Admit(ctx, response, ttl.Value);
            headers.CacheControl = ttl.HasValue ? $"private, max-age={(int)ttl.Value.TotalSeconds}" : "private, no-store";
            headers.Remove("Age");
            headers.Remove("Expires");
            headers.Date = DateTimeOffset.UtcNow.ToString("R");
        }
        else
            headers.CacheControl = "private, no-store";
        // Never follow redirects on the server. An ordinary top-level GET can take the
        // browser to a different web origin; managed sessions stay on their own host.
        if (response.Headers.Location is { } redirect)
        {
            if (Uri.TryCreate(response.RequestMessage!.RequestUri, redirect, out var url) &&
                url.UserInfo == "" && url.Scheme is "http" or "https")
            {
                if (url.Scheme == upstream.Scheme && url.Authority == upstream.Authority)
                {
                    headers.Location = local.GetLeftPart(UriPartial.Authority) + url.PathAndQuery + url.Fragment;
                    return body;
                }
                if (onDemand && IsDocument(ctx.Request))
                {
                    // Only the canonical www variant is eligible for another port.
                    if (Hosting.IsIpPortal(local) && url.Scheme == "https" && url.IsDefaultPort &&
                        (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                        IsWwwPair(upstream.IdnHost, url.IdnHost))
                    {
                        WebRedirect = url;
                        if (publicAge > TimeSpan.Zero && response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.PermanentRedirect &&
                            response.Headers.Vary.Count == 0 && url.IdnHost == "www." + upstream.IdnHost &&
                            url.PathAndQuery == "/" && url.Fragment.Length == 0 &&
                            response.RequestMessage.RequestUri?.PathAndQuery == "/")
                            HomeRedirectTtl = PublicAssets.Lifetime(response, publicAge);
                        headers.Clear();
                        return false;
                    }
                    headers.Location = url.AbsoluteUri;
                    headers["Referrer-Policy"] = "no-referrer";
                    return body;
                }
            }
            headers.Remove("Location");
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                headers.Clear();
                ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
                BlockedRedirect = true;
                return false;
            }
        }
        else headers.Remove("Location");
        return body;
    }
}
