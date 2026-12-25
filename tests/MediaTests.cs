using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LocateDesk;
using Microsoft.AspNetCore.Http;

internal static class MediaTests
{
    public static async Task Run()
    {
        var local = new Uri("http://192.168.39.190:21001/");
        var ytSite = Destinations.WebSite("https://www.youtube.com/", new Hosting());
        var ttSite = Destinations.WebSite("https://www.tiktok.com/", new Hosting());
        var yt = MediaSite.For(ytSite, local)!;
        var tt = MediaSite.For(ttSite, local)!;
        if (yt == null || tt == null || MediaSite.For(ytSite with { SealedToken = "shared" }, local) != null ||
            MediaSite.For(ttSite with { Id = "shortcut" }, local) != null ||
            MediaSite.For(ytSite with { Url = "https://www.youtube.com.example.net/" }, local) != null ||
            MediaSite.For(ttSite, new Uri("https://portal.example/")) != null)
            throw new Exception("Video site adapter scope changed");

        DefaultHttpContext Context(string path = "/")
        {
            var c = new DefaultHttpContext();
            c.Request.Scheme = local.Scheme;
            c.Request.Host = HostString.FromUriComponent(local);
            c.Request.Method = "GET";
            c.Request.Path = path;
            c.Request.Headers.Cookie = "ld-grant-21001=secret; other=private";
            c.Request.Headers.Authorization = "Bearer private";
            c.Request.Headers.Referer = local + "private?key=secret";
            return c;
        }

        var doc = Context();
        doc.Request.Headers.Accept = "text/html";
        if (!tt.Document(doc.Request)) throw new Exception("Missing IP document handling");
        doc.Request.Path = "/login";
        if (tt.Document(doc.Request) || yt.Document(doc.Request)) throw new Exception("Unexpected login rewrite");
        using var gzip = new MemoryStream();
        using (var zip = new GZipStream(gzip, CompressionMode.Compress, true))
            zip.Write(Encoding.UTF8.GetBytes("""
                <html><head><script src="https://www.youtube.com/s/test.js"></script></head>
                <img src="//i.ytimg.com/vi/a/b.jpg"><a href="https://accounts.google.com/login">登入</a></html>
                """));
        using var html = new HttpResponseMessage { Content = new ByteArrayContent(gzip.ToArray()) };
        html.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/html; charset=utf-8");
        html.Content.Headers.ContentEncoding.Add("gzip");
        const string policy = "script-src 'nonce-abc123'; object-src 'none'";
        html.Headers.Add("Content-Security-Policy", policy);
        await yt.RewriteAsync(html, local, default);
        using var reader = new StreamReader(new GZipStream(await html.Content.ReadAsStreamAsync(), CompressionMode.Decompress));
        var markup = await reader.ReadToEndAsync();
        if (!markup.Contains("src=\"/s/test.js\"") || !markup.Contains("/.locatedesk/media/i.ytimg.com/vi/a/b.jpg") ||
            !markup.Contains("href=\"https://accounts.google.com/login\"") || !markup.Contains("nonce=\"abc123\"") ||
            html.Headers.GetValues("Content-Security-Policy").Single() != policy)
            throw new Exception("YouTube assets, encoding or CSP changed");

        const string chunk = "/lf16-tiktok-web.tiktokcdn-us.com/obj/tiktok-web-tx/tiktok/webapp/main/123.abcde012.js";
        using var home = new HttpResponseMessage
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, ttSite.Url),
            Content = new StringContent("<head><script src=\"/" + chunk + "\"></script></head>", Encoding.UTF8, "text/html")
        };
        home.Headers.Add("Content-Security-Policy",
            "upgrade-insecure-requests; default-src 'self'; script-src *.tiktokcdn-us.com; object-src 'none'");
        home.Headers.Add("Set-Cookie", "ttwid=guest; Secure; Domain=.tiktok.com; Path=/");
        home.Headers.Add("Set-Cookie", "private=value; Secure; Domain=.tiktok.com; Path=/");
        var jar = new CookieContainer();
        var site = new SiteTransformer(new Uri(ttSite.Url), local, null, true, jar, tt);
        doc.Request.Path = "/";
        await site.TransformResponseAsync(doc, home, default);
        var csp = doc.Response.Headers.ContentSecurityPolicy.ToString();
        if (!(await home.Content.ReadAsStringAsync()).Contains(MediaSite.Prefix + chunk) ||
            csp.Contains("upgrade-insecure-requests") || !csp.Contains("script-src *.tiktokcdn-us.com") ||
            !csp.Contains("object-src 'none'") || !csp.Contains("frame-ancestors 'none'") || !csp.Contains("sha256-") ||
            doc.Response.Headers.SetCookie.Count > 0 || jar.GetCookieHeader(new Uri(ttSite.Url)) != "ttwid=guest")
            throw new Exception("TikTok document, policy or guest state isolation failed");

        var ctx = Context(MediaSite.Prefix + chunk);
        var asset = tt.Asset(ctx.Request, chunk, jar)!;
        using var request = new HttpRequestMessage();
        await asset.TransformRequestAsync(ctx, request, asset.Origin, default);
        if (!asset.VersionedBundle || request.RequestUri?.AbsoluteUri != "https:/" + chunk ||
            request.Headers.Contains("Cookie") || request.Headers.Authorization != null || request.Headers.Referrer != null)
            throw new Exception("CDN headers leaked");
        var access = new Access(ttSite, default, "device", jar);
        if (PublicAssets.Eligible(ctx.Request, access, asset)) throw new Exception("Custom credentials entered cache");
        var bundle = Context(MediaSite.Prefix + chunk);
        bundle.Request.Headers.Remove("Authorization");
        if (!PublicAssets.Eligible(bundle.Request, access, asset)) throw new Exception("Anonymous bundle bypassed cache");
        var fetch = new PublicAssets.Fetch(ttSite.Id, () => Task.CompletedTask);
        bundle.Features.Set(fetch);
        using var js = new HttpResponseMessage { Content = new StringContent("test()", Encoding.UTF8, "text/javascript") };
        js.Headers.CacheControl = CacheControlHeaderValue.Parse("max-age=900");
        if (!await asset.TransformResponseAsync(bundle, js, default) || fetch.Lifetime != TimeSpan.FromMinutes(5))
            throw new Exception("Versioned anonymous chunk cache lifetime");
        fetch.Lifetime = null;
        js.Headers.Add("Set-Cookie", "private=value");
        await asset.TransformResponseAsync(bundle, js, default);
        if (fetch.Lifetime != null || bundle.Response.Headers.CacheControl != "private, no-store")
            throw new Exception("Private CDN response entered cache");
        using var blocked = new HttpResponseMessage { Content = new StringContent("not a script", Encoding.UTF8, "text/html") };
        blocked.Headers.Add("Set-Cookie", "private=value");
        if (await asset.TransformResponseAsync(ctx, blocked, default) || ctx.Response.StatusCode != 502 ||
            ctx.Response.Headers.SetCookie.Count != 0) throw new Exception("Active CDN content accepted");

        var media = Context();
        media.Request.QueryString = new QueryString("?x=1%2F2&x=2");
        media.Request.Headers.Range = "bytes=10-19";
        const string video = "/v16-webapp-prime.us.tiktok.com/video/tos/file";
        var stream = tt.Asset(media.Request, video, jar)!;
        using var get = new HttpRequestMessage();
        await stream.TransformRequestAsync(media, get, stream.Origin, default);
        if (stream.VersionedBundle || get.RequestUri?.Query != "?x=1%2F2&x=2" || get.Headers.Range?.ToString() != "bytes=10-19" ||
            get.Headers.GetValues("Cookie").Single() != "ttwid=guest" || get.Headers.Referrer?.AbsoluteUri != ttSite.Url)
            throw new Exception("Guest playback request or range mismatch");
        using var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[10]) };
        partial.Content.Headers.ContentType = new("video/mp4");
        partial.Content.Headers.ContentRange = new(10, 19, 100);
        if (!await stream.TransformResponseAsync(media, partial, default) || media.Response.StatusCode != 206 ||
            media.Response.Headers.ContentRange != "bytes 10-19/100" || media.Response.Headers.CacheControl != "private, no-store")
            throw new Exception("Partial media response changed");

        foreach (var path in new[] { chunk, "/127.0.0.1/a", "/localhost/b", "/i.ytimg.com@other.test/a",
            "/i.ytimg.com:444/a", "/i.ytimg.com.evil.test/a", "/rr1---sn-a.googlevideo.com/other", video })
            if (yt.Asset(media.Request, path, jar) != null) throw new Exception("Unlisted media route: " + path);
        media.Request.Method = "POST";
        media.Request.ContentLength = 1200;
        const string segment = "/rr1---sn-example.googlevideo.com/videoplayback";
        if (yt.Asset(media.Request, segment, jar) == null || yt.Asset(media.Request, "/i.ytimg.com/vi/image", jar) != null ||
            tt.Asset(media.Request, video, jar) != null || tt.Asset(media.Request, chunk, jar) != null)
            throw new Exception("Unexpected media POST policy");
        media.Request.ContentLength = 65537;
        if (yt.Asset(media.Request, segment, jar) != null) throw new Exception("Oversize segment POST accepted");
        var ytTransform = new SiteTransformer(new Uri(ytSite.Url), local, null, true, new CookieContainer(), yt);
        foreach (var api in new[] { "/youtubei/v1/search", "/youtubei/v1/get_watch" })
        {
            var call = Context(api);
            call.Request.Method = "POST";
            call.Request.Headers.Origin = local.GetLeftPart(UriPartial.Authority);
            call.Request.Headers.Referer = local + "results?search_query=NASA";
            using var same = new HttpRequestMessage(HttpMethod.Post, ytSite.Url);
            await ytTransform.TransformRequestAsync(call, same, ytSite.Url, default);
            if (same.Headers.GetValues("Origin").Single() != "https://www.youtube.com" ||
                same.Headers.Referrer?.AbsoluteUri != "https://www.youtube.com/results?search_query=NASA" ||
                same.Headers.Contains("Cookie") || same.Headers.Authorization != null || yt.YouTubeApi(api + "/extra"))
                throw new Exception("YouTube search or in-page watch origin");
            call.Request.Headers.Origin = "https://other.test";
            using var foreign = new HttpRequestMessage(HttpMethod.Post, ytSite.Url);
            await ytTransform.TransformRequestAsync(call, foreign, ytSite.Url, default);
            if (foreign.Headers.GetValues("Origin").Single() != "https://other.test")
                throw new Exception("Foreign origin mapped to the site");
        }
        Console.WriteLine("PASS: IP media documents, origin scoping, guest isolation and byte ranges.");
    }
}
