using LocateDesk;

internal static class DisplayPolicyTests
{
    public static async Task Run()
    {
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
