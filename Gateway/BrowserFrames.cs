using System.Diagnostics;

namespace LocateDesk;

// Socket.SendAsync can complete long before a slow client sees the pixels.
// Keep at most two undecoded pictures on the wire and leave the latest one
// in BrowserDisplay's drop-oldest slot, not in a TCP backlog.
internal sealed class BrowserFrames(DisplayBudget? budget = null)
{
    internal readonly record struct Profile(int Width, int Height, int Quality)
    {
        public bool Reduced => Width < Sharp.Width;
    }
    internal static readonly Profile Sharp = new(1920, 1200, 88);
    private static readonly Profile[] Levels = [
        new(1920, 1200, 80), new(1152, 768, 57), new(896, 600, 48), new(768, 512, 42)
    ];
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly long[] _times = new long[2];
    private long _sent, _painted, _lastInput, _first, _settling;
    private int _slow, _fast, _deliveryMs, _level;
    private bool _hidden, _ended, _feedback, _smallFirst, _visible;
    private int _averageBytes;
    private string _mode = "auto";
    // The input loop reads this after accepting each cumulative ACK.
    // A discarded frame releases capacity but carries view zero.
    public int PaintedView { get; private set; }
    private Profile Current => _mode == "sharp" ? Sharp : Levels[_level];
    public Profile Capture
    {
        get { lock (_gate) return Current; }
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
            _deliveryMs = _slow = _fast = 0;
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
        budget?.Change(visible);
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public void Hide(bool hidden)
    {
        lock (_gate)
        {
            _hidden = hidden;
            Visibility(!hidden && !_ended);
            if (!hidden)
            {
                _first = _sent;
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
            _lastInput = Stopwatch.GetTimestamp();
            // Allow a pre-input picture to be replaced before it occupies
            // the wire. One grace period per burst, not per key or wheel tick.
            if (pending && _level > 0 && _deliveryMs >= 100 && (_settling == 0 || feedback && !_feedback))
                _settling = _lastInput;
            _feedback |= feedback;
            Wake();
        }
    }

    public bool Select(string? mode, bool saveData, double handshakeMs = 0)
    {
        lock (_gate)
        {
            var previous = Current;
            // An explicit saving preference remains in effect after fast
            // ACKs. A slow handshake only sets the initial Auto level.
            _mode = mode is "sharp" or "saver" or "ultra" or "video" ? mode : saveData ? "saver" : "auto";
            _slow = _fast = 0;
            _level = _mode == "sharp" ? 0 : handshakeMs >= 125 ? 2 :
                _mode == "saver" || handshakeMs >= 65 ? 1 : 0;
            Wake();
            return previous != Current;
        }
    }

    public bool Painted(long sequence, int view = 0)
    {
        lock (_gate)
        {
            if (sequence <= _painted || sequence > _sent) return false;
            _painted = sequence;
            PaintedView = view;
            Wake();
            if (_hidden) return false;
            // Includes network, queued bytes, and browser decode. Require
            // several samples in either direction to avoid mode oscillation.
            var ms = Stopwatch.GetElapsedTime(_times[sequence % 2]).TotalMilliseconds;
            _deliveryMs = (int)Math.Min(ms, 1000);
            if (_mode is "sharp" or "video") return false;
            // Large backlogs need an immediate reduction. Step up more
            // cautiously so a single small frame can't cause an oscillation.
            if (_level < 2 && ms >= 600)
            {
                _level = 2;
                _slow = _fast = 0;
                return true;
            }
            var downgrade = _level switch { 0 => 170, 1 => 320, 2 => 620, _ => int.MaxValue };
            var upgrade = _level switch { 3 => 300, 2 => 150, 1 => 75, _ => 0 };
            _slow = ms >= downgrade ? _slow + 1 : 0;
            _fast = ms < upgrade ? _fast + 1 : 0;
            if (_slow >= 2) _level++;
            else if (_fast >= 8 && (_level > 1 || _mode != "saver")) _level--;
            else return false;
            _slow = _fast = 0;
            return true;
        }
    }

    public void Sent(int bytes = int.MaxValue)
    {
        lock (_gate)
        {
            _settling = 0;
            _feedback = false;
            _times[++_sent % 2] = Stopwatch.GetTimestamp();
            // Use actual wire sizes (including patches), not raw JPEG sizes.
            if (bytes is > 0 and < int.MaxValue)
                _averageBytes = _averageBytes == 0 ? bytes : (int)((_averageBytes * 3L + bytes) / 4);
            _smallFirst = _sent - _first == 1 && bytes <= 8192;
        }
    }

    private int Delay(long previous, bool inFlight)
    {
        // A page can paint an empty shell before its content. Don't pace
        // startup or input feedback like an unattended live table. Leave
        // capacity between passive updates rather than filling every ACK.
        var now = Stopwatch.GetTimestamp();
        var active = _sent - _first < 2 ||
            _lastInput != 0 && Stopwatch.GetElapsedTime(_lastInput, now).TotalMilliseconds < 450;
        var saver = _level > 0;
        var interval = active ? (saver ? 22 : 4) : PassiveInterval(_mode, saver, _deliveryMs,
            _averageBytes, budget?.Visible ?? 1);
        if (saver && inFlight && !_smallFirst) interval = Math.Max(interval, _deliveryMs / 2);
        var delay = interval - Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
        if (_settling != 0)
        {
            // Cover rendering plus capture/encoding, but only when an
            // older picture is already waiting on a measured slow link.
            var grace = Math.Min(_deliveryMs / 3, 42);
            delay = Math.Max(delay, grace - Stopwatch.GetElapsedTime(_settling, now).TotalMilliseconds);
        }
        return (int)Math.Ceiling(Math.Max(0, delay));
    }

    // Always prefer the latest frame. On an uncongested LAN a changing
    // report should not be treated as idle just because input has stopped.
    // Soft fair share for passive updates only; never queue input for tokens.
    internal static int PassiveInterval(string mode, bool saver, int deliveryMs, int bytes, int visible)
    {
        if (saver || deliveryMs >= 65)
            return Math.Max(deliveryMs + Math.Min(deliveryMs / 2, 300), saver ? 125 : 100);
        var ultra = mode is "ultra" or "video";
        var kbps = Math.Min(ultra ? 64_000 : 18_000, 96_000 / Math.Clamp(visible, 1, 40));
        var share = (int)Math.Min(300, bytes * 8L / kbps);
        return Math.Max(Math.Max(ultra ? 15 : 32, deliveryMs), share);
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
                if (!_hidden && outstanding < (_level > 0 && !priority ? 1 : 2))
                {
                    var previous = _times[_sent % 2];
                    delay = previous == 0 ? 0 : Delay(previous, outstanding != 0);
                    if (delay == 0) return true;
                }
            }
            await _wake.WaitAsync(delay, stop);
        }
    }
}

internal sealed class DisplayBudget
{
    private int _visible;
    internal int Visible => Volatile.Read(ref _visible);
    internal void Change(bool visible) => Interlocked.Add(ref _visible, visible ? 1 : -1);
}
