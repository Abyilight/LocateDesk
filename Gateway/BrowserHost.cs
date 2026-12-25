using Microsoft.Playwright;

namespace LocateDesk;

// One sandboxed browser process, a fresh non-persistent context per shortcut
// and one independent tab per viewer. No default profiles or storage exports.
internal sealed class BrowserHost(Hosting hosting, ArtemisDelivery? artemis = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private IPlaywright? _driver;
    private IBrowser? _browser;
    private BrowserEgress? _egress;
    private bool _disposed;

    // A failed speculative launch must not stop the gateway or a Standard
    // site. An actual request still gets a normal retry and its own error.
    internal async Task WarmBrowser(CancellationToken stop)
    {
        try { await Browser(stop); }
        catch (Exception e) when (e is PlaywrightException or DeskError or OperationCanceledException or
            IOException or ObjectDisposedException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException) { }
    }

    private async Task<IBrowser> Browser(CancellationToken stop)
    {
        await _gate.WaitAsync(stop);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_browser is { IsConnected: true }) return _browser;
            _egress ??= new BrowserEgress(hosting);
            _driver ??= await Playwright.CreateAsync();
            foreach (var channel in new[] { "msedge", "chrome" })
            {
                try
                {
                    _browser = await _driver.Chromium.LaunchAsync(new()
                    {
                        Channel = channel, Headless = true, ChromiumSandbox = true,
                        Proxy = _egress.Proxy, Timeout = 15000,
                        Args = ["--disable-extensions", "--disable-quic", "--disable-background-networking",
                            // Headless screen capture reads back every composited frame.
                            // Avoid a GPU readback queue on server/remote display drivers.
                            .. (hosting.BrowserGpuCompositing ? Array.Empty<string>() : ["--disable-gpu-compositing"]),
                            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
                            "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"]
                    });
                    return _browser;
                }
                catch (PlaywrightException) when (channel == "msedge") { }
            }
            throw new DeskError(503, "Install Edge or Chrome on the server to use shared access.");
        }
        finally { _gate.Release(); }
    }

    public async Task<BrowserLogin> Create(Site site, DeskState state, CancellationToken stop)
    {
        var optimize = ArtemisSite.Matches(new Uri(site.Url));
        if (optimize && artemis != null) _ = artemis.WarmSignIn(site.Id, stop);
        var browser = await Browser(stop);
        var context = await browser.NewContextAsync(new()
        {
            AcceptDownloads = false, ServiceWorkers = ServiceWorkerPolicy.Block,
            ViewportSize = new() { Width = 1280, Height = 720 }
        });
        try
        {
            var login = new BrowserLogin(context, site, hosting);
            var closed = new CancellationTokenSource();
            var browserStop = closed.Token;
            context.Close += (_, _) =>
            {
                login.Closed = true;
                closed.Cancel();
                closed.Dispose();
                state.BrowserClosed(site.Id, login);
            };
            if (optimize && artemis != null)
            {
                // A signed-in page can preload a different module graph than
                // /login. Start anonymous, allowlisted asset fills at response
                // headers instead of waiting for Chromium's individual routes.
                // Never copy document bytes, browser credentials or query data.
                context.Response += (_, response) =>
                {
                    if (browserStop.IsCancellationRequested || response.Status != 200 ||
                        response.Request is not { ResourceType: "document", Method: "GET" } ||
                        !BrowserLogin.WebUrl(response.Url, out var source) || !ArtemisSite.Matches(source) ||
                        !response.Headers.TryGetValue("link", out var links) ||
                        !response.Headers.TryGetValue("content-type", out var type) ||
                        !type.Split(';', 2)[0].Trim().Equals("text/html", StringComparison.OrdinalIgnoreCase)) return;
                    ArtemisSite.WarmHints(ArtemisSite.MapLinks([links]), artemis, site.Id, browserStop, includeFonts: true);
                };
            }
            await context.RouteAsync("**/*", async route =>
            {
                var request = route.Request;
                if (!BrowserLogin.WebUrl(request.Url, out var url))
                {
                    await route.AbortAsync("blockedbyclient");
                    return;
                }
                if (!login.Allows(request, url))
                {
                    // No upstream request. A 204 keeps the existing document
                    // and its form state instead of loading a network error.
                    if (login.KeepCurrentPage(request, url)) await route.FulfillAsync(new() { Status = 204 });
                    else await route.AbortAsync("blockedbyclient");
                    return;
                }
                if (hosting.TestSitesDirectory is { Length: > 0 } tests &&
                    url.Host is "shared.locatedesk.test" or "identity.locatedesk.test" or "app.locatedesk.test" or "artemis.locatedesk.test")
                {
                    var file = url.Host switch
                    {
                        "identity.locatedesk.test" => "identity.html",
                        "artemis.locatedesk.test" => "artemis.html",
                        _ => "shared.html"
                    };
                    await route.FulfillAsync(new() { Path = Path.Combine(tests, file), ContentType = "text/html" });
                    return;
                }
                if (optimize && artemis != null && ArtemisSite.Matches(url) &&
                    request.Method == "GET" && request.ResourceType is "script" or "stylesheet" or "image" or "font" &&
                    ArtemisDelivery.IsFile(url.PathAndQuery) && PublicAssets.PlainHeaders(request.Headers) &&
                    await artemis.Fetch(site.Id, url.AbsolutePath, browserStop) is { } fileData)
                {
                    await route.FulfillAsync(new()
                    {
                        ContentType = fileData.ContentType, BodyBytes = fileData.Body,
                        Headers = fileData.Policy == null ? null :
                            new Dictionary<string, string> { ["Content-Security-Policy"] = fileData.Policy }
                    });
                    return;
                }
                await route.ContinueAsync();
            });
            return login;
        }
        catch { await context.CloseAsync(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        // Wait for a concurrent warm-up before disposing its resources.
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            try { if (_browser is not null) await _browser.CloseAsync(); }
            catch (PlaywrightException) { }
            _driver?.Dispose();
            if (_egress != null) await _egress.DisposeAsync();
        }
        finally { _gate.Release(); }
    }
}
