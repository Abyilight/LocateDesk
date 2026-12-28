using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Playwright;

namespace LocateDesk;

// One connection owns a primary page and at most one foreground popup. Keep
// the real opener alive for sign-in flows which return via postMessage/close.
internal sealed class BrowserDisplay(BrowserLogin login, IPage main, BrowserFrames? flow, int initialLayout = 0,
    int previousView = 0) : IAsyncDisposable
{
    internal sealed record Notice(string Domain);
    internal sealed record DecisionNotice(string State);
    internal sealed record Picture(int View, int Layout, string Host, bool Popup, byte[] Data, Notice? Blocked,
        BrowserFrames.Profile Profile, DecisionNotice? Decision);
    private enum RefreshReason { Start, Idle, Blocked, Return }
    private BrowserFrames.Profile Profile => flow?.Capture ?? BrowserFrames.Sharp;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _capture = new(1, 1);
    private IPage? _popup;
    private IPage? _capturedPopup;
    private (int Width, int Height) _size;
    private int _view = previousView, _layout = initialLayout, _revision;
    private string? _host;
    private Notice? _blocked;
    private CancellationTokenSource? _decisions;
    private DecisionNotice? _mainDecision, _popupDecision;
    private Picture? _latest;
    private bool _done, _paused, _resuming;
    // Drop stale frames rather than slowing down other devices on a busy LAN.
    private readonly Channel<Picture> _frames = Channel.CreateBounded<Picture>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
    });
    public ChannelReader<Picture> Frames => _frames.Reader;
    public int NavigationMs { get; private set; }

    // A transport change can finish on a completely still page. Use the
    // latest eligible picture without reloading or replaying any input.
    public void Repeat(int view)
    {
        lock (_gate)
            if (!_done && !_paused && _latest is { } frame && frame.View == view &&
                frame.Profile == Profile && Target(view) != null)
                _frames.Writer.TryWrite(frame);
    }

    public async Task Start(string address, int width, int height, CancellationToken stop, bool shared = false)
    {
        _size = (width, height);
        login.Blocked += NavigationBlocked;
        main.Popup += OpenPopup;
        main.Close += End;
        main.Crash += End;
        if (shared && login.Decisions is { } decisions)
        {
            _decisions = CancellationTokenSource.CreateLinkedTokenSource(stop);
            await decisions.Attach(main, state => DecisionChanged(main, state), _decisions.Token);
        }
        await main.SetViewportSizeAsync(width, height);
        var navigation = Stopwatch.GetTimestamp();
        await main.GotoAsync(address, new() { WaitUntil = WaitUntilState.Commit }).WaitAsync(stop);
        NavigationMs = (int)Stopwatch.GetElapsedTime(navigation).TotalMilliseconds;
        main.FrameNavigated += Navigated;
        if (login.VisibleHost(main) == null)
            throw new DeskError(403, "This page left the shared website. Check the app domains in Site options.");
        await Capture(main).WaitAsync(TimeSpan.FromSeconds(10), stop);
    }

    private void End(object? sender, IPage page) => Complete();

    // Keep the WebSocket single-writer, including while the site's busy
    // indicator is completely still. Never send choices or IDs to a viewer.
    private void DecisionChanged(IPage page, string state)
    {
        lock (_gate)
        {
            if (_done || page != main && page != _popup) return;
            // The opener can finish a submission while a different request
            // is queued in the popup. Never paint its result on that popup.
            var notice = new DecisionNotice(state);
            if (page == main) _mainDecision = notice;
            else _popupDecision = notice;
            if (_latest is { } picture && picture.Host == login.Host && Target(picture.View) == page)
            {
                _latest = picture with { Decision = notice };
                Repeat(picture.View);
            }
        }
    }

    private void NavigationBlocked(IPage page, string domain)
    {
        lock (_gate)
        {
            if (_done || (_popup ?? main) != page) return;
            _blocked = new(domain);
        }
        _ = Refresh(page, RefreshReason.Blocked);
    }

    public void Complete()
    {
        lock (_gate)
        {
            if (_done) return;
            _done = true;
            _decisions?.Cancel();
            flow?.End();
            _frames.Writer.TryComplete();
        }
    }

    private void Navigated(object? sender, IFrame frame)
    {
        var page = frame.Page;
        if (frame != page.MainFrame) return;
        if (login.VisibleHost(page) is { } host)
        {
            lock (_gate)
            {
                if ((_popup ?? main) == page && host != _host) _host = null;
            }
            return;
        }
        if (page == main) Complete();
        else if (page.Url != "about:blank") _ = BrowserLogin.CloseTab(page);
    }

    private async Task Capture(IPage page)
    {
        page.DOMContentLoaded += RefreshIfIdle;
        await _capture.WaitAsync();
        try
        {
            if (page != main)
            {
                // Serialize popup initialization with resizes, including a resize
                // that occurred while the popup was still on about:blank.
                await page.SetViewportSizeAsync(_size.Width, _size.Height);
                await page.BringToFrontAsync();
                _capturedPopup = page;
            }
            if (!_paused) await StartCast(page);
        }
        finally { _capture.Release(); }
        _ = Refresh(page, RefreshReason.Start);
    }

    private Task StartCast(IPage page)
    {
        // Scale just the JPEG. Never reflow a form or move a button under the
        // pointer when the network changes.
        var profile = Profile;
        return page.Screencast.StartAsync(new()
        {
            Quality = profile.Quality,
            Size = new() { Width = profile.Width, Height = profile.Height },
            OnFrame = frame =>
            {
                // Compare capture-time CSS pixels, not the scaled JPEG size.
                lock (_gate)
                    if (frame.ViewportWidth == _size.Width && frame.ViewportHeight == _size.Height)
                        Paint(page, frame.Data, profile);
                return Task.CompletedTask;
            }
        });
    }

    // A preview may finish while the recovery timer is restarting capture.
    public async Task StopCapture()
    {
        await _capture.WaitAsync();
        try { if (!_paused) await main.Screencast.StopAsync(); }
        finally { _capture.Release(); }
    }

    // A hidden client doesn't need Chromium to encode the entire page at
    // animation speed. The tab, login and website connections remain alive.
    public async Task UpdateCapture(bool? hidden = null)
    {
        await _capture.WaitAsync();
        try
        {
            var wasPaused = _paused;
            if (hidden.HasValue ? hidden.Value == wasPaused : wasPaused) return;
            lock (_gate)
            {
                if (_done) return;
                _paused = hidden == true;
                _revision++;
                _latest = null;
                _resuming = !_paused && (wasPaused || _resuming);
                if (_paused) flow!.Hide(true);
            }
            async Task Update(IPage page)
            {
                if (!wasPaused) await page.Screencast.StopAsync();
                if (!_paused)
                {
                    RefreshIfIdle(null, page);
                    await StartCast(page);
                }
            }
            await Update(main);
            if (_capturedPopup is { IsClosed: false } popup)
            {
                try { await Update(popup); }
                catch (PlaywrightException) when (popup.IsClosed) { }
            }
        }
        finally { _capture.Release(); }
    }

    // Called under _gate after checking the cast dimensions or screenshot revision.
    private void Paint(IPage page, byte[] pixels, BrowserFrames.Profile profile)
    {
        if (_done || _paused || (_popup ?? main) != page || page.IsClosed ||
            profile != Profile || login.VisibleHost(page) is not { } host) return;
        _revision++;
        if (_host != host) { _host = host; _view++; }
        var decision = host != login.Host ? null : page == main ? _mainDecision : _popupDecision;
        // Compositor ticks and screenshots can contain identical JPEGs.
        // Never drop a host change, notice, or the first picture on resume.
        if (flow != null && _latest is { } last && last.View == _view &&
            ReferenceEquals(_blocked, last.Blocked) && ReferenceEquals(decision, last.Decision) &&
            pixels.AsSpan().SequenceEqual(last.Data)) return;
        var next = new Picture(_view, _layout, host, page != main, pixels, _blocked, profile, decision);
        if (flow != null || _decisions != null) _latest = next;
        _frames.Writer.TryWrite(next);
        // Overwrite any pre-pause frame before releasing the sender.
        if (_resuming) { _resuming = false; flow!.Hide(false); }
    }

    // A click queued on a popup must not land on the underlying site after
    // auto-close, nor should a keystroke cross a redirect to a different host.
    public IPage? Target(int view)
    {
        lock (_gate)
        {
            var page = _popup ?? main;
            return !_done && !page.IsClosed && view == _view && _host != null &&
                login.VisibleHost(page) == _host ? page : null;
        }
    }

    public bool OnMain
    {
        get { lock (_gate) return !_done && _popup == null && !main.IsClosed; }
    }

    public async Task Resize(int width, int height, int layout)
    {
        await _capture.WaitAsync();
        try
        {
            lock (_gate)
            {
                // Retire the target before Chromium reflows. In-flight old
                // images carry their old layout; the next Paint gets a new view.
                _size = (width, height);
                _layout = layout;
                _host = null;
                _revision++;
                _latest = null;
            }
            await main.SetViewportSizeAsync(width, height);
            if (_capturedPopup is { IsClosed: false } popup)
                try { await popup.SetViewportSizeAsync(width, height); }
                catch (PlaywrightException) when (popup.IsClosed) { }
            if (flow != null) RefreshIfIdle(null, _popup ?? main);
        }
        finally { _capture.Release(); }
    }

    private static void RejectPopup(object? sender, IPage popup) => _ = BrowserLogin.CloseTab(popup);

    private void OpenPopup(object? sender, IPage popup)
    {
        lock (_gate)
        {
            if (_done || _popup != null || popup.IsClosed) { _ = BrowserLogin.CloseTab(popup); return; }
            _popup = popup;
            if (_mainDecision?.State == "confirmed") _mainDecision = null;
            _host = null;
            popup.Popup += RejectPopup;
            popup.FileChooser += (_, _) => { };
            popup.FrameNavigated += Navigated;
            popup.Close += PopupClosed;
            popup.Crash += RejectPopup;
        }
        _ = ShowPopup(popup);
    }

    private async Task ShowPopup(IPage popup)
    {
        try
        {
            if (popup.Url == "about:blank")
                await popup.WaitForURLAsync(url => url != "about:blank", new() { WaitUntil = WaitUntilState.Commit, Timeout = 15000 });
            if (login.VisibleHost(popup) != null)
            {
                if (_decisions is { IsCancellationRequested: false } active && login.Decisions is { } decisions)
                    await decisions.Attach(popup, state => DecisionChanged(popup, state), active.Token);
                await Capture(popup).WaitAsync(TimeSpan.FromSeconds(10));
                return;
            }
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException or ObjectDisposedException) { }
        await BrowserLogin.CloseTab(popup);
    }

    private void PopupClosed(object? sender, IPage page)
    {
        lock (_gate)
        {
            if (_done || _popup != page) return;
            _popup = null;
            _popupDecision = null;
            _capturedPopup = null;
            _host = null;
        }
        _ = Refresh(main, RefreshReason.Return);
    }

    // Chromium can lose a cast started at navigation commit. A screenshot
    // alone displays a still image but doesn't restore subsequent updates.
    private void RefreshIfIdle(object? sender, IPage page) => _ = Refresh(page, RefreshReason.Idle);

    private async Task Refresh(IPage page, RefreshReason reason)
    {
        try
        {
            int revision;
            lock (_gate)
            {
                if (_done || _paused || (_popup ?? main) != page) return;
                revision = ++_revision;
            }
            bool Stale()
            {
                lock (_gate)
                    return _done || _paused || revision != _revision || (_popup ?? main) != page || page.IsClosed;
            }
            if (reason == RefreshReason.Return) await page.BringToFrontAsync();
            else if (flow != null && reason != RefreshReason.Blocked)
            {
                // Also handles a fast page that was already ready at Capture.
                // Don't restart on a blank document while scripts are loading.
                if (reason == RefreshReason.Start)
                {
                    try { await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 500 }); }
                    catch (TimeoutException) { }
                }
                // Allow a few compositor ticks, not an entire slow-link RTT.
                await Task.Delay(55);
                if (Stale()) return;
                await _capture.WaitAsync();
                try
                {
                    if (Stale() || login.VisibleHost(page) == null) return;
                    await page.Screencast.StopAsync();
                    await StartCast(page);
                }
                catch (PlaywrightException) { } // The final screenshot can still succeed.
                finally { _capture.Release(); }
                await Task.Delay(150);
            }
            else await Task.Delay(900);
            if (Stale() || login.VisibleHost(page) is not { } host) return;
            var profile = Profile;
            var pixels = await BrowserScreenshot.Capture(page, profile);
            lock (_gate)
            {
                if (revision == _revision && host == login.VisibleHost(page)) Paint(page, pixels, profile);
            }
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException) { }
    }

    public async ValueTask DisposeAsync()
    {
        Complete();
        _decisions?.Dispose();
        login.Blocked -= NavigationBlocked;
        main.Popup -= OpenPopup;
        main.Close -= End;
        main.Crash -= End;
        main.FrameNavigated -= Navigated;
        main.DOMContentLoaded -= RefreshIfIdle;
        if (_popup != null) await BrowserLogin.CloseTab(_popup);
    }
}
