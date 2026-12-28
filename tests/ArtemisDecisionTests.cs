using System.Text.Json;
using System.Threading.Channels;
using LocateDesk;
using Microsoft.Playwright;

// Every route is served here, in a network-disabled browser context. A held
// PUT models a slow site, not a delay between the users' button presses.
internal static class ArtemisDecisionTests
{
    private const string Url = "https://artemis.ralota.com/pay-for-short";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private sealed class Tab(IPage page)
    {
        internal readonly IPage Page = page;
        internal readonly Channel<string> States = Channel.CreateUnbounded<string>();
        internal async Task Expect(string state)
        {
            var actual = await States.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            if (actual != state) throw new Exception($"Expected {state}, got {actual}.");
        }
        internal Task<int> Submit(string id, string choice = "accept") => Page.EvaluateAsync<int>("""
            async ([id, choice]) => {
              try {
                const r = await fetch('/pay-for-short', {method:'PUT',
                  headers:{'Content-Type':'application/json','X-Inertia':'true'},
                  body:JSON.stringify({decisions:{[id]:choice}})});
                await r.text(); return r.status;
              } catch { return 0; }
            }
            """, new[] { id, choice });
        internal Task Quote(string id) => Page.EvaluateAsync("""
            id => fetch('/pay-for-short', {method:'POST',body:id}).then(r => r.json())
            """, id).WaitAsync(Limit);
    }

    private static RouteFulfillOptions Reply(string id, string status, int seconds = 90) => new()
    {
        ContentType = "application/json",
        Body = JsonSerializer.Serialize(new { props = new { items = new[] { new {
            pay_for_short = new { pay_for_short_id = id, status, offer_expires_at = DateTimeOffset.UtcNow.AddSeconds(seconds) }
        } } } })
    };

    public static async Task Run(IBrowser browser)
    {
        if (!ArtemisDecisions.Endpoint(Url + "?page=1") ||
            ArtemisDecisions.Endpoint(Url + "/cancel") || ArtemisDecisions.Endpoint(Url.Replace(".com", ".com.invalid")) ||
            ArtemisDecisions.Choices("""{"decisions":{"1":"accept","1":"reject"}}"""u8.ToArray()) != null ||
            ArtemisDecisions.Choices("""{"decisions":{"1":"hold"}}"""u8.ToArray()) != null ||
            ArtemisDecisions.Choices("""{"decisions":{}}"""u8.ToArray()) != null ||
            ArtemisDecisions.Choices("""{"decisions":{"1":"accept","2":"reject"}}"""u8.ToArray()) is not { } mixed ||
            !ArtemisDecisions.Confirmed(mixed, new() { ["1"] = new("accepted", null), ["2"] = new("rejected", null) }) ||
            ArtemisDecisions.Confirmed(mixed, new() { ["1"] = new("accepted", null) }) ||
            ArtemisDecisions.Confirmed(mixed, new() { ["1"] = new("accepted", null), ["2"] = new("accepted", null) }))
            throw new Exception("Invalid Pay for Short endpoint, payload or receipt validation.");
        await using var context = await browser.NewContextAsync(new() { Offline = true, ServiceWorkers = ServiceWorkerPolicy.Block });
        var wire = Channel.CreateUnbounded<IRoute>();
        var quotes = Channel.CreateUnbounded<IRoute>();
        await context.RouteAsync("**/*", async route =>
        {
            var req = route.Request;
            if (req.Method == "PUT") { wire.Writer.TryWrite(route); return; }
            if (req.Method == "POST" && req.Url == Url && req.PostData?.StartsWith("hold-") == true)
            { quotes.Writer.TryWrite(route); return; }
            if (req.Method == "POST" && req.Url == Url)
                await route.FulfillAsync(Reply(req.PostData!, "offered", req.PostData == "expired" ? -1 : 90));
            else await route.FulfillAsync(new() { ContentType = "text/html", Body = "<p>Offer expires in 2:59</p>" });
        });
        var site = new Site("sample", "Artemis", Url, true, null);
        await using var login = new BrowserLogin(context, site, new Hosting());
        async Task<Tab> Open(CancellationToken stop = default, ArtemisDecisionQueue? queue = null)
        {
            var tab = new Tab(await context.NewPageAsync());
            await (queue ?? login.Decisions!).Attach(tab.Page, state => tab.States.Writer.TryWrite(state), stop);
            await tab.Page.GotoAsync(Url);
            return tab;
        }
        async Task<IRoute> Next(string id, string choice = "accept")
        {
            var route = await wire.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            var body = route.Request.PostData;
            if (body != JsonSerializer.Serialize(new { decisions = new Dictionary<string,string> { [id] = choice } }))
                throw new Exception($"Unexpected or out-of-order decision: {body}.");
            return route;
        }
        void NothingSent()
        {
            if (wire.Reader.TryPeek(out _)) throw new Exception("A decision escaped the queue.");
        }
        async Task Blocked(Tab tab, Task<int> submission, string reason)
        {
            await tab.Expect(reason);
            if (await submission.WaitAsync(Limit) != 0) throw new Exception("Expected an aborted PUT.");
            NothingSent();
        }

        var a = await Open();
        var b = await Open();
        var c = await Open();
        await Task.WhenAll(a.Quote("AAPL"), b.Quote("TSLA"));
        var first = a.Submit("AAPL");
        await a.Expect("sending");
        var apple = await Next("AAPL");
        var second = b.Submit("TSLA", "reject");
        await b.Expect("queued");
        await c.Quote("MSFT"); // quotes are never queued behind a decision
        var third = c.Submit("MSFT");
        await c.Expect("queued");
        NothingSent();
        await apple.FulfillAsync(Reply("AAPL", "accepted"));
        await a.Expect("confirmed");
        await b.Expect("sending");
        var tesla = await Next("TSLA", "reject");
        NothingSent();
        await tesla.FulfillAsync(Reply("TSLA", "rejected"));
        await b.Expect("confirmed");
        await c.Expect("sending");
        await (await Next("MSFT")).FulfillAsync(Reply("MSFT", "accepted"));
        await c.Expect("confirmed");
        if ((await Task.WhenAll(first, second, third).WaitAsync(Limit)).Any(code => code != 200))
            throw new Exception("One of the original requests failed.");
        await Blocked(c, c.Submit("AAPL"), "duplicate");
        Console.WriteLine("PASS: separate quotes, FIFO decisions, unchanged choices, matching receipts and duplicate suppression.");

        // Launch together without selecting a winner. Even if requests race
        // on different pages, at most one can reach the shared upstream.
        Tab[] batch = [a, b, c];
        await Task.WhenAll(batch.Select((tab, i) => tab.Quote($"batch-{i}")));
        var submits = batch.Select((tab, i) => tab.Submit($"batch-{i}")).ToArray();
        var initial = await Task.WhenAll(batch.Select(tab => tab.States.Reader.ReadAsync().AsTask())).WaitAsync(Limit);
        if (initial.Count(s => s == "sending") != 1 || initial.Count(s => s == "queued") != 2)
            throw new Exception("Concurrent submissions did not elect exactly one sender.");
        for (int i = 0; i < batch.Length; ++i)
        {
            var route = await wire.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            var id = ArtemisDecisions.Choices(route.Request.PostDataBuffer)!.Single().Key;
            var index = Array.FindIndex(batch, tab => tab.Page == route.Request.Frame.Page);
            if (id != $"batch-{index}") throw new Exception("Decision crossed tabs.");
            if (i > 0) await batch[index].Expect("sending");
            NothingSent();
            await route.FulfillAsync(Reply(id, "accepted"));
            await batch[index].Expect("confirmed");
        }
        if ((await Task.WhenAll(submits).WaitAsync(Limit)).Any(code => code != 200))
            throw new Exception("A concurrent submission failed.");
        Console.WriteLine("PASS: three simultaneous PUTs produced only one active request at a time.");

        await a.Quote("expired");
        await Blocked(a, a.Submit("expired"), "expired");
        await Blocked(a, a.Submit("different"), "expired");
        await Blocked(a, a.Submit("malformed", "not-a-choice"), "invalid");
        await a.Quote("one");
        var active = a.Submit("one");
        await a.Expect("sending");
        var held = await Next("one");
        await Blocked(b, b.Submit("one"), "duplicate");
        await b.Quote("two");
        var pending = b.Submit("two");
        await b.Expect("queued");
        await b.Page.EvaluateAsync("() => fetch('/pay-for-short/cancel?from=offers',{method:'POST'}).then(r=>r.text())").WaitAsync(Limit);
        await Blocked(b, pending, "withdrawn");
        await Blocked(b, b.Submit("two"), "expired"); // A stale countdown is still on screen.
        using var disconnected = new CancellationTokenSource();
        var d = await Open(disconnected.Token);
        var abandoned = d.Submit("gone");
        await d.Expect("queued");
        disconnected.Cancel();
        await Blocked(d, abandoned, "withdrawn");
        var reloaded = await Open();
        var stale = reloaded.Submit("stale");
        await reloaded.Expect("queued");
        await reloaded.Page.EvaluateAsync("() => history.pushState({}, '', '/other')");
        await Blocked(reloaded, stale, "withdrawn");
        await Blocked(reloaded, reloaded.Submit("after-navigation"), "withdrawn");
        var framed = await Open();
        await framed.Page.EvaluateAsync("""
            () => new Promise(resolve => {
              const f = document.createElement('iframe');
              f.src = '/pay-for-short';
              f.onload = () => resolve();
              document.body.append(f);
            })
            """);
        var child = framed.Page.MainFrame.ChildFrames.Single();
        var iframeRequest = child.EvaluateAsync<int>("""
            () => fetch('/pay-for-short', {method:'PUT', body:'{"decisions":{"embedded":"accept"}}'})
              .then(r=>r.status, () => 0)
            """);
        await Blocked(framed, iframeRequest, "withdrawn");
        var other = await Open(queue: new());
        var separate = other.Submit("independent");
        await other.Expect("sending");
        await (await Next("independent")).FulfillAsync(Reply("independent", "accepted"));
        await other.Expect("confirmed");
        await separate.WaitAsync(Limit);
        var ticking = await Open();
        var late = ticking.Submit("late");
        await ticking.Expect("queued");
        await ticking.Page.EvaluateAsync("() => document.querySelector('p').textContent='Offer expires in 0:00'");
        await held.FulfillAsync(Reply("one", "accepted"));
        await a.Expect("confirmed");
        await active.WaitAsync(Limit);
        await Blocked(ticking, late, "expired");
        Console.WriteLine("PASS: independent logins, expired/changed offers, cancellation, navigation and viewer disconnect.");

        var oldQuote = b.Quote("hold-old");
        var oldRequest = await quotes.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        await Blocked(b, b.Submit("two"), "expired");
        await b.Quote("fresh");
        await oldRequest.FulfillAsync(Reply("old", "offered"));
        await oldQuote;
        await Blocked(b, b.Submit("old"), "expired");
        var fresh = b.Submit("fresh");
        await b.Expect("sending");
        await (await Next("fresh")).FulfillAsync(Reply("fresh", "accepted"));
        await b.Expect("confirmed");
        await fresh.WaitAsync(Limit);
        var noOffer = b.Quote("hold-failed");
        var failedQuote = await quotes.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        await failedQuote.FulfillAsync(new() { Status = 422, ContentType = "application/json", Body = "{}" });
        await noOffer;
        await Blocked(b, b.Submit("failed"), "expired");
        var malformed = b.Quote("hold-malformed");
        var badDate = await quotes.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        await badDate.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = """{"props":{"items":[{"pay_for_short":{"pay_for_short_id":45,"status":"offered","offer_expires_at":"invalid"}}]}}"""
        });
        await malformed;
        await Blocked(b, b.Submit("45"), "expired");
        await b.Page.ReloadAsync();
        await b.Page.EvaluateAsync("() => { document.querySelector('p').hidden = true; }");
        await Blocked(b, b.Submit("hidden"), "expired");
        Console.WriteLine("PASS: pending, superseded and failed quotes cannot authorize a stale decision.");

        foreach (var mode in new[] { "wrong-id", "wrong-choice", "error", "network", "duplicate-status", "wrong-type" })
        {
            await Task.WhenAll(a.Quote(mode), b.Quote("queued-" + mode));
            var put = a.Submit(mode);
            await a.Expect("sending");
            var head = await Next(mode);
            var queued = b.Submit("queued-" + mode);
            await b.Expect("queued");
            if (mode == "network") await head.AbortAsync();
            else await head.FulfillAsync(mode switch
            {
                "wrong-id" => Reply("other", "accepted"),
                "wrong-choice" => Reply(mode, "rejected"),
                "duplicate-status" => new() { ContentType = "application/json",
                    Body = """{"props":{"items":[{"pay_for_short":{"pay_for_short_id":"duplicate-status","status":"rejected","status":"accepted"}}]}}""" },
                "wrong-type" => new() { ContentType = "application/jsonp", Body = Reply(mode, "accepted").Body },
                _ => new() { Status = 422, ContentType = "application/json", Body = "{}" }
            });
            await a.Expect("unknown");
            await put.WaitAsync(Limit);
            await Blocked(b, queued, "stopped");
            await Blocked(a, a.Submit(mode), "duplicate");
        }
        Console.WriteLine("PASS: mismatched receipts, validation and network errors stop waiters without replay.");

        var slowQueue = new ArtemisDecisionQueue(TimeSpan.FromMilliseconds(700));
        var slow = await Open(queue: slowQueue);
        var behind = await Open(queue: slowQueue);
        var delayed = slow.Submit("slow");
        await slow.Expect("sending");
        var timedOut = await Next("slow");
        var waiting = behind.Submit("wait");
        await behind.Expect("queued");
        await slow.Expect("unknown");
        await Blocked(behind, waiting, "stopped");
        await Blocked(behind, behind.Submit("new"), "stopped");
        await timedOut.FulfillAsync(Reply("slow", "accepted"));
        await delayed.WaitAsync(Limit);
        NothingSent();
        await behind.Quote("manual");
        var manual = behind.Submit("manual");
        await behind.Expect("sending");
        await (await Next("manual")).FulfillAsync(Reply("manual", "accepted"));
        await behind.Expect("confirmed");
        await manual.WaitAsync(Limit);
        Console.WriteLine("PASS: unresolved timed-out submission blocks new requests and late receipts never replay waiters.");

        var redirected = await Open();
        // Playwright routing does not see the second hop. Serve just that
        // GET at Chromium's Fetch layer; the context remains fully offline.
        var session = await context.NewCDPSessionAsync(redirected.Page);
        session.Event("Fetch.requestPaused").OnEvent += (_, e) =>
        {
            _ = session.SendAsync("Fetch.fulfillRequest", new()
            {
                ["requestId"] = e!.Value.GetProperty("requestId").GetString()!,
                ["responseCode"] = 200,
                ["responseHeaders"] = new[] { new { name = "Content-Type", value = "application/json" } },
                ["body"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Reply("redirect", "accepted").Body!))
            });
        };
        await session.SendAsync("Fetch.enable", new() { ["patterns"] = new[] { new { urlPattern = Url + "*result" } } });
        var redirect = redirected.Submit("redirect");
        await redirected.Expect("sending");
        await (await Next("redirect")).FulfillAsync(new()
        {
            Status = 303, Headers = new Dictionary<string, string> { ["Location"] = Url + "?result" }
        });
        await redirected.Expect("confirmed");
        await redirect.WaitAsync(Limit);
        await session.DetachAsync();
        Console.WriteLine("PASS: redirected PUT verified against its final GET response.");

        using var socket = new BrowserOfflineTests.Messages(autoPaint: true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var viewer = new BrowserView(socket);
        var shared = new Tab(await context.NewPageAsync());
        socket.Post(new { type = "open", value = "/pay-for-short", adaptive = true, width = 1280, height = 720 });
        var path = await viewer.Open(site, false, stop.Token);
        var running = viewer.Run(login, shared.Page, path, false, stop.Token);
        await socket.Pictures.Reader.ReadAsync(stop.Token);
        async Task Notice(string state)
        {
            var actual = await socket.Decisions.Reader.ReadAsync(stop.Token);
            if (actual != state) throw new Exception($"Expected viewer notice {state}, got {actual}.");
        }
        var mine = shared.Submit("mine");
        await Notice("sending");
        var mineRoute = await Next("mine");
        var popup = new Tab(await shared.Page.RunAndWaitForPopupAsync(() =>
            shared.Page.EvaluateAsync("() => { window.open('/pay-for-short'); }"), new() { Timeout = 5000 }));
        await Notice("clear");
        var popupRequest = popup.Submit("popup");
        await Notice("queued");
        await mineRoute.FulfillAsync(Reply("mine", "accepted"));
        await Notice("sending"); // The opener's confirmation belongs only on the opener.
        await (await Next("popup")).FulfillAsync(Reply("popup", "rejected"));
        await Notice("unknown");
        await popupRequest.WaitAsync(Limit);
        await popup.Page.CloseAsync();
        await Notice("confirmed");
        await mine.WaitAsync(Limit);
        Console.WriteLine("PASS: popup and opener receive only their own submission results.");
        await a.Quote("another");
        var another = a.Submit("another");
        await a.Expect("sending");
        var hold = await Next("another");
        var unsent = shared.Submit("unsent");
        await Notice("queued");
        socket.Post(null);
        await running.WaitAsync(Limit);
        if (await unsent.WaitAsync(Limit) != 0) throw new Exception("Viewer left but decision was sent.");
        await hold.FulfillAsync(Reply("another", "accepted"));
        await a.Expect("confirmed");
        await another.WaitAsync(Limit);
        NothingSent();
        Console.WriteLine("PASS: shared viewer receives only its own decision notices and disconnect withdraws queued PUT.");
    }
}
