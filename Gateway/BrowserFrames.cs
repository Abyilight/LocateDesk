namespace LocateDesk;

// Socket.SendAsync can complete long before a slow client sees the pixels.
// Keep at most two undecoded pictures on the wire and leave the latest one
// in BrowserDisplay's drop-oldest slot, not in a TCP backlog.
internal sealed class BrowserFrames(DisplayBudget? budget = null, TimeProvider? clock = null, string? device = null)
{
    internal readonly record struct Snapshot(int Level, string Reason, int DeliveryMs, int IntervalMs, int Visible);
    internal readonly record struct Profile(int Width, int Height, int Quality)
    {
        public bool Reduced => Width < Sharp.Width;
    }
    internal static readonly Profile Sharp = new(1920, 1200, 88);
    private static readonly Profile[] Levels = [
        new(1920, 1200, 80), new(1152, 768, 57), new(896, 600, 48), new(768, 512, 42)
    ];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly long[] _times = new long[2];
    private long _sent, _painted, _lastInput, _first, _settling;
    private long _ignoreThrough, _lastSample, _healthySince, _busySince, _promotedAt, _retryFrom;
    private int _slow, _fast, _busyCount, _deliveryMs, _paceMs, _clientMs, _clientPaceMs, _level;
    private bool _hidden, _ended, _feedback, _smallFirst, _visible;
    private bool _focused = true;
    private DisplayBudget.Screens? _screens;
    private int _averageBytes;
    private string _mode = "auto", _reason = "normal";
    // The input loop reads this after accepting each cumulative ACK.
    // A discarded frame releases capacity but carries view zero.
    public int PaintedView { get; private set; }
    private Profile Current => _mode == "sharp" ? Sharp : Levels[_level];
    public Profile Capture
    {
        get { lock (_gate) return Current; }
    }
    internal Snapshot Stats
    {
        get
        {
            lock (_gate)
            {
                var visible = budget?.Visible ?? (_visible ? 1 : 0);
                return new(_level, _reason, _deliveryMs, Interval(_clock.GetTimestamp(), visible), visible);
            }
        }
    }

    private double Elapsed(long start, long end) => _clock.GetElapsedTime(start, end).TotalMilliseconds;

    private void ResetSamples()
    {
        // An ACK sent before a mode change or pause may arrive late.
        // Release its slot, but don't rate the new profile using stale work.
        _ignoreThrough = _sent;
        _slow = _fast = _busyCount = 0;
        _lastSample = _promotedAt = _retryFrom = 0;
        _deliveryMs = _paceMs = _clientMs = _clientPaceMs = 0;
    }

    public void Begin()
    {
        lock (_gate)
        {
            _ended = false;
            Visibility(true);
            _averageBytes = 0;
            _hidden = false;
            _feedback = _smallFirst = false;
            _painted = _sent;
            PaintedView = 0;
            _first = _sent;
            _lastInput = _settling = 0;
            ResetSamples();
            _times[0] = _times[1] = 0;
        }
    }

    public void End()
    {
        lock (_gate) { _ended = true; Visibility(false); Wake(); }
    }

    private void Visibility(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        _screens = budget?.Change(device, visible, _focused);
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public void Focus(bool focused)
    {
        lock (_gate)
        {
            if (_focused == focused) return;
            _focused = focused;
            _screens?.Focus(focused);
            Wake();
        }
    }

    public void Hide(bool hidden)
    {
        lock (_gate)
        {
            _hidden = hidden;
            Visibility(!hidden && !_ended);
            if (!hidden)
            {
                ResetSamples();
                _first = _sent;
                _lastInput = 0;
                _settling = 0;
                _feedback = _smallFirst = false;
                Wake();
            }
        }
    }

    public void Interacting(bool pending, bool feedback)
    {
        lock (_gate)
        {
            _lastInput = _clock.GetTimestamp();
            // Allow a pre-input picture to be replaced before it occupies
            // the wire. One grace period per burst, not per key or wheel tick.
            if (pending && _level > 0 && _paceMs >= 100 && (_settling == 0 || feedback && !_feedback))
                _settling = _lastInput;
            _feedback |= feedback;
            Wake();
        }
    }

    public bool Select(string? mode, bool saveData, double handshakeMs = 0, int initialLevel = 0)
    {
        lock (_gate)
        {
            var previous = Current;
            // An explicit saving preference remains in effect after fast
            // ACKs. A slow handshake only sets the initial Auto level.
            _mode = mode is "sharp" or "saver" or "ultra" or "video" ? mode : saveData ? "saver" : "auto";
            ResetSamples();
            var link = handshakeMs >= 125 ? 2 : handshakeMs >= 65 ? 1 : 0;
            var hint = _mode == "auto" && mode == "auto" ? Math.Clamp(initialLevel, 0, 2) : 0;
            _level = _mode is "sharp" or "video" ? 0 : Math.Max(link, _mode == "saver" ? 1 : hint);
            _reason = _mode is "sharp" or "video" || _mode == "saver" && _level == 1 ? "preference" :
                _level == 0 ? "normal" : link >= hint ? "handshake" : "saved";
            Wake();
            return previous != Current;
        }
    }

    // The no-view overload is also used for policy-only acknowledgements.
    public bool Painted(long sequence) => Painted(sequence, 0, 0, 0, true);
    public bool Painted(long sequence, int view, int clientMs = 0, int busyMs = 0) =>
        Painted(sequence, view, clientMs, busyMs, view != 0);

    private bool Painted(long sequence, int view, int clientMs, int busyMs, bool sample)
    {
        lock (_gate)
        {
            if (sequence <= _painted || sequence > _sent) return false;
            _painted = sequence;
            PaintedView = view;
            Wake();
            if (!sample || _hidden || sequence <= _ignoreThrough) return false;
            var now = _clock.GetTimestamp();
            var sent = _times[sequence % 2];
            // A slow first update after minutes of inactivity isn't evidence
            // of sustained pressure. Preserve healthy sparse samples, though.
            if (_lastSample != 0 && Elapsed(_lastSample, sent) > 3000)
                _slow = _deliveryMs = _clientMs = 0;
            // Two old ACKs released together by a paused browser describe
            // one stall, not the cost of the next picture. Allow a fresh
            // sample immediately; Ready still restricts it to one in flight.
            var resumed = _slow == 1 && _reason != "handshake" &&
                sent <= _lastSample && Elapsed(_lastSample, now) <= 25;
            _lastSample = now;
            // Includes transport, queued bytes, decoding and input processing.
            // A single stall must not throttle the next burst. Backpressure
            // still caps the wire, even before there are two matching samples.
            var ms = (int)Math.Clamp(Elapsed(sent, now), 0, 1000);
            clientMs = Math.Clamp(clientMs, 0, ms);
            _paceMs = resumed ? 0 : _deliveryMs == 0 && _reason == "handshake" ? ms : Math.Min(_deliveryMs, ms);
            _clientPaceMs = resumed ? 0 : Math.Min(_clientMs, clientMs);
            _deliveryMs = ms;
            _clientMs = clientMs;
            if (_mode is "sharp" or "video") return false;

            // Busy samples are independent event-loop stalls, not one
            // repeated reading per frame. Don't chase them below level 1.
            if (_busyCount > 0 && Elapsed(_busySince, now) > 2000) _busyCount = 0;
            if (busyMs >= 70)
            {
                if (_busyCount == 0) _busySince = now;
                _busyCount++;
            }
            var downgrade = _level switch { 0 => 170, 1 => 320, 2 => 620, _ => int.MaxValue };
            var upgrade = _level switch { 3 => 300, 2 => 150, 1 => 75, _ => 0 };
            var costly = clientMs >= (_level switch { 0 => 40, 1 => 60, 2 => 90, _ => int.MaxValue });
            var cheap = clientMs < (_level switch { 3 => 45, 2 => 32, _ => 20 });
            _slow = ms >= downgrade || costly ? _slow + 1 : 0;
            if (ms < upgrade && cheap && _busyCount < 2 && busyMs < 70)
            {
                if (_fast++ == 0) _healthySince = now;
            }
            else _fast = 0;

            // A single OS pause can hold both in-flight ACKs. Wait for a
            // third observation before restarting Chromium at a smaller size.
            // A slow handshake gives independent evidence on a cold, slow
            // link. Don't send a third large JPEG there before adapting.
            var slowLink = _slow >= 2 && _reason == "handshake" && _paceMs >= downgrade;
            if (_slow >= 3 || slowLink || _level == 0 && _busyCount >= 3)
            {
                _reason = slowLink ? "delivery" : _slow < 3 ? "busy" :
                    costly && clientMs * 3 >= ms ? "client" : "delivery";
                _level++;
                // When a larger profile immediately fails, avoid alternating
                // between two capture sizes on every handful of pictures.
                _retryFrom = _promotedAt != 0 && Elapsed(_promotedAt, now) < 3000 ? now : 0;
                _promotedAt = 0;
            }
            else if (_level > (_mode == "saver" ? 1 : 0) &&
                (_fast >= 5 || _fast >= 2 && Elapsed(_healthySince, now) >= 600) &&
                (_retryFrom == 0 || Elapsed(_retryFrom, now) >= 5000))
            {
                _level--;
                _reason = _level == 0 ? "normal" : _level == 1 && _mode == "saver" ? "preference" : "recovering";
                _promotedAt = now;
                _retryFrom = 0;
            }
            else return false;
            _slow = _fast = _busyCount = 0;
            _ignoreThrough = _sent;
            return true;
        }
    }

    public void Sent(int bytes = int.MaxValue)
    {
        lock (_gate)
        {
            _settling = 0;
            _feedback = false;
            _times[++_sent % 2] = _clock.GetTimestamp();
            // Use actual wire sizes (including patches), not raw JPEG sizes.
            if (bytes is > 0 and < int.MaxValue)
                _averageBytes = _averageBytes == 0 ? bytes : (int)((_averageBytes * 3L + bytes) / 4);
            _smallFirst = _sent - _first == 1 && bytes <= 8192;
        }
    }

    private int Interval(long now, int visible)
    {
        // A page can paint an empty shell before its content. Don't pace
        // startup or input feedback like an unattended live table. Leave
        // capacity between passive updates rather than filling every ACK.
        var saver = _level > 0;
        // On a congested connection accelerate the actual input response,
        // not the whole burst of frames following it. Keep room for the next
        // action instead of sending a pre-click picture on every mouse move.
        var active = _sent - _first < 2 || _feedback ||
            _lastInput != 0 && Elapsed(_lastInput, now) < 450 && (!saver || _paceMs < 100);
        var interval = active ? (saver ? 22 : 4) : PassiveInterval(_mode, saver, _paceMs, _averageBytes, visible);
        // A trader may be watching this screen while typing in another app.
        // Only yield to another focused viewer on this very same device.
        if (!active && !_focused && _screens?.HasFocus == true) interval = Math.Max(interval, 125);
        if (!_feedback && _sent - _first >= 2)
            interval = Math.Max(interval, _clientPaceMs + _clientPaceMs / 2);
        if (saver && _sent > _painted && !_smallFirst) interval = Math.Max(interval, _paceMs / 2);
        return interval;
    }

    private int Delay(long previous)
    {
        var now = _clock.GetTimestamp();
        var delay = Interval(now, budget?.Visible ?? 1) - Elapsed(previous, now);
        if (_settling != 0)
        {
            // Cover rendering plus capture/encoding, but only when an
            // older picture is already waiting on a measured slow link.
            var grace = Math.Min(_paceMs / 3, 42);
            delay = Math.Max(delay, grace - Elapsed(_settling, now));
        }
        return (int)Math.Ceiling(Math.Max(0, delay));
    }

    // Always prefer the latest frame. On an uncongested LAN a changing
    // report should not be treated as idle just because input has stopped.
    // Soft fair share for passive updates only; never queue input for tokens.
    internal static int PassiveInterval(string mode, bool saver, int deliveryMs, int bytes, int visible)
    {
        // Auto may be reduced while the link has already recovered. Let
        // it collect healthy samples promptly; keep explicit Saver frugal.
        var ultra = mode is "ultra" or "video";
        var kbps = Math.Min(ultra ? 64_000 : 18_000, 96_000 / Math.Clamp(visible, 1, 40));
        var share = (int)Math.Min(300, bytes * 8L / kbps);
        var minimum = mode == "saver" ? 125 : saver ? 40 : ultra ? 15 : 32;
        var margin = Math.Clamp(deliveryMs - 32, 0, Math.Min(300, deliveryMs / 2));
        return Math.Max(Math.Max(minimum, deliveryMs + margin), share);
    }

    public async ValueTask<bool> Ready(CancellationToken stop)
    {
        while (true)
        {
            int delay = -1;
            lock (_gate)
            {
                if (_ended) return false;
                var outstanding = _sent - _painted;
                // Don't make the first content wait for a small loading
                // screen's ACK. Otherwise reserve slot two for feedback.
                var priority = _smallFirst || _feedback && _deliveryMs != 0;
                var constrained = _level > 0 || _deliveryMs >= 170 || _clientPaceMs >= 40;
                if (!_hidden && outstanding < (constrained && !priority ? 1 : 2))
                {
                    var previous = _times[_sent % 2];
                    delay = previous == 0 ? 0 : Delay(previous);
                    if (delay == 0) return true;
                }
            }
            await _wake.WaitAsync(delay, stop);
        }
    }
}

internal sealed class DisplayBudget
{
    // Join/leave only on visibility changes. Pacing does one volatile read,
    // never a dictionary lookup or a lock shared with other viewers.
    internal sealed class Screens
    {
        internal int Count;
        private int _focused;
        internal bool HasFocus => Volatile.Read(ref _focused) > 0;
        internal void Focus(bool focused) => Interlocked.Add(ref _focused, focused ? 1 : -1);
    }
    private readonly Dictionary<string, Screens> _devices = new(StringComparer.Ordinal);
    private int _visible;
    internal int Visible => Volatile.Read(ref _visible);
    internal Screens? Change(string? device, bool visible, bool focused)
    {
        Interlocked.Add(ref _visible, visible ? 1 : -1);
        if (device == null) return null;
        lock (_devices)
        {
            if (!_devices.TryGetValue(device, out var screens))
                _devices.Add(device, screens = new());
            screens.Count += visible ? 1 : -1;
            if (focused) screens.Focus(visible);
            if (screens.Count == 0) _devices.Remove(device);
            return visible ? screens : null;
        }
    }
}
