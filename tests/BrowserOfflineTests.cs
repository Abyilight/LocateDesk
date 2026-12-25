using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using LocateDesk;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Playwright;

internal static class BrowserOfflineTests
{
    private const string Origin = "https://app.invalid/";

    public static async Task Run(string directory)
    {
        var hosting = new Hosting { DataDirectory = directory, TestSitesDirectory = null, EnableDiscovery = false };
        using var db = new Database(hosting);
        var state = new DeskState(db, hosting, new EphemeralDataProtectionProvider());
        const string admin = "127.0.0.1";
        foreach (var suffix in new[] { "123", "0x01", "09", "0XfE" })
        {
            try
            {
                state.EditSite("new", new("create", "Bad", "https://example." + suffix, null), admin, true);
                throw new Exception("Accepted a DNS name that the browser treats as IPv4.");
            }
            catch (DeskError e) when (e.Status == 400) { }
        }
        Destinations.ValidateUrl("https://bücher.example/", hosting);
        Console.WriteLine("PASS: browser-compatible shortcut host validation.");

        using var driver = await Playwright.CreateAsync();
        await using var browser = await driver.Chromium.LaunchAsync(new()
        {
            Channel = Environment.GetEnvironmentVariable("LD_TEST_BROWSER") ?? "chrome",
            Args = ["--disable-background-networking", "--host-resolver-rules=MAP * ~NOTFOUND", "--no-proxy-server"]
        });
        await using var context = await browser.NewContextAsync(new() { Offline = true, ServiceWorkers = ServiceWorkerPolicy.Block });
        await context.RouteAsync("**/*", r => r.FulfillAsync(new()
        {
            ContentType = "text/html", Body = """
                <style>body{background:red}@media(max-width:800px){body{background:blue}}</style>
                <input autofocus><script>window.clicks=[]; document.onclick=e=>window.clicks.push([e.target.tagName,e.clientX,e.clientY])</script>
                """
        }));
        var tab = await context.NewPageAsync();
        await BrowserScreenshotTests.Check(tab);
        var session = state.Login(new("admin", DeskState.RandomId(), true), true, admin);
        state.EditSite("new", new("create", "App", Origin, null), admin, true);
        var item = state.Overview(admin).Sites.Single(s => s.Url == Origin);
        var site = state.PreviewSite(item.Id, session, true);
        await using var login = new BrowserLogin(context, site, hosting);
        var flow = new BrowserFrames();
        flow.Begin();
        await using (var display = new BrowserDisplay(login, tab, flow))
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            async Task<BrowserDisplay.Picture> Frame(int layout)
            {
                BrowserDisplay.Picture picture;
                do { picture = await display.Frames.ReadAsync(deadline.Token); } while (picture.Layout != layout);
                return picture;
            }
            await display.Start(Origin, 1200, 750, deadline.Token);
            var first = await Frame(0);
            await display.Resize(720, 450, 1);
            var narrow = await Frame(1);
            if (display.Target(first.View) != null || display.Target(narrow.View) != tab ||
                first.Data.AsSpan().SequenceEqual(narrow.Data))
                throw new Exception("A resize accepted the old layout or image.");
            await display.UpdateCapture(true);
            await display.Resize(1200, 750, 2);
            if (display.Target(narrow.View) != null) throw new Exception("The retired view accepted input while paused.");
            await display.UpdateCapture(false);
            var restored = await Frame(2);
            if (restored.View == first.View || display.Target(restored.View) != tab)
                throw new Exception("Reusing a viewport size revived an old view.");
            await display.StopCapture();
            Console.WriteLine("PASS: real offline capture retires targets on resize, pause and return to an earlier size.");
        }
        await CheckInput(tab, login, site);
        await tab.CloseAsync();
        login.Configure(new(Domains: ["other.invalid"]));
        state.Publish(site, session, admin, login);
        var updated = state.PreviewSite(item.Id, session, true);
        if (updated.SharingVersion == item.SharingVersion) throw new Exception("Publication did not invalidate old previews.");
        await CheckOpen(updated, item.SharingVersion, false);
        await CheckOpen(updated, null, false);
        await CheckOpen(updated, updated.SharingVersion, true);
        await using var other = await browser.NewContextAsync(new() { Offline = true });
        await using var replacement = new BrowserLogin(other, updated, hosting);
        replacement.Configure(new(Domains: []));
        state.Publish(updated, session, admin, replacement);
        var replaced = state.PreviewSite(item.Id, session, true);
        if (replaced.Settings?.Domains is not { Length: 0 }) throw new Exception("Domain removal did not persist.");
        await CheckOpen(replaced, updated.SharingVersion, false);
        state.EditSite(item.Id, new("stop-sharing", null, null, null), admin, true);
        var reloaded = new DeskState(db, hosting, new EphemeralDataProtectionProvider());
        var stopped = reloaded.Overview(admin).Sites.Single(s => s.Id == item.Id);
        if (stopped.Settings != null || stopped.SharingVersion == replaced.SharingVersion)
            throw new Exception("Old sharing options could be replayed after turning off sharing.");
        Console.WriteLine("PASS: stale and missing preview versions refused; replacement and stop survive restart.");
    }

    private static async Task CheckOpen(Site site, long? version, bool allowed)
    {
        using var socket = new Messages();
        socket.Post(new { type = "open", sharingVersion = version });
        try { await new BrowserView(socket).Open(site, true, default); }
        catch (DeskError e) when (e.Status == 409 && !allowed) { return; }
        if (!allowed) throw new Exception("Reconnected with stale preview settings.");
    }

    private static async Task CheckInput(IPage tab, BrowserLogin login, Site site)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var socket = new Messages();
        var viewer = new BrowserView(socket);
        socket.Post(new { type = "open", adaptive = true, width = 1200, height = 750, value = "/" });
        var start = await viewer.Open(site, false, timeout.Token);
        var running = viewer.Run(login, tab, start, false, timeout.Token);
        var first = await socket.Pictures.Reader.ReadAsync(timeout.Token);
        await tab.Locator("input").FocusAsync();
        socket.Post(new { type = "text", view = first.View, value = "early" });
        socket.Post(new { type = "painted", view = first.View, frame = first.Frame });
        socket.Post(new { type = "text", view = first.View, value = "before" });
        socket.Post(new { type = "down", view = first.View, x = 40, y = 15 });
        socket.Post(new { type = "cancel", view = first.View });
        socket.Post(new { type = "down", view = first.View, x = 40, y = 15 });
        socket.Post(new { type = "resize", width = 720, height = 450, layout = 1 });
        var next = await socket.Pictures.Reader.ReadAsync(timeout.Token);
        while (next.Layout == 0)
        {
            socket.Post(new { type = "painted", view = 0, frame = next.Frame });
            next = await socket.Pictures.Reader.ReadAsync(timeout.Token);
        }
        if (next.Layout != 1 || next.View == first.View) throw new Exception("Missing new layout status.");
        socket.Post(new { type = "text", view = next.View, value = "early" });
        socket.Post(new { type = "painted", view = next.View, frame = next.Frame });
        socket.Post(new { type = "up", view = first.View, x = 40, y = 15 });
        socket.Post(new { type = "text", view = first.View, value = "stale" });
        socket.Post(new { type = "key", view = next.View, value = "End" });
        socket.Post(new { type = "text", view = next.View, value = "after" });
        socket.Post(new { type = "down", view = next.View, x = 400, y = 300 });
        socket.Post(new { type = "move", view = next.View, x = 500, y = 300 });
        socket.Post(new { type = "cancel", view = next.View });
        socket.Post(new { type = "down", view = next.View, x = 40, y = 15 });
        socket.Post(new { type = "up", view = next.View, x = 40, y = 15 });
        socket.Post(null);
        await running;
        var value = await tab.Locator("input").InputValueAsync();
        var clicks = await tab.EvaluateAsync<string>("JSON.stringify(window.clicks)");
        if (value != "beforeafter" || clicks != """[["INPUT",40,15]]""")
            throw new Exception($"Incorrect input across a delayed paint or interrupted press: {value} / {clicks}.");
        Console.WriteLine("PASS: only painted views accept input; interrupted press did not click a reflowed control.");
    }

    // Drive the real protocol without opening a connection. Input and output
    // can progress independently while a simulated viewer holds back ACKs.
    private sealed class Messages : WebSocket
    {
        private readonly Channel<byte[]?> _input = Channel.CreateUnbounded<byte[]?>();
        internal readonly Channel<(int View, int Layout, int Frame)> Pictures = Channel.CreateUnbounded<(int, int, int)>();
        private int _view, _layout, _frame;
        internal void Post(object? input) => _input.Writer.TryWrite(input == null ? null : JsonSerializer.SerializeToUtf8Bytes(input));
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken stop)
        {
            if (await _input.Reader.ReadAsync(stop) is not { } message) return new(0, WebSocketMessageType.Close, true);
            message.CopyTo(buffer.AsSpan());
            return new(message.Length, WebSocketMessageType.Text, true);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken stop)
        {
            if (type == WebSocketMessageType.Binary) Pictures.Writer.TryWrite((_view, _layout, ++_frame));
            else
            {
                var status = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan());
                if (status.TryGetProperty("view", out var view))
                    (_view, _layout) = (view.GetInt32(), status.GetProperty("layout").GetInt32());
            }
            return Task.CompletedTask;
        }
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override void Abort() => _input.Writer.TryComplete();
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus status, string? text, CancellationToken stop) => throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? text, CancellationToken stop) => throw new NotSupportedException();
    }
}
