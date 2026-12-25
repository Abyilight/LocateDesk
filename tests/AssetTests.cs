using System.Net;
using System.Net.Http.Headers;
using LocateDesk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class AssetTests
{
    public static async Task Run()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddOutputCache(PublicAssets.Configure);
        await using var app = builder.Build();
        var pipeline = PublicAssets.Pipeline(app.Services);
        var bundles = PublicAssets.Pipeline(app.Services, largeFiles: true);
        var site = Destinations.WebSite("https://example.test/", new Hosting());
        var local = new Uri("http://192.168.39.190:21000");
        const string cacheable = "public, immutable, max-age=600";
        var calls = 0;
        async Task<string> Send(string path, string query = "", string encoding = "gzip", string? id = null,
            string mime = "text/javascript", string cache = cacheable, string? extra = null, Task? hold = null)
        {
            var c = new DefaultHttpContext { RequestServices = app.Services };
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = HostString.FromUriComponent(local);
            c.Request.Path = path;
            c.Request.QueryString = new QueryString(query);
            c.Request.Headers.Accept = "*/*";
            c.Request.Headers.AcceptEncoding = encoding;
            c.Request.Headers.Cookie = $"ld-grant-21000={Guid.NewGuid()}";
            var current = site with { Id = id ?? site.Id };
            var access = new Access(current, CancellationToken.None, "device", new CookieContainer());
            var file = PublicAssets.Candidate(c.Request, access) ?? throw new Exception("Static request bypassed cache");
            using var output = new MemoryStream();
            c.Response.Body = output;
            c.Features.Set(new PublicAssets.Fetch(current.Id, async () =>
            {
                var number = Interlocked.Increment(ref calls);
                if (hold != null) await hold;
                var transformer = new SiteTransformer(new Uri(site.Url), local, null, true, access.UpstreamCookies);
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(site.Url), path + query));
                using var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
                response.Headers.CacheControl = CacheControlHeaderValue.Parse(cache);
                response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
                if (extra == "cookie") request.Headers.Add("Cookie", "pref=1");
                if (extra == "set") response.Headers.Add("Set-Cookie", "pref=2; Path=/");
                if (extra == "vary") response.Headers.Vary.Add("X-Account");
                if (extra == "expired") response.Headers.Age = TimeSpan.FromMinutes(11);
                if (extra == "aged")
                {
                    response.Headers.Age = TimeSpan.FromSeconds(45000);
                    response.Headers.Date = DateTimeOffset.UtcNow.AddHours(-8);
                    response.Content.Headers.Expires = DateTimeOffset.UtcNow.AddDays(1);
                }
                if (extra == "old-date") response.Headers.Date = DateTimeOffset.UtcNow.AddMinutes(-11);
                if (extra == "download") response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment");
                await transformer.TransformResponseAsync(c, response, CancellationToken.None);
                if (extra is "cookie" or "set" or "expired" or "old-date" or "zero" or "download" ||
                    mime is "text/html" or "application/json" || cache.StartsWith("private", StringComparison.Ordinal))
                    if (c.Response.Headers.CacheControl != "private, no-store") throw new Exception("Private browser cache failure");
                if (extra == "aged")
                {
                    var headers = c.Response.Headers;
                    var expected = file == PublicAssets.FileKind.Fingerprinted ? 3600 : 300;
                    if (headers.CacheControl != $"private, max-age={expected}" || headers.Age.Count != 0 ||
                        headers.Expires.Count != 0 || DateTimeOffset.Parse(headers.Date.ToString()) < DateTimeOffset.UtcNow.AddSeconds(-5))
                        throw new Exception("CDN age was not rebased after the local freshness cap.");
                }
                await c.Response.WriteAsync(number.ToString());
            }, file));
            await (file == PublicAssets.FileKind.Fingerprinted ? bundles : pipeline)(c);
            return System.Text.Encoding.UTF8.GetString(output.ToArray());
        }

        var first = await Send("/app.js", "?v=1");
        if (first != "1" || await Send("/app.js", "?v=1") != first || calls != 1 ||
            await Send("/app.js", "?v=2") == first || await Send("/app.js", "?v=1", "br") == first ||
            await Send("/App.js", "?v=1") == first || await Send("/app.js", "?v=1", id: "web-another") == first)
            throw new Exception("Public asset reuse or key isolation failed");
        foreach (var (kind, mime, cache) in new[] {
            ("cookie", "text/css", cacheable), ("set", "text/css", cacheable), ("vary", "text/css", cacheable),
            ("expired", "image/png", cacheable), ("page", "text/html", cacheable), ("api", "application/json", cacheable),
            ("session", "text/css", "private, immutable, max-age=90"), ("mutable", "text/css", "public, max-age=90"),
            ("old-date", "text/css", cacheable), ("download", "text/css", cacheable),
            ("no-store", "text/css", "public, immutable, no-store, max-age=600"),
            ("no-cache", "text/css", "public, immutable, no-cache, max-age=600"),
            ("zero", "text/css", "public, immutable, max-age=90, s-maxage=0") })
        {
            Task<string> Fetch() => Send("/" + kind + ".css", mime: mime, cache: cache, extra: kind);
            if (await Fetch() == await Fetch()) throw new Exception("Reused ineligible response: " + kind);
            if (kind == "mutable") continue;
            Task<string> Versioned() => Send("/" + kind + ".ce8af987.css", mime: mime, cache: cache, extra: kind);
            if (await Versioned() == await Versioned()) throw new Exception("Versioned path overrode exclusion: " + kind);
        }
        const string aged = "public, max-age=86400";
        await Send("/site.css", mime: "text/css", cache: aged, extra: "aged");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = calls;
        var burst = Enumerable.Range(0, 12).Select(_ =>
            Send("/dist/main.AB902ACD.min.js", cache: aged, extra: "aged", hold: held.Task)).ToArray();
        held.SetResult();
        var replies = await Task.WhenAll(burst).WaitAsync(TimeSpan.FromSeconds(5));
        if (calls != before + 1 || replies.Distinct().Count() != 1)
            throw new Exception("Duplicate concurrent upstream fills for one public bundle.");
        if (await Send("/dist/main.AB902ACD.min.js", cache: aged, encoding: "br") == replies[0] ||
            await Send("/dist/main.AB902ACD.min.js", cache: aged, id: "web-other") == replies[0])
            throw new Exception("Versioned cache crossed encoding or site.");

        foreach (var path in new[] { "/assets/app-DXAkU_9z.js", "/dist/main.cedd9301.chunk.js" })
        {
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initial = calls;
            var jobs = Enumerable.Range(0, 12).Select(_ => Send(path, hold: pending.Task)).ToArray();
            pending.SetResult();
            var answers = await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(5));
            if (calls != initial + 1 || answers.Distinct().Count() != 1)
                throw new Exception("Duplicate concurrent immutable bundle fill: " + path);
            // A filename is not proof that the resource is public or immutable.
            foreach (var reason in new[] { "cookie", "set", "vary", "mutable", "mime", "private", "api" })
            {
                var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var results = Enumerable.Range(0, 3).Select(_ => Send(path.Insert(path.LastIndexOf('/') + 1, reason + "-"),
                    extra: reason, hold: blocked.Task,
                    cache: reason switch { "mutable" => aged, "private" => "private, immutable, max-age=600", _ => cacheable },
                    mime: reason switch { "mime" => "image/png", "api" => "application/json", _ => "text/javascript" })).ToArray();
                blocked.SetResult();
                if ((await Task.WhenAll(results).WaitAsync(TimeSpan.FromSeconds(5))).Distinct().Count() != results.Length)
                    throw new Exception("Incorrectly reused native bundle: " + reason);
            }
        }

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var personal = Enumerable.Range(0, 4).Select(_ =>
            Send("/dist/private-3a432abc.js", extra: "set", hold: paused.Task)).ToArray();
        paused.SetResult();
        if ((await Task.WhenAll(personal).WaitAsync(TimeSpan.FromSeconds(5))).Distinct().Count() != personal.Length)
            throw new Exception("Concurrent fills served another client's private response.");
        using var nearExpiry = new HttpResponseMessage(HttpStatusCode.OK);
        nearExpiry.Headers.Age = TimeSpan.FromSeconds(420);
        nearExpiry.Headers.CacheControl = CacheControlHeaderValue.Parse("public, s-maxage=430, max-age=900");
        if (PublicAssets.Lifetime(nearExpiry, TimeSpan.FromSeconds(900), true) != TimeSpan.FromSeconds(10))
            throw new Exception("Local cache extended the remaining upstream freshness.");

        var req = new DefaultHttpContext().Request;
        req.Method = "GET";
        req.Path = "/app.js";
        var jar = new CookieContainer();
        var free = new Access(site, CancellationToken.None, "device", jar);
        foreach (var path in new[] { "/app.12abcdef.css", "/build/lib-12345ACF.mjs", "/a_1abbcdef.woff2" })
        {
            req.Path = path;
            if (PublicAssets.Candidate(req, free) != PublicAssets.FileKind.Fingerprinted)
                throw new Exception("Missed fingerprint: " + path);
        }
        foreach (var path in new[] { "/ab239eff/app.js", "/app.abcdefg1.js", "/app.deadcafe.js.map", "/file.1234567.png" })
        {
            req.Path = path;
            if (PublicAssets.Candidate(req, free) == PublicAssets.FileKind.Fingerprinted)
                throw new Exception("False fingerprint: " + path);
        }
        foreach (var path in new[] { "/api/user", "/status.json", "/video.mp4", "/file.zip", "/live" })
        {
            req.Path = path;
            req.Headers.Accept = "*/*";
            if (PublicAssets.Candidate(req, free) != null) throw new Exception("Non-asset entered output cache: " + path);
        }
        req.Path = "/app.12abcdef.css";
        req.QueryString = new QueryString("?v=1234");
        if (PublicAssets.Candidate(req, free) != PublicAssets.FileKind.Generic)
            throw new Exception("Query-dependent asset classified as versioned");
        req.QueryString = QueryString.Empty;
        req.Headers.Accept = "text/event-stream";
        void Bypass(Access access)
        {
            if (PublicAssets.Candidate(req, access) != null) throw new Exception("Unsafe cache lookup");
        }
        Bypass(free);
        req.Headers.Clear();
        req.Path = "/api/app-DXAkU_9z.js";
        if (PublicAssets.Candidate(req, free) == PublicAssets.FileKind.Bundle)
            throw new Exception("Dynamic route entered bundle coalescing");
        req.Path = "/assets/app-DXAkU_9z.js";
        if (PublicAssets.Candidate(req, free) != PublicAssets.FileKind.Bundle)
            throw new Exception("Missed immutable bundle candidate");
        foreach (var path in new[] { "/app.12abcdef.css", "/assets/app-DXAkU_9z.js" })
        {
            req.Path = path;
            Bypass(free with { Site = site with { SealedToken = "test" } });
            Bypass(free with { Site = site with { Id = "shortcut" } });
            foreach (var header in new[] { "Authorization", "X-API-Key", "If-None-Match", "Cache-Control", "Range" })
            {
                req.Headers[header] = "test";
                Bypass(free);
                req.Headers.Clear();
            }
            req.QueryString = new QueryString("?token=test");
            Bypass(free);
            req.QueryString = QueryString.Empty;
            var withCookie = new CookieContainer();
            withCookie.SetCookies(new Uri(site.Url), "pref=1; Path=/");
            Bypass(free with { UpstreamCookies = withCookie });
        }
        var domain = new Uri("https://app.locatedesk.test/");
        var browser = new DefaultHttpContext();
        browser.Request.Method = "GET";
        browser.Request.Headers.Cookie = new[] { "ld-admin=secret; dark=1; __HOST-LD-grant=secret", "LD-device=secret; id=a=b; bad" };
        using var outbound = new HttpRequestMessage(HttpMethod.Get, site.Url);
        var filter = new SiteTransformer(new Uri(site.Url), domain, null, true, null);
        await filter.TransformRequestAsync(browser, outbound, site.Url, CancellationToken.None);
        if (outbound.Headers.GetValues("Cookie").Single() != "dark=1; id=a=b")
            throw new Exception("Reserved or malformed browser cookies crossed to the site.");
        Console.WriteLine("PASS: asset freshness, concurrent fills, stream bypass, private exclusions and cookie isolation.");
    }
}
