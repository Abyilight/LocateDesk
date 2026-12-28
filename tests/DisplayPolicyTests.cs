using LocateDesk;

internal static class DisplayPolicyTests
{
    private sealed class Clock : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        internal void Advance(int ms) => _now += ms;
    }

    private static void AdaptiveQuality()
    {
        // No sleeps: drive the two clocks (delivery cost and time between
        // updates) separately, including long pauses on an otherwise fast LAN.
        var clock = new Clock();
        var budget = new DisplayBudget();
        var flow = new BrowserFrames(budget, clock, device: "a");
        flow.Begin();
        long frame = 0;
        void Picture(int delivery, int client = 2, int busy = 0, int view = 1)
        {
            flow.Sent(20000);
            clock.Advance(delivery);
            flow.Painted(++frame, view, client, busy);
        }

        flow.Sent();
        flow.Sent();
        clock.Advance(850);
        flow.Painted(++frame, 1, 750, 800);
        flow.Painted(++frame, 1, 730);
        if (flow.Stats is not { Level: 0, IntervalMs: 32 })
            throw new Exception("Already elapsed pause delayed the first update after resuming.");
        Picture(10);
        if (flow.Stats is not { Level: 0, IntervalMs: 32, DeliveryMs: 10 })
            throw new Exception("One two-frame stall permanently throttled Auto.");
        for (int i = 0; i < 3; i++) Picture(800, view: 0);
        if (flow.Stats.DeliveryMs != 10 || flow.PaintedView != 0)
            throw new Exception("A discarded frame was counted as visible or sampled for rate control.");
        for (int i = 0; i < 3; i++)
        {
            clock.Advance(60000);
            Picture(190);
        }
        if (flow.Capture.Reduced) throw new Exception("Unrelated idle pauses became a continuous slowdown.");
        Picture(190);
        Picture(190);
        if (flow.Stats is not { Level: 1, Reason: "delivery" })
            throw new Exception("Sustained slow delivery did not reduce the capture size.");
        Picture(10);
        if (!flow.Capture.Reduced || flow.Stats.IntervalMs != 40)
            throw new Exception("Slow delivery outlasted a good ACK or a single small frame upgraded Auto.");
        clock.Advance(1200);
        Picture(10);
        if (flow.Capture.Reduced) throw new Exception("Sparse updates did not recover quality.");

        for (int i = 0; i < 3; i++) Picture(55, 48);
        if (flow.Stats is not { Level: 1, Reason: "client", IntervalMs: >= 72 })
            throw new Exception("Repeated slow decodes on a fast LAN were not recognized.");
        flow.Interacting(pending: false, feedback: true);
        if (flow.Stats.IntervalMs != 22) throw new Exception("Background decode budget delayed input feedback.");
        for (int i = 0; i < 8; i++) Picture(12);
        if (!flow.Capture.Reduced) throw new Exception("Failed quality probe immediately repeated.");
        clock.Advance(5000);
        Picture(12);
        if (flow.Capture.Reduced) throw new Exception("Failed probe prevented later recovery.");

        for (int i = 0; i < 3; i++)
        {
            clock.Advance(300);
            Picture(12, busy: 95);
            Picture(12);
        }
        if (flow.Stats is not { Level: 1, Reason: "busy" })
            throw new Exception("Repeated main-thread stalls were ignored.");
        flow.Select("auto", false, initialLevel: int.MaxValue);
        if (flow.Stats is not { Level: 2, Reason: "saved" })
            throw new Exception("Remembered hint missing or unbounded.");
        for (int i = 0; i < 10; i++) Picture(10);
        if (flow.Capture.Reduced) throw new Exception("Remembered hint overrode measured throughput.");
        flow.Select("auto", false, handshakeMs: 90);
        Picture(480);
        Picture(420);
        if (flow.Stats is not { Level: 2, Reason: "delivery" })
            throw new Exception("Slow startup and two expensive deliveries did not limit the next picture.");
        flow.Interacting(pending: true, feedback: false);
        if (flow.Stats.IntervalMs < 420) throw new Exception("Hover flooded a congested connection.");
        flow.Interacting(pending: true, feedback: true);
        if (flow.Stats.IntervalMs != 22) throw new Exception("Input could not use the reserved feedback slot.");
        flow.Select("saver", false, initialLevel: 2);
        for (int i = 0; i < 10; i++) Picture(12);
        // Measure the passive cap after the preceding click's 450 ms burst.
        clock.Advance(450);
        if (flow.Stats is not { Level: 1, Reason: "preference", IntervalMs: 125 })
            throw new Exception("Explicit Saver did not retain its bandwidth preference.");
        flow.Select("sharp", true, initialLevel: 2);
        for (int i = 0; i < 3; i++) Picture(760, 200);
        if (flow.Capture != BrowserFrames.Sharp) throw new Exception("Auto overrode Sharp.");
        flow.Select("video", false, initialLevel: 2);
        for (int i = 0; i < 3; i++) Picture(760, 200);
        if (flow.Capture.Reduced) throw new Exception("JPEG quality control changed Video.");

        flow.Select("auto", false);
        flow.Sent();
        flow.Hide(true);
        clock.Advance(60000);
        flow.Hide(false);
        flow.Painted(++frame, 1, 90);
        if (flow.Stats.DeliveryMs != 0) throw new Exception("Background time counted as slow delivery.");
        Picture(12);
        Picture(12);
        var remote = new BrowserFrames(budget, clock, device: "b");
        remote.Begin();
        flow.Focus(false);
        if (flow.Stats is not { Visible: 2, IntervalMs: 32 })
            throw new Exception("An unrelated device throttled a watch-only screen.");
        var foreground = new BrowserFrames(budget, clock, device: "a");
        foreground.Begin();
        if (flow.Stats is not { Visible: 3, IntervalMs: 125 })
            throw new Exception("Passive viewer did not yield to a focused sibling.");
        foreground.Hide(true);
        if (flow.Stats.IntervalMs != 32) throw new Exception("A hidden sibling retained focus.");
        foreground.Hide(false);
        foreground.Focus(false);
        if (flow.Stats.IntervalMs != 32) throw new Exception("Passive siblings throttled one another.");
        foreground.Focus(true);
        flow.Focus(true);
        if (flow.Stats.IntervalMs != 32) throw new Exception("Refocused viewer stayed throttled.");
        flow.Focus(false);
        foreground.End();
        if (flow.Stats.IntervalMs != 32) throw new Exception("Closed sibling retained focus.");
        flow.End();
        remote.End();
        if (budget.Visible != 0) throw new Exception("Visible budget did not drain.");
        Console.WriteLine("PASS: burst tolerance, sparse recovery, client vs delivery pressure, hints and focus.");
    }

    public static async Task Run()
    {
        AdaptiveQuality();
        var load = new DisplayBudget();
        var sessions = Enumerable.Range(0, 16).Select(_ => new BrowserFrames(load)).ToArray();
        foreach (var session in sessions) session.Begin();
        if (load.Visible != sessions.Length ||
            BrowserFrames.PassiveInterval("auto", false, 5, 20000, 1) != 32 ||
            BrowserFrames.PassiveInterval("ultra", false, 5, 20000, 1) != 15 ||
            BrowserFrames.PassiveInterval("ultra", false, 5, 120000, load.Visible) < 150 ||
            BrowserFrames.PassiveInterval("ultra", true, 100, 120000, 1) < 125)
            throw new Exception("Invalid LAN, loaded or slow display policy.");
        foreach (var session in sessions) { session.Hide(true); session.Hide(true); }
        if (load.Visible != 0) throw new Exception("Hidden views consumed the visible budget.");
        foreach (var session in sessions) { session.Hide(false); session.Begin(); session.End(); session.End(); }
        if (load.Visible != 0) throw new Exception("Leaked a display slot.");
        Console.WriteLine("PASS: 16 activity budgets, hidden screens, bursts and idempotent slot release.");

        const string offer = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\nc=IN IP4 0.0.0.0\r\na=recvonly\r\n";
        if (!VideoSession.ValidOffer(offer)) throw new Exception("Receiver not supported.");
        foreach (string line in new[] { "a=candidate:0 1 UDP 1 192.0.2.1 9000 typ host", "a=sendrecv",
            "m=application 9 UDP/DTLS/SCTP webrtc-datachannel", "c=IN IP4 192.0.2.1", "a=mid:0\na=candidate:0", "a=rtcp:8" })
            if (VideoSession.ValidOffer(offer + line + "\r\n")) throw new Exception("Unexpected video signaling accepted.");
        await using var pool = new VideoPool(new Hosting { MaxVideoViewers = 2 });
        if (!pool.Reserve("a") || pool.Reserve("a") || !pool.Reserve("b") || pool.Reserve("c"))
            throw new Exception("Video limits not respected.");
        var retry = pool.Acquire("a", default);
        if (retry.IsCompleted) throw new Exception("Overlapped two encoder sessions for one device.");
        pool.Release("a");
        if (!await retry) throw new Exception("Failed to reuse a closing encoder slot.");
        pool.Release("a");
        if (!pool.Reserve("c")) throw new Exception("Encoder slot not released.");
        pool.Release("b");
        pool.Release("c");
        Console.WriteLine("PASS: video slots per device, capacity and rejection of network targets and secondary media.");
    }
}
