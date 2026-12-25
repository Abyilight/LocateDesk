using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LocateDesk;
using Microsoft.AspNetCore.Http;

internal static class ArtemisTests
{
    private static readonly Uri Origin = new("https://artemis.ralota.com/");
    private static readonly Uri Lan = new("http://192.168.1.8:21001/");
    private static readonly Uri Local = new("http://web-test.localhost:5180/");
    private const string Policy = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'";
    private const string Page = """
        <html><head>
        <script src="https://artemis.ralota.com/build/assets/theme-script-new_1.js"></script>
        <link rel="stylesheet" href='//artemis.ralota.com/build/assets/app-2.css?v=1'>
        <script type="module" src="https://artemis.ralota.com:443/build/assets/app-2.js"></script>
        <link href="https://artemis.ralota.com.other.test/build/assets/not-ours.css">
        </head><body><script type="application/json">{"url":"https://artemis.ralota.com/build/assets/app-2.js","encryptHistory":true}</script>
        <div id="app"></div></body></html>
        """;

    private static DefaultHttpContext Context(Uri local, string method = "GET", bool inertia = false)
    {
        var ctx = new DefaultHttpContext();
        var request = ctx.Request;
        request.Method = method;
        request.Scheme = local.Scheme;
        request.Host = HostString.FromUriComponent(local);
        request.Path = "/login";
        request.Headers.Accept = "text/html, application/xhtml+xml";
        request.Headers.AcceptEncoding = "gzip, br";
        request.Headers.Cookie = "ld-grant-21001=private; unrelated=secret";
        if (inertia)
        {
            request.Headers["X-Inertia"] = "true";
            request.Headers["X-Requested-With"] = "XMLHttpRequest";
        }
        else if (!Hosting.IsIpPortal(local)) request.Headers["Sec-Fetch-Dest"] = "document";
        return ctx;
    }

    public static async Task Run()
    {
        foreach (var local in new[] { Lan, Local, new Uri("https://shortcut.desk.test/") })
        {
            var ctx = Context(local);
            var ip = Hosting.IsIpPortal(local);
            var jar = ip ? new CookieContainer() : null;
            var site = new SiteTransformer(new Uri(Origin, "login"), local, null, local == Local, jar);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Origin, "login"));
            await site.TransformRequestAsync(ctx, request, Origin.AbsoluteUri, default);
            if (request.Headers.AcceptEncoding.ToString() != "gzip") throw new Exception("Unsupported document encoding");
            using var response = new HttpResponseMessage { RequestMessage = request };
            if (ip)
            {
                using var output = new MemoryStream();
                using (var gzip = new GZipStream(output, CompressionMode.Compress, true))
                    gzip.Write(Encoding.UTF8.GetBytes(Page));
                response.Content = new ByteArrayContent(output.ToArray());
                response.Content.Headers.ContentEncoding.Add("gzip");
                response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/html; charset=UTF-8");
            }
            else response.Content = new StringContent(Page, Encoding.UTF8, "text/html");
            response.Headers.Add("Content-Security-Policy", Policy);
            response.Headers.Add("Link", "<https://artemis.ralota.com/build/assets/app-2.js>; rel=modulepreload, <https://other.test/a>; rel=preload");
            response.Headers.Add("Link", "<https://artemis.ralota.com/build/assets/font.woff2>; rel=preload; as=font");
            response.Headers.ETag = new EntityTagHeaderValue("\"original\"");
            response.Headers.Add("Set-Cookie", "XSRF-TOKEN=ab%2Bc%3D; Path=/; Secure; SameSite=Lax");
            response.Headers.Add("Set-Cookie", "artemis-session=demo; Path=/; Secure; HttpOnly; SameSite=Lax");
            if (!await site.TransformResponseAsync(ctx, response, default)) throw new Exception("Artemis document dropped");
            var headers = ctx.Response.Headers;
            var links = headers.Link.ToString();
            using var input = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(ip ? new GZipStream(input, CompressionMode.Decompress) : input);
            var markup = await reader.ReadToEndAsync();
            if (!markup.Contains("src=\"/build/assets/app-2.js\"") || !markup.Contains("href='/build/assets/app-2.css?v=1'") ||
                !markup.Contains("src=\"/build/assets/theme-script-new_1.js\"") || !markup.Contains("artemis.ralota.com.other.test") ||
                markup[markup.IndexOf("</head>")..] != Page[Page.IndexOf("</head>")..] ||
                !links.StartsWith("</build/assets/theme-script-new_1.js>") || !links.Contains("</build/assets/app-2.js>") ||
                !links.Contains("</build/assets/font.woff2>") || !links.Contains("<https://other.test/a>") ||
                !headers.ContentSecurityPolicy.Contains(Policy) || headers.ETag.Count != 0 || headers.CacheControl != "private, no-store" ||
                headers.ContentEncoding.ToString() != (ip ? "gzip" : "") || headers.SetCookie.Count != (ip ? 0 : 2))
                throw new Exception("Artemis document, Link, policy or cookie isolation failed");
            if (ip) await CheckForms(site);
        }

        var normal = new SiteTransformer(Origin, Lan, null, true, new CookieContainer());
        foreach (var reason in new[] { "other", "shared", "inertia", "json", "attachment", "no-transform", "partial" })
        {
            var site = reason switch
            {
                "other" => new SiteTransformer(new Uri("https://artemis.ralota.com.other.test/"), Lan, null, true, null),
                "shared" => new SiteTransformer(Origin, Lan, "token", false, null),
                _ => normal
            };
            var ctx = Context(Lan, inertia: reason == "inertia");
            using var response = new HttpResponseMessage
            {
                Content = new StringContent(Page, Encoding.UTF8, reason == "json" ? "application/json" : "text/html")
            };
            if (reason == "attachment") response.Content.Headers.ContentDisposition = new("attachment");
            if (reason == "no-transform") response.Headers.CacheControl = new() { NoTransform = true };
            if (reason == "partial") response.StatusCode = HttpStatusCode.PartialContent;
            var original = response.Content;
            await site.TransformResponseAsync(ctx, response, default);
            if (response.Content != original) throw new Exception("Artemis changed excluded content: " + reason);
        }

        var visit = Context(Lan, inertia: true);
        visit.Request.QueryString = new("?next=a%20b");
        if (!ArtemisSite.TryFullVisit(visit, Lan) || visit.Response.StatusCode != 409 ||
            visit.Response.Headers["X-Inertia-Location"] != Lan + "login?next=a%20b" ||
            ArtemisSite.TryFullVisit(Context(Local, inertia: true), Local) ||
            ArtemisSite.TryFullVisit(Context(Lan, inertia: true), new Uri("http://127.0.0.1:21000/")) ||
            ArtemisSite.TryFullVisit(Context(Lan, "POST", true), Lan) || ArtemisSite.TryFullVisit(Context(Lan), Lan))
            throw new Exception("Artemis full navigation scope changed");
        visit.Request.Headers["X-Inertia-Partial-Component"] = "auth/Login";
        if (ArtemisSite.TryFullVisit(visit, Lan)) throw new Exception("Partial data visit turned into a navigation");
        visit.Response.Headers["X-Inertia-Location"] = Origin + "next?a=2#section";
        ArtemisSite.MapLocation(visit.Response.Headers, Lan);
        if (visit.Response.Headers["X-Inertia-Location"] != Lan + "next?a=2#section") throw new Exception("Inertia lost its grant");
        const string foreign = "https://artemis.ralota.com.other.test/next";
        visit.Response.Headers["X-Inertia-Location"] = foreign;
        ArtemisSite.MapLocation(visit.Response.Headers, Lan);
        if (visit.Response.Headers["X-Inertia-Location"] != foreign) throw new Exception("Mapped an external redirect");
        Console.WriteLine("PASS: Artemis documents, same-origin assets, CSP, LAN navigation and isolated form headers.");
        await CheckDelivery();
        await CheckPacing();
    }

    private sealed class DelayedHtml(Task release) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await release.WaitAsync(TimeSpan.FromSeconds(2));
            await stream.WriteAsync(Encoding.UTF8.GetBytes(Page));
        }
    }

    private sealed class AssetServer : HttpMessageHandler
    {
        public int Calls;
        public int Heads;
        public string? Exclusion;
        public Task Hold = Task.CompletedTask;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (request.Method == HttpMethod.Head)
            {
                if (request.RequestUri != new Uri(Origin, "login") || request.Headers.Any() || request.Content != null)
                    throw new Exception("Speculative request was not an anonymous HEAD of the public login");
                Interlocked.Increment(ref Heads);
                var hints = new HttpResponseMessage { Content = new StringContent("", Encoding.UTF8, "text/html") };
                hints.Headers.Add("Set-Cookie", "ignored=1; Secure");
                hints.Headers.Add("Link", "<https://artemis.ralota.com/build/assets/app-12345678.js>; rel=modulepreload, " +
                    "<https://other.test/build/assets/other-12345678.js>; rel=preload, " +
                    "</build/assets/token-12345678.js?secret=x>; rel=preload, </login>; rel=preload");
                return hints;
            }
            Interlocked.Increment(ref Calls);
            if (request.Method != HttpMethod.Get || !ArtemisSite.Matches(request.RequestUri!) ||
                request.Headers.Any(h => h.Key != "Accept-Encoding") || request.Content != null)
                throw new Exception("Static fill carried a browser header, body, or another destination");
            await Hold.WaitAsync(cancel);
            using var bytes = new MemoryStream();
            using (var gzip = new GZipStream(bytes, CompressionMode.Compress, true)) gzip.Write("sample"u8);
            var response = new HttpResponseMessage { Content = new ByteArrayContent(bytes.ToArray()) };
            var c = response.Content.Headers;
            var h = response.Headers;
            c.ContentType = new("text/javascript");
            c.ContentEncoding.Add("gzip");
            c.LastModified = DateTimeOffset.UtcNow.AddDays(-10);
            h.ETag = new("\"demo\"");
            h.Date = DateTimeOffset.UtcNow;
            h.Vary.Add("Accept-Encoding");
            h.Add("Content-Security-Policy", Policy);
            switch (Exclusion)
            {
                case "private": case "no-cache": case "no-store": case "no-transform":
                    h.CacheControl = CacheControlHeaderValue.Parse(Exclusion + ", max-age=60"); break;
                case "session": h.Add("Set-Cookie", "test=1; Secure; HttpOnly"); break;
                case "vary": h.Vary.Add("Cookie"); break;
                case "type": c.ContentType = new("text/html"); break;
                case "redirect": h.Location = Origin; break;
                case "download": c.ContentDisposition = new("attachment"); break;
                case "expired": c.Expires = DateTimeOffset.UtcNow.AddDays(-1); break;
                case "validator": h.ETag = null; break;
                case "partial": response.StatusCode = HttpStatusCode.PartialContent; break;
                case "large": c.ContentLength = 3 * 1024 * 1024; break;
                case "stale": h.CacheControl = CacheControlHeaderValue.Parse("public, max-age=120, s-maxage=10");
                    h.Age = TimeSpan.FromSeconds(15); break;
                case "error": throw new HttpRequestException("offline fixture");
            }
            return response;
        }
    }

    // Synthetic page.route handles every navigation and subresource. Only
    // the fake HTTP handler can receive the anonymous preload requests.
    internal static async Task CheckBrowserPreloads(Hosting hosting, DeskState state)
    {
        var server = new AssetServer();
        using var delivery = new ArtemisDelivery(new HttpMessageInvoker(server));
        await using var host = new BrowserHost(hosting, delivery);
        await host.WarmBrowser(default);
        if (server.Calls != 0 || server.Heads != 0) throw new Exception("Browser startup visited a site");
        var site = new Site("app", "Offline fixture", Origin.AbsoluteUri, true, null);
        await using var login = await host.Create(site, state, default);
        var page = await login.NewTab();
        const string module = "/build/assets/quotes-12345678.js";
        await page.RouteAsync("**/*", r => r.Request.ResourceType != "document"
            ? r.AbortAsync() : r.FulfillAsync(new()
            {
                Body = "<html>offline</html>", ContentType = "text/html; charset=utf-8",
                Headers = new Dictionary<string, string>
                {
                    ["Link"] = $"<{Origin.GetLeftPart(UriPartial.Authority)}{module}>; rel=modulepreload, " +
                        "<https://other.test/build/assets/foreign-12345678.js>; rel=preload, " +
                        "</build/assets/token-12345678.js?private>; rel=preload, </login>; rel=preload"
                }
            }));
        await page.GotoAsync(Origin.AbsoluteUri);
        if (server.Heads != 1 || server.Calls != 2 || await delivery.Fetch(site.Id, module, default) == null ||
            server.Calls != 2) throw new Exception("Browser preload missed a public hint or widened its scope");
        await page.ReloadAsync();
        if (server.Heads != 1 || server.Calls != 2) throw new Exception("Browser reload re-fetched warm resources");
        Console.WriteLine("PASS: no startup requests, browser document hints warm scoped modules once, no login replay.");
    }

    private static async Task CheckDelivery()
    {
        const string path = "/build/assets/app-aBc_7Zx-.js";
        var server = new AssetServer();
        using var delivery = new ArtemisDelivery(new HttpMessageInvoker(server));
        var ctx = Context(Lan);
        ctx.Request.Path = path;
        ctx.Request.Headers.Accept = "*/*";
        if (!ArtemisDelivery.Candidate(ctx.Request)) throw new Exception("Vite asset missed");
        ctx.Request.QueryString = new("?version=1");
        if (ArtemisDelivery.Candidate(ctx.Request)) throw new Exception("Query treated as static");
        ctx.Request.QueryString = default;
        ctx.Request.Method = "POST";
        if (ArtemisDelivery.Candidate(ctx.Request)) throw new Exception("Form treated as static");
        ctx.Request.Method = "GET";
        ctx.Request.ContentLength = 32;
        if (ArtemisDelivery.Candidate(ctx.Request)) throw new Exception("Request body treated as static");
        ctx.Request.ContentLength = null;
        foreach (var name in new[] { "Authorization", "X-Inertia", "If-None-Match", "Range", "Cache-Control", "X-Custom" })
        {
            ctx.Request.Headers[name] = "test";
            if (ArtemisDelivery.Candidate(ctx.Request)) throw new Exception("Custom header treated as anonymous");
            ctx.Request.Headers.Remove(name);
        }
        foreach (var other in new[] { "/login", "/pay-for-short", "//other.test/build/assets/app-12345678.js",
            "/build/assets/app.js", path + "?version=3", path + "/file", path + ".map", "/assets/private.png",
            "/build/assets/../x-12345678.js", "/build/assets/user-12345678.json" })
            if (await delivery.Fetch("first", other, default) != null || server.Calls != 0) throw new Exception("Invalid warm path");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Hold = gate.Task;
        var pageReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var document = new HttpResponseMessage { Content = new DelayedHtml(pageReady.Task) };
        document.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
        document.Headers.Add("Link", $"<{Origin.AbsoluteUri.TrimEnd('/')}{path}>; rel=modulepreload, <https://other.test{path}>; rel=preload");
        document.Headers.CacheControl = new CacheControlHeaderValue { NoTransform = true };
        await ArtemisSite.RewriteAsync(document, default, delivery, "first");
        if (server.Calls != 0) throw new Exception("Preloaded a non-transformable document");
        document.Headers.CacheControl = null;
        var rewrite = ArtemisSite.RewriteAsync(document, default, delivery, "first");
        if (rewrite.IsCompleted || server.Calls != 1) throw new Exception("Preload waited for the full HTML body");
        pageReady.SetResult();
        await rewrite.WaitAsync(TimeSpan.FromSeconds(2));
        if (server.Calls != 1) throw new Exception("Warmup did not start exactly one anonymous fill");
        var tasks = Enumerable.Range(0, 20).Select(_ => delivery.Fetch("first", path, default)).ToArray();
        gate.SetResult();
        var files = await Task.WhenAll(tasks);
        var file = files[0] ?? throw new Exception("No static response");
        if (files.Distinct().Count() != 1 || server.Calls != 1 || file.Policy != Policy ||
            !file.Body.AsSpan().SequenceEqual("sample"u8) || file.Gzip == null || file.Until > DateTimeOffset.UtcNow.AddHours(1))
            throw new Exception("Static body, isolation, coalescing or freshness");
        ctx.Response.Body = new MemoryStream();
        await file.Write(ctx);
        if (ctx.Response.Headers.ContentEncoding != "gzip" || ctx.Response.Headers.SetCookie.Count != 0 ||
            ctx.Response.Body.Length != file.Gzip.Length || !ctx.Response.Headers.ContentSecurityPolicy.Contains(Policy))
            throw new Exception("Compressed anonymous delivery");
        var plain = Context(Lan);
        plain.Request.Headers.AcceptEncoding = "gzip;q=0";
        plain.Response.Body = new MemoryStream();
        await file.Write(plain);
        if (plain.Response.Headers.ContentEncoding.Count != 0 || plain.Response.Body.Length != 6)
            throw new Exception("Incorrect identity response");
        if (await delivery.Fetch("first", path, default) != file || server.Calls != 1 ||
            await delivery.Fetch("second", path, default) == null || server.Calls != 2)
            throw new Exception("Shortcut cache overlap");
        foreach (var excluded in new[] { "no-cache", "no-store", "no-transform", "private", "session", "vary", "type",
            "redirect", "download", "expired", "validator", "partial", "large", "stale", "error" })
        {
            server.Exclusion = excluded;
            if (await delivery.Fetch("other", path, default) != null) throw new Exception("Cached " + excluded);
        }
        server.Exclusion = null;
        using var revoked = new CancellationTokenSource();
        server.Hold = Task.Delay(15000, revoked.Token);
        var canceled = delivery.Fetch("other", path, revoked.Token);
        revoked.Cancel();
        if (await canceled.WaitAsync(TimeSpan.FromSeconds(1)) != null) throw new Exception("Published a canceled fill");
        server.Hold = Task.CompletedTask;
        if (await delivery.Fetch("other", path, default) == null) throw new Exception("Failed asset poisoned future hits");
        // A cold page can announce a full batch of fonts and modules ahead
        // of its parser-blocking script. Keep the latter off that queue.
        var batch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Hold = batch.Task;
        var before = server.Calls;
        var modules = Enumerable.Range(0, 17)
            .Select(i => delivery.Fetch("cold", $"/build/assets/module{i}-12345678.js", default)).ToArray();
        if (server.Calls - before != 16) throw new Exception("Unbounded or serialized module preload batch");
        var theme = delivery.Fetch("cold", "/build/assets/theme-script-12345678.js", default);
        if (server.Calls - before != 17) throw new Exception("Theme script queued behind module preloads");
        batch.SetResult();
        await Task.WhenAll(modules).WaitAsync(TimeSpan.FromSeconds(2));
        if (await theme == null || server.Calls - before != 18) throw new Exception("Cold asset queue did not drain");
        before = server.Calls;
        await delivery.WarmSignIn("launch", revoked.Token);
        await delivery.WarmSignIn("launch", default);
        if (server.Heads != 1 || server.Calls != before + 1 ||
            await delivery.Fetch("launch", "/build/assets/app-12345678.js", default) == null ||
            server.Calls != before + 1) throw new Exception("Private setup warmup leaked scope or missed the public script");
        Console.WriteLine("PASS: anonymous Artemis Vite warmup, 20-way coalescing, gzip, private exclusions, cancellation and recovery.");
    }

    private static async Task CheckPacing()
    {
        var flow = new BrowserFrames();
        if (!flow.Select("auto", false, 125) || flow.Capture.Width != 896 ||
            !flow.Select("sharp", true) || flow.Capture != BrowserFrames.Sharp)
            throw new Exception("Initial adaptive quality or manual override failed");
        flow.Begin();
        flow.Sent(); flow.Sent();
        var wait = flow.Ready(default).AsTask();
        flow.Painted(99, 1); flow.Painted(0, 1);
        if (wait.IsCompleted || flow.PaintedView != 0) throw new Exception("Advanced on an invalid paint acknowledgement");
        flow.Painted(2, 4);
        flow.Painted(1, 3);
        if (flow.PaintedView != 4) throw new Exception("Old paint restored an obsolete input target");
        if (!await wait.WaitAsync(TimeSpan.FromSeconds(1))) throw new Exception("Cumulative paint ignored");
        flow.Hide(true);
        var paused = flow.Ready(default).AsTask();
        if (paused.IsCompleted) throw new Exception("Continued sending a hidden stream");
        flow.Hide(false);
        if (!await paused.WaitAsync(TimeSpan.FromSeconds(1))) throw new Exception("Did not resume");
        flow.Select("saver", false);
        flow.Sent();
        var held = flow.Ready(default).AsTask();
        if (held.IsCompleted) throw new Exception("Overfilled a data saver connection");
        flow.Interacting(pending: true, feedback: false);
        if (held.IsCompleted) throw new Exception("Pointer motion consumed the feedback slot");
        flow.Painted(3);
        if (flow.PaintedView != 0) throw new Exception("Dropped frame retained an input target");
        if (!await held.WaitAsync(TimeSpan.FromSeconds(1))) throw new Exception("Saver ACK did not unblock");
        flow.Sent();
        await Task.Delay(10);
        flow.Painted(4);
        flow.Sent();
        flow.Interacting(pending: true, feedback: true);
        if (!await flow.Ready(default).AsTask().WaitAsync(TimeSpan.FromSeconds(1)))
            throw new Exception("Explicit input lost its feedback slot");
        flow.Sent();
        flow.Interacting(pending: true, feedback: true);
        var capped = flow.Ready(default).AsTask();
        if (capped.IsCompleted) throw new Exception("Input exceeded the two-frame hard limit");
        flow.End();
        if (await capped.WaitAsync(TimeSpan.FromSeconds(1))) throw new Exception("Sent after close");
        flow.Begin();
        flow.Sent(4000);
        if (!await flow.Ready(default).AsTask().WaitAsync(TimeSpan.FromSeconds(1)))
            throw new Exception("Loading screen blocked the initial content");
        flow.Sent(4000);
        var full = flow.Ready(default);
        if (full.IsCompleted) throw new Exception("Loading screen bypassed the hard limit");
        flow.End();
        if (await full) throw new Exception("Screen sent after cancellation");
        foreach (bool saveData in new[] { true, false })
        {
            var viewer = new BrowserFrames();
            viewer.Select("auto", saveData, 80);
            viewer.Begin();
            if (!viewer.Capture.Reduced) throw new Exception("Ignored the initial handshake");
            for (int i = 1; i <= 10; i++) { viewer.Sent(); viewer.Painted(i); }
            if (viewer.Capture.Reduced != saveData)
                throw new Exception("Conflated a slow handshake with explicit data saving");
        }
        Console.WriteLine("PASS: bounded shared display backlog, fast startup, cumulative ACKs, pause, resume and disconnect.");
    }

    // Synthetic requests only; no credentials or form submissions to an external site.
    private static async Task CheckForms(SiteTransformer site)
    {
        foreach (var kind in new[] { "same", "foreign", "missing", "ordinary", "provided" })
        {
            var ctx = Context(Lan, "POST", kind != "ordinary");
            if (kind != "missing") ctx.Request.Headers.Origin = kind == "foreign" ? "https://other.test" : Lan.GetLeftPart(UriPartial.Authority);
            ctx.Request.Headers.Referer = Lan + "login";
            if (kind == "provided") ctx.Request.Headers["X-XSRF-TOKEN"] = "client";
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Origin, "login"));
            await site.TransformRequestAsync(ctx, request, Origin.AbsoluteUri, default);
            var token = request.Headers.TryGetValues("X-XSRF-TOKEN", out var values) ? values.Single() : null;
            if (token != (kind == "same" ? "ab+c=" : kind == "provided" ? "client" : null) ||
                request.Headers.GetValues("Cookie").Single().Contains("private") ||
                kind == "same" && (request.Headers.GetValues("Origin").Single() != Origin.GetLeftPart(UriPartial.Authority) ||
                    request.Headers.Referrer != new Uri(Origin, "login")))
                throw new Exception("Artemis form header isolation failed: " + kind);
        }
    }
}
