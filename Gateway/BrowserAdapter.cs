using System.Net.WebSockets;
using System.Text.Encodings.Web;
using Microsoft.Playwright;

namespace LocateDesk;

// The only website content sent to viewers is a stream of rendered frames.
// Each connection owns one tab, never the context, the desktop or a debug port.
internal sealed class BrowserAdapter(DeskState state, BrowserHost host, IWebHostEnvironment environment,
    IHostApplicationLifetime lifetime, ILogger<BrowserAdapter> log, VideoPool video) : ISiteAdapter
{
    internal const string KindName = "browser";
    public string Kind => KindName;
    private readonly Dictionary<string, int> _tabs = new();
    private readonly DisplayBudget _budget = new();
    private readonly string _version = Portal.AssetVersion(environment.WebRootPath, "assets/viewer.js",
        "assets/display-worker.js", "assets/app.css", "symbol.svg");

    public Task Preview(HttpContext c, string id, string? admin, bool local, CancellationToken stop)
    {
        var site = state.PreviewSite(id, admin, local);
        return Stream(c, site, Portal.Origin(c), null, admin, stop);
    }

    public async Task Serve(HttpContext c, Access access, Uri browserOrigin)
    {
        Portal.SecurityHeaders(c);
        if (access.Login == null || !access.Site.Browser || access.Site.OnDemand)
        {
            c.Response.StatusCode = 403;
            return;
        }
        if (c.Request.Path == "/.locatedesk/view")
        {
            await Stream(c, access.Site, browserOrigin, access, null, c.RequestAborted);
            return;
        }
        if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method))
        {
            c.Response.Headers.Allow = "GET, HEAD";
            c.Response.StatusCode = 405;
            return;
        }
        if (c.Request.Path.StartsWithSegments("/.locatedesk"))
        {
            var asset = c.Request.Path.Value switch
            {
                "/.locatedesk/app.js" => ("assets/viewer.js", "text/javascript"),
                "/.locatedesk/display-worker.js" => ("assets/display-worker.js", "text/javascript"),
                "/.locatedesk/app.css" => ("assets/app.css", "text/css"),
                "/.locatedesk/symbol.svg" => ("symbol.svg", "image/svg+xml"),
                _ => default
            };
            if (asset.Item1 == null) { c.Response.StatusCode = 404; return; }
            c.Response.ContentType = asset.Item2;
            // Only versioned, identical UI files can outlive a page. Nothing
            // from the session or the upstream document enters this cache.
            var h = c.Response.Headers;
            if (c.Request.Query["v"] == _version) h.CacheControl = "private, max-age=31536000, immutable";
            h.Vary = "Accept-Encoding";
            var file = environment.WebRootFileProvider.GetFileInfo(asset.Item1);
            if (c.Request.GetTypedHeaders().AcceptEncoding is { } encodings)
            {
                double best = 0;
                foreach (var encoding in encodings)
                {
                    var quality = encoding.Quality ?? 1;
                    if (quality < best || quality == 0) continue;
                    var br = encoding.Value.Equals("br", StringComparison.OrdinalIgnoreCase);
                    if (!br && (!encoding.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) || quality == best)) continue;
                    var variant = environment.WebRootFileProvider.GetFileInfo(asset.Item1 + (br ? ".br" : ".gz"));
                    if (!variant.Exists) continue;
                    best = quality;
                    file = variant;
                    h.ContentEncoding = br ? "br" : "gzip";
                }
            }
            c.Response.ContentLength = file.Length;
            if (!HttpMethods.IsHead(c.Request.Method)) await c.Response.SendFileAsync(file, c.RequestAborted);
            return;
        }

        // Start a short-lived blank page while the authorized viewer loads
        // its shell. Only a validated socket may navigate the page.
        if (SiteTransformer.IsDocument(c.Request) && !access.Revoked.IsCancellationRequested)
            access.Login.WarmTab();
        var encode = HtmlEncoder.Default;
        var site = access.Site;
        c.Response.ContentType = "text/html; charset=utf-8";
        await c.Response.WriteAsync($"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>{encode.Encode(site.Name)} · Shared access</title>
            <link rel="icon" href="/.locatedesk/symbol.svg?v={_version}">
            <link rel="stylesheet" href="/.locatedesk/app.css?v={_version}">
            <script type="module" src="/.locatedesk/app.js?v={_version}"></script></head>
            <body><div id="root" data-portal="{encode.Encode(Portal.Origin(c).AbsoluteUri)}"
              data-host="{encode.Encode(new Uri(site.Url).IdnHost)}" data-name="{encode.Encode(site.Name)}"></div></body></html>
            """, c.RequestAborted);
    }

    private async Task Stream(HttpContext c, Site site, Uri origin, Access? access, string? admin, CancellationToken stop)
    {
        if (c.Request.Headers.Origin != origin.GetLeftPart(UriPartial.Authority))
            throw new DeskError(403, "Open the website from LocateDesk.");
        if (!c.WebSockets.IsWebSocketRequest)
            throw new DeskError(400, "A browser connection is required.");
        var key = access?.Device ?? "admin";
        lock (_tabs)
        {
            if (_tabs.GetValueOrDefault(key) >= 6 || (access != null && _tabs.Values.Sum() >= 32))
                throw new DeskError(429, "Close an unused shared tab before opening another.");
            _tabs[key] = _tabs.GetValueOrDefault(key) + 1;
        }
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop,
            access?.Revoked ?? CancellationToken.None, lifetime.ApplicationStopping);
        var ct = connection.Token;
        using var monitor = access == null ? new Timer(_ =>
        {
            if (!state.PreviewCurrent(site, admin))
                try { connection.Cancel(); } catch (ObjectDisposedException) { }
        }, null, 1000, 1000) : null;
        WebSocket? socket = null;
        BrowserLogin? login = null;
        IPage? tab = null;
        bool published = false;
        try
        {
            if (access == null) _ = host.WarmBrowser(ct);
            socket = await c.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(20)
            });
            // Revocation must cut the wire even during a slow navigation.
            using var abort = ct.Register(static s => ((WebSocket)s!).Abort(), socket);
            var viewer = new BrowserView(socket, _budget, video, access?.Device, c.Connection.RemoteIpAddress);
            var opening = viewer.Open(site, access == null, ct);
            if (access?.Login is { } shared)
            {
                // An authenticated viewer can prepare an empty tab while
                // its initial viewport crosses the network. Never navigate
                // until the path is validated. The finally block also owns
                // the tab if the client disconnects during this handshake.
                async Task Prepare() => tab = await shared.NewTab();
                await Task.WhenAll(opening, Prepare());
            }
            var start = await opening;
            try { login = access?.Login ?? await host.Create(site, state, ct); }
            catch (Exception e) when (e is PlaywrightException or FileNotFoundException or System.ComponentModel.Win32Exception)
            {
                throw new DeskError(503, "Cannot start the server browser. Check Edge or Chrome and the complete LocateDesk installation.");
            }
            var setup = access == null;
            var checking = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // The optional check uses the same navigation boundary as a
                // real viewer. Only the initial, private sign-in can leave it.
                var privateSetup = setup && !checking;
                tab ??= await login.NewTab(privateSetup);
                var result = await viewer.Run(login, tab, privateSetup ? start : login.StartPage(start), setup, ct);
                if (!setup || result == BrowserView.Result.Closed) break;
                // Close every interactive setup page before another tab can
                // use the context. A check has exactly the viewer boundary.
                await login.FinishPreviewTab(tab, result == BrowserView.Result.Check);
                tab = null;
                if (result == BrowserView.Result.Check)
                {
                    checking = true;
                    await socket.SendAsync("checking"u8.ToArray(), WebSocketMessageType.Text, true, ct);
                    continue;
                }
                if (monitor != null) await monitor.DisposeAsync();
                ct.ThrowIfCancellationRequested();
                state.Publish(site, admin, Portal.Address(c), login);
                published = true;
                await socket.SendAsync("shared"u8.ToArray(), WebSocketMessageType.Text, true, ct);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                break;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException || ct.IsCancellationRequested) { }
        catch (Exception e) when (socket != null)
        {
            // Browser errors can include URLs and input. Never log their text.
            if (e is not DeskError) log.LogWarning("Shared browser failed for {Id} ({Type})", site.Id, e.GetType().Name);
            var reason = e is DeskError error ? error.Message : "Could not open the page. Check the website or sign in again on the server.";
            if (socket.State == WebSocketState.Open)
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, reason, ct); }
                catch (Exception closed) when (closed is WebSocketException or OperationCanceledException) { }
        }
        finally
        {
            socket?.Dispose();
            lock (_tabs) if (--_tabs[key] == 0) _tabs.Remove(key);
            if (tab != null) await BrowserLogin.CloseTab(tab);
            if (access == null && !published && login != null) await login.DisposeAsync();
        }
    }
}
