using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Playwright;

namespace LocateDesk;

internal sealed class BrowserView(WebSocket socket, DisplayBudget? budget = null, VideoPool? pool = null,
    string? device = null, System.Net.IPAddress? peer = null)
{
    public enum Result { Closed, Check, Share }
    // A small, explicit input protocol. No scripts, selectors, file paths,
    // cookie operations, arbitrary navigation destinations or browser commands.
    private sealed record Input(string Type, int X = 0, int Y = 0, int Width = 0, int Height = 0,
        int Dx = 0, int Dy = 0, string? Value = null, int View = 0, BrowserSettings? Settings = null,
        bool Adaptive = false, bool Constrained = false, long Frame = 0, int? Layout = null, long? SharingVersion = null,
        bool Delta = false, int Port = 0, bool Metrics = false, int Tick = 0, int ClientMs = 0,
        int BusyMs = 0, int RestoreMs = 0, int InitialLevel = 0, string? Quality = null, bool Focused = true);
    private BrowserFrames? _flow;
    private FrameDelta? _delta;
    private volatile VideoSession? _video;
    private bool _videoRequested;
    private volatile bool _full;
    private bool _metrics, _auto;
    private int _slowPatches;
    private long _wholeUntil;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private Task _receipt = Task.CompletedTask;
    private long _lastOffer;
    private int _resetDelta;
    private readonly long _started = Stopwatch.GetTimestamp();
    private void StopVideo() => Interlocked.Exchange(ref _video, null)?.Dispose();
    private ICDPSession? _wheel;
    private bool _noDirect;
    private readonly byte[] _buffer = new byte[16384];
    private int _width, _height, _layout, _lastView;
    private (int View, int X, int Y)? _pointer;
    private (int View, int X, int Y)? _press;
    private IPage? _drag;

    private async Task<Input?> Read(CancellationToken stop)
    {
        int used = 0;
        while (used < _buffer.Length)
        {
            var part = await socket.ReceiveAsync(_buffer.AsMemory(used), stop);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            if (part.MessageType != WebSocketMessageType.Text) break;
            used += part.Count;
            if (!part.EndOfMessage) continue;
            try { return JsonSerializer.Deserialize<Input>(_buffer.AsSpan(0, used), JsonSerializerOptions.Web); }
            catch (JsonException) { break; }
            finally { Array.Clear(_buffer, 0, used); }
        }
        throw new DeskError(400, "Invalid browser input.");
    }

    private void Size(Input input)
    {
        _width = Math.Clamp(input.Width, 320, 1920);
        _height = Math.Clamp(input.Height, 200, 1200);
    }

    public async Task<string> Open(Site site, bool setup, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var opened = Stopwatch.GetTimestamp();
        if (await Read(timeout.Token) is not { Type: "open" } open)
            throw new DeskError(400, "Open the shortcut again.");
        Size(open);
        if (open.Adaptive)
        {
            _flow = new(budget, device: device);
            if (open.Delta) _delta = new();
            // First round trip, before the first potentially large image.
            var ms = Stopwatch.GetElapsedTime(opened).TotalMilliseconds;
            _metrics = open.Metrics && !setup;
            var mode = _metrics && open.Quality is "sharp" or "ultra" or "classic" or "saver" ? open.Quality : "auto";
            _full = mode == "classic";
            _auto = mode == "auto" && !open.Constrained;
            _flow.Select(mode, open.Constrained, ms, _metrics ? open.InitialLevel : 0);
            if (_metrics) _flow.Focus(open.Focused);
        }
        if (setup)
        {
            // The socket owns the server snapshot until Publish. Also bind
            // that snapshot to the options the admin originally saw.
            if (open.SharingVersion != site.SharingVersion)
                throw new DeskError(409, "Shared access changed. Close this preview and reopen the website.");
            return site.Url;
        }
        var origin = new Uri(site.Url);
        var root = origin.GetLeftPart(UriPartial.Authority);
        // Treat the requested location as a path, never as a new authority.
        if (open.Value is not { Length: > 0 and <= 4096 } path || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new DeskError(400, "Invalid start page.");
        return root + Destinations.StartPath(origin, root + path);
    }

    public async Task<Result> Run(BrowserLogin login, IPage tab, string start, bool setup, CancellationToken stop)
    {
        try { return await RunTab(login, tab, start, setup, stop); }
        finally
        {
            StopVideo();
            if (_wheel != null)
            {
                try { await _wheel.DetachAsync(); }
                catch (PlaywrightException) { }
                _wheel = null;
            }
        }
    }

    private async Task<Result> RunTab(BrowserLogin login, IPage tab, string start, bool setup, CancellationToken stop)
    {
        using var close = stop.Register(() => _ = BrowserLogin.CloseTab(tab));
        _pointer = null;
        _press = null;
        _drag = null;
        _flow?.Begin();
        await using var display = new BrowserDisplay(login, tab, _flow, _layout, _lastView);
        var prepared = Stopwatch.GetTimestamp();
        await display.Start(start, _width, _height, stop, shared: !setup);
        using var live = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var send = Send(display.Frames, prepared, display.NavigationMs, live.Token);
        var input = Listen(login, display, tab, setup, live.Token);
        var finished = await Task.WhenAny(send, input);
        // A close frame or failed writer must withdraw queued decisions before
        // a slow write (including an optional metrics receipt) can delay teardown.
        display.Complete();
        if (setup && finished == input)
        {
            // Drain the sender before sending the share acknowledgement.
            await send;
            var result = await input;
            if (result != Result.Closed) await display.StopCapture();
            return result;
        }
        await live.CancelAsync();
        try { await input; } catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
        finally
        {
            // The input loop has stopped creating receipts. Both writers now
            // observe the canceled connection, even if one was waiting its turn.
            try { await Task.WhenAll(send, _receipt); }
            catch (OperationCanceledException) when (live.IsCancellationRequested) { }
        }
        return Result.Closed;
    }

    // One WebSocket write at a time. Receipts can travel even on an entirely
    // still page; they never consume picture slots or unblock an unpainted view.
    private async ValueTask Write(byte[] bytes, WebSocketMessageType type, CancellationToken stop)
    {
        await _writer.WaitAsync(stop);
        try { await socket.SendAsync(bytes.AsMemory(), type, true, stop); }
        finally { _writer.Release(); }
    }

    private void Receipt(int tick, int dispatchMs, CancellationToken stop)
    {
        // A slow writer must never queue unbounded replies or hold up input.
        // Samples are optional and expire locally. No input data is echoed.
        if (!_metrics || tick <= 0 || !_receipt.IsCompletedSuccessfully) return;
        var data = dispatchMs < 0
            ? JsonSerializer.SerializeToUtf8Bytes(new { receipt = tick, policy = _flow!.Stats }, JsonSerializerOptions.Web)
            : JsonSerializer.SerializeToUtf8Bytes(new { receipt = tick, dispatchMs });
        _receipt = Write(data, WebSocketMessageType.Text, stop).AsTask();
    }

    private async Task Send(ChannelReader<BrowserDisplay.Picture> frames, long prepared, int navigationMs, CancellationToken stop)
    {
        BrowserDisplay.Notice? notified = null;
        BrowserDisplay.DecisionNotice? decision = null;
        int? level = null;
        var sinceFull = 0;
        long nextTick = 0;
        BrowserFrames.Profile? profile = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        while (await frames.WaitToReadAsync(stop))
        {
            // Don't dequeue before the connection has capacity: intervening
            // frames are obsolete, but the final static picture must survive.
            if (_flow != null && !await _flow.Ready(stop)) return;
            if (!frames.TryRead(out var frame)) continue;
            // A quality change may have arrived while waiting for capacity.
            // Never fill the new slow window with a queued full-size picture.
            var policy = _flow?.Stats ?? default;
            if (_flow != null && frame.Profile != _flow.Capture) continue;
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var reduced = frame.Profile.Reduced;
            if (_flow != null && level != policy.Level)
            {
                var first = level == null;
                level = policy.Level;
                var capabilities = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    stream = reduced ? "saver" : "sharp", delta = _delta != null,
                    metrics = _metrics, policy,
                    video = device != null && peer != null && pool?.Enabled == true,
                    startup = first ? new { prepare = (int)Stopwatch.GetElapsedTime(_started, prepared).TotalMilliseconds,
                        navigation = navigationMs, capture = (int)Stopwatch.GetElapsedTime(prepared).TotalMilliseconds - navigationMs } : null
                }, JsonSerializerOptions.Web);
                await Write(capabilities, WebSocketMessageType.Text, timeout.Token);
            }
            if (frame.View != _lastView)
            {
                _delta?.Reset();
                // Report only the real host, never a URL with sign-in parameters.
                _lastView = frame.View;
                var status = JsonSerializer.SerializeToUtf8Bytes(new
                    { host = frame.Host, popup = frame.Popup, view = frame.View, layout = frame.Layout });
                await Write(status, WebSocketMessageType.Text, timeout.Token);
            }
            if (frame.Blocked is { } notice && !ReferenceEquals(notified, notice))
            {
                notified = notice;
                var warning = JsonSerializer.SerializeToUtf8Bytes(new { blocked = notice.Domain });
                await Write(warning, WebSocketMessageType.Text, timeout.Token);
            }
            if (!ReferenceEquals(frame.Decision, decision))
            {
                decision = frame.Decision;
                var update = JsonSerializer.SerializeToUtf8Bytes(new { decision = decision?.State ?? "clear" });
                await Write(update, WebSocketMessageType.Text, timeout.Token);
            }
            // One writer owns all control messages, key frames and patches.
            // Video is never used for an unpainted or replacement view.
            if (_video is { } video)
            {
                if (frame.View != video.View)
                {
                    if (Interlocked.CompareExchange(ref _video, null, video) == video) video.Dispose();
                    nextTick = 0;
                }
                else
                {
                    var answer = video.TakeAnswer();
                    var started = Stopwatch.GetTimestamp();
                    bool sent = await video.Publish(frame.Data, timeout.Token);
                    if (_video == video && (answer != null || video.Failed || (sent ? Environment.TickCount64 >= nextTick : nextTick != 0)))
                    {
                        var signal = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            rtc = video.Id, answer, live = sent, failed = video.Failed, encoder = video.Encoder
                        });
                        await Write(signal, WebSocketMessageType.Text, timeout.Token);
                        nextTick = sent ? Environment.TickCount64 + 300 : 0;
                        if (video.Failed && Interlocked.CompareExchange(ref _video, null, video) == video) video.Dispose();
                    }
                    if (sent && _video == video)
                    {
                        _delta?.Reset();
                        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                        var wait = 33 - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        if (wait > 0) await Task.Delay(wait, stop);
                        continue;
                    }
                }
            }
            else nextTick = 0;
            if (Interlocked.Exchange(ref _resetDelta, 0) != 0 || profile != frame.Profile || ++sinceFull >= 120)
            {
                sinceFull = 0;
                profile = frame.Profile;
                _delta?.Reset();
            }
            var whole = _full || Environment.TickCount64 < Volatile.Read(ref _wholeUntil);
            if (whole) _delta?.Reset();
            var payload = whole ? frame.Data : _delta?.Encode(frame.Data) ?? frame.Data;
            _flow?.Sent(payload.Length);
            await Write(payload, WebSocketMessageType.Binary, timeout.Token);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (_flow == null) await Task.Delay(50, stop);
        }
    }

    private async Task<Result> Listen(BrowserLogin login, BrowserDisplay display, IPage main, bool setup, CancellationToken stop)
    {
        while (await Read(stop) is { } input)
        {
            stop.ThrowIfCancellationRequested();
            if (_metrics && input.Type == "probe")
            {
                Receipt(input.Tick, -1, stop);
                continue;
            }
            if (_metrics && input.Type == "focus")
            {
                _flow!.Focus(input.Focused);
                continue;
            }
            if (_flow != null && input.Type is "painted" or "quality" or "visibility")
            {
                if (input.Type != "painted")
                {
                    var hadVideo = _video != null;
                    StopVideo();
                    _videoRequested = input.Type == "quality" && input.Value == "video";
                    if (input.Type == "quality")
                    {
                        _full = input.Value == "classic";
                        _auto = input.Value == "auto" && !input.Constrained;
                        _slowPatches = 0;
                        Volatile.Write(ref _wholeUntil, 0);
                    }
                    Interlocked.Exchange(ref _resetDelta, 1);
                    if (hadVideo) display.Repeat(input.View);
                }
                if (input.Type == "visibility") await display.UpdateCapture(input.Value == "hidden");
                else
                {
                    var changed = input.Type == "painted"
                        ? _flow.Painted(input.Frame, input.View, input.ClientMs, input.BusyMs)
                        : _flow.Select(input.Value, input.Constrained);
                    if (_metrics && _auto && input.Type == "painted" && input.View > 0)
                    {
                        // Repeatedly expensive reconstruction on a fast connection:
                        // try whole JPEGs temporarily. Bail out if delivery slows.
                        var delivery = _flow.Stats.DeliveryMs;
                        if (delivery >= 65) Volatile.Write(ref _wholeUntil, 0);
                        _slowPatches = delivery < 50 && input.RestoreMs >= 6 ? _slowPatches + 1 : 0;
                        if (_slowPatches >= 4)
                        {
                            _slowPatches = 0;
                            Volatile.Write(ref _wholeUntil, Environment.TickCount64 + 15000);
                        }
                    }
                    if (changed) await display.UpdateCapture();
                }
                continue;
            }
            if (input.Type == "resize")
            {
                StopVideo();
                if (input.Layout is int next && next != _layout + 1)
                    throw new DeskError(400, "Invalid viewport sequence. Reopen the website.");
                await CancelPress();
                _pointer = null;
                Size(input);
                await display.Resize(_width, _height, ++_layout);
                continue;
            }
            // Both the painted image and the live target must match.
            var painted = _flow == null || input.View == _flow.PaintedView;
            if (input.Type is "check" or "share")
            {
                if (!setup) throw new DeskError(403, "Only the server administrator can share a sign-in.");
                if (!display.OnMain) throw new DeskError(403, "Close the popup before sharing.");
                if (!painted || display.Target(input.View) != main)
                    throw new DeskError(409, "Return to the configured website before sharing.");
                login.Configure(input.Settings);
                if (!login.Approved(login.VisibleHost(main)))
                    throw new DeskError(403, "Return to the configured website before sharing.");
                return input.Type == "share" ? Result.Share : Result.Check;
            }
            if (!painted || display.Target(input.View) is not { } tab) continue;
            if (input.Type == "rtc")
            {
                if (setup || device == null || peer == null || pool?.Enabled != true || !_videoRequested) continue;
                if (_video == null && input.Frame > 0 && input.Value != null &&
                    (_lastOffer == 0 || Environment.TickCount64 - _lastOffer >= 1000))
                {
                    _lastOffer = Environment.TickCount64;
                    var view = input.View;
                    var session = new VideoSession(pool, device, view, input.Frame, _width, _height,
                        input.Value, peer, input.Port, () => display.Repeat(view), stop);
                    _video = session;
                    if (session.Failed) display.Repeat(view);
                }
                continue;
            }
            var started = Stopwatch.GetTimestamp();
            try { await Control(tab, input, tab != main); }
            catch (PlaywrightException) when (tab != main && tab.IsClosed) { }
            Receipt(input.Tick, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, stop);
            // Waking a throttled sender before dispatching a click can put
            // the previous picture in the only free slot on a slow link.
            if (input.Type is not ("down" or "cancel"))
                _flow?.Interacting(display.Frames.TryPeek(out _), input.Type is "up" or "key" or "text" or "scroll");
        }
        return Result.Closed;
    }

    private async Task Control(IPage tab, Input input, bool popup)
    {
        var x = Math.Clamp(input.X, 0, _width - 1);
        var y = Math.Clamp(input.Y, 0, _height - 1);
        // A normal click commits only once a matching release arrives. Sending
        // down immediately and releasing outside the viewport on cancellation
        // still fires a document click in Chromium. Only start a physical press
        // for a drag, with zero click count so its release cannot click.
        if (_press is { } previous && (previous.View != input.View || input.Type is "cancel" or "down" or "scroll"))
            await CancelPress();
        if (input.Type == "cancel" || input.Type == "up" && _press == null) return;
        if (_press is { } start && _drag == null && input.Type is "move" or "up")
        {
            if (Math.Abs(start.X - x) + Math.Abs(start.Y - y) <= 4)
            {
                if (input.Type == "up")
                {
                    _press = null;
                    await tab.Mouse.ClickAsync(start.X, start.Y);
                    _pointer = start;
                }
                return;
            }
            if (_pointer != start) await tab.Mouse.MoveAsync(start.X, start.Y);
            _pointer = start;
            await tab.Mouse.DownAsync(new() { ClickCount = 0 });
            _drag = tab;
        }
        // Playwright retains the mouse position. Repeated presses, releases
        // and wheel ticks at the same spot don't need a second IPC round trip.
        // Never share that position across tabs, popups or resizing.
        // ClickAsync already targets its coordinates. Defer the move until
        // the gesture is known, instead of blocking receipt of the release.
        if (input.Type == "down") { _press = (input.View, x, y); return; }
        if (input.Type == "scroll" && !popup && !_noDirect)
        {
            // Wheel coordinates travel in the same Chromium command as the
            // deltas. Only fall back before dispatch, never replay an input.
            if (_wheel == null)
                try { _wheel = await tab.Context.NewCDPSessionAsync(tab); }
                catch (PlaywrightException) when (!tab.IsClosed) { _noDirect = true; }
            if (_wheel != null)
            {
                _pointer = null;
                await _wheel.SendAsync("Input.dispatchMouseEvent", new()
                {
                    ["type"] = "mouseWheel", ["x"] = x, ["y"] = y,
                    ["deltaX"] = Math.Clamp(input.Dx, -2000, 2000),
                    ["deltaY"] = Math.Clamp(input.Dy, -2000, 2000)
                });
                return;
            }
        }
        if (input.Type is "move" or "up" or "scroll")
        {
            if (_pointer != (input.View, x, y))
            {
                await tab.Mouse.MoveAsync(x, y);
                _pointer = (input.View, x, y);
            }
        }
        else _pointer = null;
        switch (input.Type)
        {
            case "close-popup" when popup: await BrowserLogin.CloseTab(tab); break;
            case "move": break;
            case "up":
                await tab.Mouse.UpAsync(new() { ClickCount = 0 });
                _press = null;
                _drag = null;
                break;
            case "scroll":
                await tab.Mouse.WheelAsync(Math.Clamp(input.Dx, -2000, 2000), Math.Clamp(input.Dy, -2000, 2000));
                break;
            case "text" when input.Value is { Length: > 0 and <= 4096 } text:
                if (text.Length == 1 && char.IsAscii(text[0])) await tab.Keyboard.TypeAsync(text);
                else await tab.Keyboard.InsertTextAsync(text);
                break;
            case "key" when input.Value is "Enter" or "Backspace" or "Tab" or "Shift+Tab" or "Delete"
                or "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Home" or "End"
                or "Escape" or "PageUp" or "PageDown" or "Control+a" or "Control+z" or "Control+y" or "Space":
                await tab.Keyboard.PressAsync(input.Value);
                break;
            case "back": await tab.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit }); break;
            case "forward": await tab.GoForwardAsync(new() { WaitUntil = WaitUntilState.Commit }); break;
            case "reload": await tab.ReloadAsync(new() { WaitUntil = WaitUntilState.Commit }); break;
            default: throw new DeskError(400, "Unsupported browser input.");
        }
    }

    // Never complete an interrupted press at a reflowed control.
    private async Task CancelPress()
    {
        _press = null;
        if (_drag is not { } tab) return;
        _drag = null;
        _pointer = null;
        try
        {
            await tab.Mouse.MoveAsync(-1, -1);
            await tab.Mouse.UpAsync(new() { ClickCount = 0 });
        }
        catch (PlaywrightException) when (tab.IsClosed) { }
    }
}
