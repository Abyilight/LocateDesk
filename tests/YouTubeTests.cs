using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LocateDesk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class YouTubeTests
{
    private const string Cdn = "rr1---sn-example.googlevideo.com";
    private const string Build = "/s/player/ab012345/player_ias.vflset/en_US/base.js";
    private const string Script = "/www.google.com/js/th/abcDEF12_345.js";
    private static readonly Uri Local = new("http://192.168.39.190:21002/");
    private static readonly Uri Origin = new("https://www.youtube.com/");

    private sealed class Probe : HttpMessageHandler
    {
        internal readonly List<string> Hosts = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri is not { Scheme: "https", PathAndQuery: "/generate_204" } url ||
                request.Headers.Any() || request.Content != null || !token.CanBeCanceled)
                throw new Exception("Unexpected YouTube preconnect request");
            Hosts.Add(url.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private static DefaultHttpContext Context(string path)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = Local.Scheme;
        ctx.Request.Host = HostString.FromUriComponent(Local);
        ctx.Request.Method = "GET";
        ctx.Request.Path = path;
        ctx.Request.Headers.Cookie = "ld-grant-21002=private";
        return ctx;
    }

    public static async Task Run()
    {
        const string watch = "watch?v=jNQXAC9IVRw&t=2#clip";
        foreach (var input in new[] { "https://youtu.be/jNQXAC9IVRw?t=2#clip", "https://youtube.com/" + watch,
                     "https://m.youtube.com/" + watch })
            if (YouTubeDelivery.Canonical(input) != Origin + watch) throw new Exception("YouTube share URL changed");
        foreach (var input in new[] { "https://youtu.be/short", "https://youtu.be/jNQXAC9IVRw/file",
                     "https://user@youtube.com/", "https://youtube.com:8443/", "https://youtube.com.evil.test/",
                     "https://youtube.com/account", "http://youtube.com/" })
            if (YouTubeDelivery.Canonical(input) != input) throw new Exception("Unexpected URL rewrite");

        var site = Destinations.WebSite(Origin.AbsoluteUri, new Hosting());
        var yt = MediaSite.For(site, Local)!;
        await CheckMarkup(yt);
        var jar = new CookieContainer();
        var probe = new Probe();
        using var delivery = new YouTubeDelivery(new HttpMessageInvoker(probe));
        var transformer = new SiteTransformer(Origin, Local, null, true, jar, yt, delivery);
        var doc = Context("/watch");
        doc.Request.Headers.Accept = "text/html";
        const string css = """<link rel="stylesheet" href="//fonts.googleapis.com/css2?test">""";
        const string other = """<link rel="stylesheet" href="//fonts.googleapis.com.example.net/css2?test">""";
        var metadata = "{\"serverAbrStreamingUrl\":\"https://" + Cdn + "/videoplayback?opaque=data\"}";
        using var html = new HttpResponseMessage
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri(Origin, watch)),
            Content = new StringContent("<head>" + css + other + "</head>" + metadata, Encoding.UTF8, "text/html")
        };
        html.Headers.Add("Content-Security-Policy", "script-src 'nonce-123abc'");
        html.Headers.Add("Set-Cookie", "YSC=guest; Domain=.youtube.com; Path=/; Secure");
        html.Headers.Add("Set-Cookie", "account=private; Domain=.youtube.com; Path=/; Secure");
        await transformer.TransformResponseAsync(doc, html, default);
        var markup = await html.Content.ReadAsStringAsync();
        if (!markup.Contains("media=\"not all\" data-ld-font") || !markup.Contains(other) || !markup.Contains(metadata) ||
            doc.Response.Headers.SetCookie.Count != 0 || jar.GetCookieHeader(Origin) != "YSC=guest")
            throw new Exception("YouTube font, URL or visitor isolation changed");
        if (!probe.Hosts.SequenceEqual([Cdn]) || YouTubeDelivery.PlayerHost(metadata.Replace(Cdn, Cdn + ".evil.test")) != null)
            throw new Exception("Invalid playback host detection");
        delivery.Warm(Cdn, default);
        delivery.Warm("localhost", default);
        delivery.Warm("rr2---sn-other.googlevideo.com", new CancellationToken(true));
        delivery.WarmPage(default);
        delivery.WarmPage(default);
        if (!probe.Hosts.SequenceEqual([Cdn, "i.ytimg.com", "fonts.gstatic.com", "www.google.com"]))
            throw new Exception("Repeated or unauthorized player warmup");
        await CheckStartup(yt, jar);

        // Only public feeds and bundles omit guest state; viewing a normal
        // document on the same port must still use this grant's cookie jar.
        foreach (var (path, anonymous) in new[] { ("/feeds/videos.xml", true), ("/watch", false) })
        {
            var ctx = Context(path);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Origin, path));
            await transformer.TransformRequestAsync(ctx, request, site.Url, default);
            if (anonymous ? request.Headers.Contains("Cookie") : request.Headers.GetValues("Cookie").Single() != "YSC=guest")
                throw new Exception("YouTube feed or page cookie isolation");
        }

        var script = Context(MediaSite.Prefix + Script);
        using var wrongType = new HttpResponseMessage { Content = new StringContent("x", Encoding.UTF8, "text/css") };
        var file = yt.Asset(script.Request, Script, jar)!;
        if (await file.TransformResponseAsync(script, wrongType, default) || script.Response.StatusCode != 502 ||
            yt.Asset(script.Request, Script + "/more", jar) != null ||
            yt.Asset(script.Request, Script.Replace("/th/", "/other/"), jar) != null)
            throw new Exception("Unexpected player dependency");
        script.Request.QueryString = new QueryString("?callback=other");
        if (yt.Asset(script.Request, Script, jar) != null) throw new Exception("Player script accepted query");

        const string iconPath = "/fonts.gstatic.com/s/i/youtube_outline_experimental/search/v17/24px.svg";
        var icon = Context(MediaSite.Prefix + iconPath);
        var image = yt.Asset(icon.Request, iconPath, jar)!;
        using var svg = new HttpResponseMessage { Content = new StringContent("<svg/>", Encoding.UTF8, "image/svg+xml") };
        if (!image.VersionedBundle || !await image.TransformResponseAsync(icon, svg, default) ||
            !icon.Response.Headers.ContentSecurityPolicy.ToString().Contains("sandbox") ||
            yt.Asset(icon.Request, iconPath.Replace("/v17/", "/latest/"), jar) != null ||
            yt.Asset(icon.Request, iconPath.Replace("fonts.", "www."), jar) != null ||
            await file.TransformResponseAsync(script, svg, default)) throw new Exception("Unexpected SVG route or response");
        icon.Request.Headers.Accept = "text/html";
        if (yt.Asset(icon.Request, iconPath, jar) != null) throw new Exception("Navigable icon");

        var video = Context(MediaSite.Prefix + "/" + Cdn + "/videoplayback");
        video.Request.Headers.Origin = Local.GetLeftPart(UriPartial.Authority);
        video.Request.Headers.Referer = Local + watch;
        video.Request.Headers.Authorization = "Bearer private";
        video.Request.QueryString = new QueryString("?x=1%2F2&x=2");
        video.Request.Method = "POST";
        video.Request.ContentLength = 180;
        var segment = yt.Asset(video.Request, "/" + Cdn + "/videoplayback", jar)!;
        using var read = new HttpRequestMessage();
        await segment.TransformRequestAsync(video, read, segment.Origin, default);
        if (!segment.YouTubeStream || read.RequestUri?.Query != video.Request.QueryString.Value ||
            read.Headers.Contains("Cookie") || read.Headers.Authorization != null || read.Headers.Referrer != Origin ||
            read.Headers.GetValues("Origin").Single() != Origin.GetLeftPart(UriPartial.Authority))
            throw new Exception("Unexpected upstream video metadata");
        using var ump = new HttpResponseMessage { Content = new ByteArrayContent([0, 1]) };
        ump.Content.Headers.ContentType = new("application/vnd.yt-ump");
        ump.Headers.CacheControl = CacheControlHeaderValue.Parse("public, max-age=3600");
        if (!await segment.TransformResponseAsync(video, ump, default) ||
            video.Response.Headers.CacheControl != "private, no-store") throw new Exception("Segment was cacheable");
        video.Request.Headers.Origin = video.Request.Headers.Referer = "https://other.test";
        using var foreign = new HttpRequestMessage();
        await segment.TransformRequestAsync(video, foreign, segment.Origin, default);
        if (foreign.Headers.Contains("Origin") || foreign.Headers.Referrer != null) throw new Exception("Mapped foreign origin");
        var invalidRange = Context(video.Request.Path.Value!);
        using var error = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
        error.Content.Headers.ContentRange = new ContentRangeHeaderValue(100);
        if (await segment.TransformResponseAsync(invalidRange, error, default) || invalidRange.Response.StatusCode != 416 ||
            invalidRange.Response.Headers.ContentRange != "bytes */100") throw new Exception("Missing available range");

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddOutputCache(PublicAssets.Configure);
        await using var app = builder.Build();
        var pipeline = PublicAssets.Pipeline(app.Services, largeFiles: true);
        var access = new Access(site, default, "device", jar);
        var calls = 0;
        async Task Bundle(string path, int size, bool privateResponse = false)
        {
            var ctx = Context(path);
            ctx.RequestServices = app.Services;
            var fileKind = yt.PublicFile(ctx.Request);
            if (fileKind != PublicAssets.FileKind.YouTubeBundle || !PublicAssets.Eligible(ctx.Request, access, kind: fileKind))
                throw new Exception("Anonymous YouTube bundle not recognized");
            using var output = new MemoryStream();
            ctx.Response.Body = output;
            ctx.Features.Set(new PublicAssets.Fetch(site.Id, async () =>
            {
                calls++;
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Origin, path));
                await transformer.TransformRequestAsync(ctx, request, site.Url, default);
                if (request.Headers.Contains("Cookie")) throw new Exception("Cookie on YouTube bundle");
                using var response = new HttpResponseMessage { RequestMessage = request };
                response.Headers.CacheControl = CacheControlHeaderValue.Parse("public, max-age=60120");
                response.Headers.Age = TimeSpan.FromSeconds(60000);
                response.Content.Headers.ContentType = new("text/javascript");
                if (privateResponse) response.Headers.Add("Set-Cookie", "YSC=guest; Domain=.youtube.com; Secure");
                await transformer.TransformResponseAsync(ctx, response, default);
                if (!privateResponse && (ctx.Response.Headers.Age.Count > 0 ||
                    ctx.Response.Headers.CacheControl != "private, max-age=120")) throw new Exception("Double counted Age");
                await ctx.Response.Body.WriteAsync(new byte[size]);
            }, fileKind));
            await pipeline(ctx);
            if (output.Length != size) throw new Exception("Incorrect player bundle length");
        }
        for (var i = 0; i < 2; i++) await Bundle(Build, 1250000);
        if (calls != 1) throw new Exception("Public player bundle not reused");
        for (var i = 0; i < 2; i++) await Bundle(Build.Replace("base.js", "large.js"), 4194305);
        for (var i = 0; i < 2; i++) await Bundle(Build.Replace("base.js", "private.js"), 128, true);
        if (calls != 5) throw new Exception("Cached private or oversized player bundle");
        var req = Context(Build).Request;
        req.QueryString = new QueryString("?user=private");
        if (yt.PublicFile(req) != PublicAssets.FileKind.Generic ||
            yt.PublicFile(Context("/s/player/current/base.js").Request) != PublicAssets.FileKind.Generic)
            throw new Exception("Non-versioned or personalized bundle");
        await CheckPublicHome(yt, transformer, access, jar);
        Console.WriteLine("PASS: YouTube startup, share URLs, CDN warmup, player streams and public asset isolation.");
    }

    private static async Task CheckMarkup(MediaSite yt)
    {
        const string icon = "/fonts.gstatic.com/s/i/youtube_outline_experimental/search/v17/24px.svg";
        const string css = "/www.gstatic.com/youtube/img/icons/web/youtube_outline/search/v17/24px.svg";
        using var page = new HttpResponseMessage
        {
            Content = new StringContent($"""
                <head><script src="/{Script}"></script></head>
                <img src='https:/{icon}' style="background-image:url(https:/{css})"><img src="/{icon}?v=1">
                <script src="/{Script}/extra"></script><script src="/{Script}?callback=test"></script>
                """, Encoding.UTF8, "text/html")
        };
        await yt.RewriteAsync(page, Local, default);
        var html = await page.Content.ReadAsStringAsync();
        if (!html.Contains($"src=\"{MediaSite.Prefix}{Script}\"") ||
            !html.Contains($"src='{MediaSite.Prefix}{icon}'") || !html.Contains($"url({MediaSite.Prefix}{css})") ||
            !html.Contains($"src=\"/{icon}?v=1\"") || !html.Contains($"src=\"/{Script}/extra\"") ||
            !html.Contains($"src=\"/{Script}?callback=test\""))
            throw new Exception("Static YouTube dependency was not mapped exactly");
    }

    private static async Task CheckStartup(MediaSite yt, CookieContainer jar)
    {
        const string data = """var ytInitialData = {"richGridRenderer":{"contents":[{"richSectionRenderer":{"content":{"feedNudgeRenderer":{}}}}]}};""";
        const string path = "/s/_/ytmainappweb/_/js/k=ytmainappweb.v1/ck=abc/m=base";
        const string desktop = "<script id=\"base-js\" src=\"" + path + "\" nonce=\"abc\"></script>";
        if (!YouTubeDelivery.EmptyHome(data) || YouTubeDelivery.EmptyHome("feedNudgeRenderer") ||
            YouTubeDelivery.EmptyHome(data.Replace("]}", ",{\"richItemRenderer\":{}}]}")) ||
            !YouTubeDelivery.Preload(desktop, "abc").Contains($"href=\"{path}\" as=\"script\" nonce=\"abc\"") ||
            YouTubeDelivery.Preload(desktop.Replace("/s/", "https://other.test/s/"), "abc") != "" ||
            YouTubeDelivery.Preload(desktop.Replace("ck=abc", ".."), "abc") != "")
            throw new Exception("Unexpected early guest feed or desktop script preload");
        const string route = "/" + Cdn + "/generate_204";
        var ctx = Context(MediaSite.Prefix + route);
        ctx.Request.Headers.Referer = Local + "watch";
        var asset = yt.Asset(ctx.Request, route, jar)!;
        using var request = new HttpRequestMessage();
        await asset.TransformRequestAsync(ctx, request, asset.Origin, default);
        using var empty = new HttpResponseMessage(HttpStatusCode.NoContent);
        using var content = new HttpResponseMessage { Content = new StringContent("x", Encoding.UTF8, "image/jpeg") };
        if (request.RequestUri?.AbsoluteUri != "https:/" + route || request.Headers.Any() ||
            await asset.TransformResponseAsync(ctx, empty, default) || ctx.Response.StatusCode != 204 ||
            await asset.TransformResponseAsync(ctx, content, default) || ctx.Response.StatusCode != 502 ||
            yt.Asset(ctx.Request, route.Replace(Cdn, "example.com"), jar) != null)
            throw new Exception("Unexpected CDN probe");
        ctx.Request.QueryString = new("?url=test");
        if (yt.Asset(ctx.Request, route, jar) != null) throw new Exception("Probe with query accepted");
        ctx.Request.QueryString = default;
        ctx.Request.Headers.Range = "bytes=0-1";
        if (yt.Asset(ctx.Request, route, jar) != null) throw new Exception("Probe with range accepted");
        ctx.Request.Headers.Remove("Range");
        ctx.Request.Method = "POST";
        if (yt.Asset(ctx.Request, route, jar) != null) throw new Exception("Probe POST accepted");
    }

    private static async Task CheckPublicHome(MediaSite yt, SiteTransformer transformer, Access access, CookieContainer jar)
    {
        const string path = "/feeds/videos.xml";
        const string query = "?channel_id=UCLA_DiR1FfKNvjuUpBHmylQ";
        const string accept = "application/atom+xml, application/xml, text/xml";
        const PublicAssets.FileKind feed = PublicAssets.FileKind.YouTubeFeed;
        var input = Context(path).Request;
        input.Headers.Accept = accept;
        input.QueryString = new(query);
        if (yt.PublicFile(input) != feed || !PublicAssets.Eligible(input, access, kind: feed))
            throw new Exception("Anonymous channel feed not recognized");
        input.QueryString = new(query + "&token=private");
        if (yt.PublicFile(input) == feed || PublicAssets.Eligible(input, access, kind: feed))
            throw new Exception("Channel cache accepted a private query");
        input.QueryString = new(query);
        input.Headers.Accept = "text/html";
        if (yt.PublicFile(input) == feed) throw new Exception("Navigable channel feed cached");

        foreach (var mode in new[] { "public", "private", "cookie", "wrong-type", "expired", "vary" })
        {
            var ctx = Context(path);
            ctx.Request.Headers.Accept = accept;
            ctx.Request.QueryString = new(query);
            var fetch = new PublicAssets.Fetch(access.Site.Id, () => Task.CompletedTask, feed);
            ctx.Features.Set(fetch);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Origin, path + query));
            await transformer.TransformRequestAsync(ctx, request, Origin.AbsoluteUri, default);
            using var result = new HttpResponseMessage { RequestMessage = request };
            result.Content.Headers.ContentType = new(mode == "wrong-type" ? "text/html" : "text/xml");
            result.Headers.CacheControl = CacheControlHeaderValue.Parse(mode == "private" ? "private, max-age=900" : "public, max-age=900");
            result.Headers.Age = TimeSpan.FromSeconds(mode == "expired" ? 900 : 800);
            if (mode == "cookie") result.Headers.Add("Set-Cookie", "YSC=guest; Domain=.youtube.com; Secure");
            if (mode == "vary") result.Headers.Vary.Add("Cookie");
            await transformer.TransformResponseAsync(ctx, result, default);
            if (request.Headers.Contains("Cookie") || fetch.Lifetime != (mode == "public" ? TimeSpan.FromSeconds(100) : null))
                throw new Exception("Unexpected channel cache policy: " + mode);
        }
        const string poster = "/i.ytimg.com/vi/jNQXAC9IVRw/hqdefault.jpg";
        var image = Context(MediaSite.Prefix + poster);
        var original = yt.Asset(image.Request, poster, jar)!;
        var cached = new PublicAssets.Fetch(access.Site.Id, () => Task.CompletedTask);
        image.Features.Set(cached);
        using var jpeg = new HttpResponseMessage();
        jpeg.Content.Headers.ContentType = new("image/jpeg");
        jpeg.Headers.CacheControl = CacheControlHeaderValue.Parse("public, max-age=7200");
        if (!original.PublicPoster || !PublicAssets.Eligible(image.Request, access, original) ||
            !await original.TransformResponseAsync(image, jpeg, default) || cached.Lifetime != TimeSpan.FromMinutes(5))
            throw new Exception("Public poster not reusable");
        image.Request.QueryString = new("?v=signed");
        if (PublicAssets.Eligible(image.Request, access, yt.Asset(image.Request, poster, jar)))
            throw new Exception("Signed poster shared");
    }
}
