using System.Net;
using Microsoft.Playwright;

namespace LocateDesk;

// This is a *different* Chromium process from the one loading untrusted sites.
// Only a locally embedded publisher runs here. The website browser retains its
// egress proxy, UDP restrictions and the isolation of every login.
internal sealed class VideoPool(Hosting options) : IAsyncDisposable
{
    private readonly Dictionary<string, TaskCompletionSource> _devices = [];
    private readonly SemaphoreSlim _launch = new(1, 1);
    private IPlaywright? _driver;
    private IBrowser? _browser;
    private bool _closed;
    public bool Enabled => options.MaxVideoViewers > 0;

    internal bool Reserve(string device)
    {
        lock (_devices)
            return !_closed && _devices.Count < Math.Min(8, options.MaxVideoViewers) &&
                _devices.TryAdd(device, new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    internal void Release(string device)
    {
        lock (_devices)
            if (_devices.Remove(device, out var slot)) slot.TrySetResult();
    }

    // The previous track can be closing when the same viewer selects
    // Video again. Wait only for its own slot and never block the input loop.
    internal async ValueTask<bool> Acquire(string device, CancellationToken stop)
    {
        Task? closing;
        lock (_devices) closing = _devices.GetValueOrDefault(device)?.Task;
        if (closing != null) await closing.WaitAsync(TimeSpan.FromMilliseconds(750), stop);
        stop.ThrowIfCancellationRequested();
        return Reserve(device);
    }

    internal async Task<IBrowserContext> Create(CancellationToken stop)
    {
        await _launch.WaitAsync(stop);
        try
        {
            if (_closed) throw new OperationCanceledException();
            if (_browser is not { IsConnected: true })
            {
                _driver ??= await Playwright.CreateAsync();
                var launch = new BrowserTypeLaunchOptions
                {
                    Channel = "msedge", ChromiumSandbox = true, Headless = true, Timeout = 5500,
                    Args = ["--disable-extensions", "--disable-background-networking", "--no-proxy-server",
                        "--host-resolver-rules=MAP * ~NOTFOUND"]
                };
                try { _browser = await _driver.Chromium.LaunchAsync(launch); }
                catch (PlaywrightException) when (!stop.IsCancellationRequested)
                {
                    launch.Channel = "chrome";
                    _browser = await _driver.Chromium.LaunchAsync(launch);
                }
            }
            stop.ThrowIfCancellationRequested();
            return await _browser.NewContextAsync(new() { ServiceWorkers = ServiceWorkerPolicy.Block, AcceptDownloads = false });
        }
        finally { _launch.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_devices) _closed = true;
        await _launch.WaitAsync();
        try { if (_browser != null) await _browser.CloseAsync(); }
        catch (PlaywrightException) { }
        finally { _driver?.Dispose(); _launch.Release(); }
    }
}

// At most one encoder per approved device. The lifetime, dimensions and
// authority of this one-way video track never exceed a single painted view.
internal sealed class VideoSession : IDisposable
{
    private static readonly Lazy<string> Script = new(() =>
    {
        using var reader = new StreamReader(typeof(VideoSession).Assembly.GetManifestResourceStream("LocateDesk.RtcPublisher.js")!);
        return reader.ReadToEnd();
    });

    internal static bool ValidOffer(string? offer)
    {
        // The receiver offers one video transceiver before gathering ICE.
        // Never honor a supplied address. Only the gateway constructs the
        // host candidate, using the authenticated socket's peer address.
        if (offer is not { Length: > 32 and < 13000 } || !offer.StartsWith("v=0\r\n", StringComparison.Ordinal))
            return false;
        int media = 0, direction = 0;
        foreach (var line in offer.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length < 3 || line[1] != '=' || line.Any(c => c is < ' ' or > '~')) return false;
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (!line.StartsWith("m=video 9 UDP/TLS/RTP/SAVPF ", StringComparison.Ordinal) || ++media != 1) return false;
            }
            else if (line.StartsWith("c=", StringComparison.Ordinal) && line != "c=IN IP4 0.0.0.0") return false;
            else if (line.StartsWith("a=", StringComparison.Ordinal))
            {
                if (line == "a=recvonly") direction++;
                else if (line is not ("a=rtcp-mux" or "a=rtcp-rsize" or "a=extmap-allow-mixed" or "a=rtcp:9 IN IP4 0.0.0.0") &&
                    line.Split(':', 2)[0] is not ("a=group" or "a=msid-semantic" or "a=ice-ufrag" or "a=ice-pwd"
                        or "a=ice-options" or "a=fingerprint" or "a=setup" or "a=mid" or "a=extmap"
                        or "a=rtpmap" or "a=rtcp-fb" or "a=rtcp-xr" or "a=fmtp")) return false;
            }
            else if (line[0] is not ('o' or 's' or 't' or 'v' or 'c')) return false;
        }
        return media == 1 && direction == 1;
    }

    private readonly CancellationTokenSource _lifetime;
    private readonly Timer _still;
    private readonly Action _repeat;
    private volatile IPage? _page;
    private string? _answer;
    private int _refresh;
    private int _stopped;
    public int View { get; }
    public long Id { get; }
    private volatile bool _ready;
    public volatile bool Failed;
    public string? Encoder { get; private set; }

    public VideoSession(VideoPool pool, string device, int view, long id, int width, int height, string offer,
        IPAddress peer, int port, Action repeat, CancellationToken stop)
    {
        View = view;
        Id = id;
        _repeat = repeat;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _still = new Timer(_ => { Interlocked.Exchange(ref _refresh, 1); repeat(); });
        _ = Run(pool, device, width, height, offer, peer, port);
    }

    private async Task Run(VideoPool pool, string device, int width, int height, string offer, IPAddress peer, int port)
    {
        var stop = _lifetime.Token;
        bool reserved = false;
        try
        {
            reserved = port is >= 1024 and <= 65535 && ValidOffer(offer) && await pool.Acquire(device, stop);
            if (!reserved) return;
            await using var context = await pool.Create(stop);
            stop.ThrowIfCancellationRequested();
            await context.RouteAsync("**/*", route => route.AbortAsync());
            var page = await context.NewPageAsync();
            string address = (peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer).ToString();
            var answer = await page.EvaluateAsync<string>(Script.Value, new { offer, width, height, address, port })
                .WaitAsync(TimeSpan.FromSeconds(5), stop);
            _page = page;
            Interlocked.Exchange(ref _answer, answer);
            _repeat();
            // Readiness comes from the local publisher, never a client flag.
            if (!await page.EvaluateAsync<bool>("() => window.authorized")
                .WaitAsync(TimeSpan.FromSeconds(7), stop)) return;
            _ready = true;
            _repeat();
            await page.EvaluateAsync("() => window.disconnected").WaitAsync(stop);
        }
        catch (Exception e) when (e is PlaywrightException or OperationCanceledException or TimeoutException
            or IOException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
        finally
        {
            _page = null;
            if (reserved) pool.Release(device);
            if (!stop.IsCancellationRequested) { Failed = true; _repeat(); }
        }
    }

    public string? TakeAnswer() => Interlocked.Exchange(ref _answer, null);

    // Await each upload before reading the next latest-only slot. The
    // final full-resolution still is sent reliably over the original socket.
    public async ValueTask<bool> Publish(byte[] jpeg, CancellationToken stop)
    {
        if (!_ready || _page is not { } page || Interlocked.Exchange(ref _refresh, 0) == 1) return false;
        try
        {
            var codec = await page.EvaluateAsync<string?>("jpeg => window.publish(jpeg)", Convert.ToBase64String(jpeg))
                .WaitAsync(TimeSpan.FromSeconds(1), stop);
            if (codec != null) Encoder = codec;
            _still.Change(350, Timeout.Infinite);
            return true;
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException or ObjectDisposedException)
        {
            Failed = true;
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _still.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
