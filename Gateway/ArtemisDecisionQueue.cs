using Microsoft.Playwright;
using static LocateDesk.ArtemisDecisions;

namespace LocateDesk;

// One FIFO per shared login, not per device or per gateway. A slot holds a
// browser's paused request, never a copy that can be retried or replayed.
internal sealed class ArtemisDecisionQueue
{
    private sealed class Entry(IPage page, Dictionary<string, string> choices)
    {
        internal readonly IPage Page = page;
        internal readonly Dictionary<string, string> Choices = choices;
        internal readonly TaskCompletionSource<bool> Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock _gate = new();
    private readonly List<Entry> _line = [];
    private readonly Dictionary<string, long> _sent = new(StringComparer.Ordinal);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _receiptTimeout;
    private bool _draining;

    internal ArtemisDecisionQueue(TimeSpan? receiptTimeout = null) =>
        _receiptTimeout = receiptTimeout ?? TimeSpan.FromSeconds(20);

    private string? Join(Entry entry)
    {
        lock (_gate)
        {
            if (_draining) return "stopped";
            if (_line.Any(e => e.Page == entry.Page)) return "busy";
            if (_line.Count >= 32) return "full";
            long now = Environment.TickCount64;
            foreach (var id in _sent.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) _sent.Remove(id);
            if (entry.Choices.Keys.Any(_sent.ContainsKey) ||
                _line.Any(e => e.Choices.Keys.Any(entry.Choices.ContainsKey))) return "duplicate";
            _line.Add(entry);
            if (_line.Count == 1) entry.Turn.SetResult(true);
            return null;
        }
    }

    // Do not release the slot on timeout while Chromium still has a live
    // request. Close the queue to new decisions until it finishes or fails.
    private void Drain()
    {
        lock (_gate)
        {
            _draining = true;
            foreach (var waiting in _line.Skip(1)) waiting.Turn.TrySetResult(false);
            _line.RemoveRange(1, _line.Count - 1);
        }
    }

    private void Leave(Entry entry, bool sent = false, bool confirmed = false)
    {
        lock (_gate)
        {
            bool first = _line.Count != 0 && _line[0] == entry;
            if (!_line.Remove(entry) || !first) return;
            // Suppress a second click (even in another tab) after dispatch,
            // including when the site might have processed a lost reply.
            if (sent)
                foreach (var id in entry.Choices.Keys) _sent[id] = Environment.TickCount64 + 300_000;
            if (sent && !confirmed)
            {
                foreach (var waiting in _line) waiting.Turn.TrySetResult(false);
                _line.Clear();
                _draining = false;
            }
            else if (_line.Count != 0) _line[0].Turn.TrySetResult(true);
        }
    }

    private static IRequest Original(IRequest request)
    {
        while (request.RedirectedFrom is { } previous) request = previous;
        return request;
    }

    private static bool MainFrame(IPage page, IRequest request)
    {
        try { return request.Frame == page.MainFrame; }
        catch (PlaywrightException) { return false; } // No document to associate with this request.
    }

    private static bool ChangesOffer(IRequest request) => request.IsNavigationRequest ||
        (request.Method is "POST" or "DELETE" && (Endpoint(request.Url) || CancelEndpoint(request.Url)));

    internal Task Attach(IPage page, Action<string> report, CancellationToken stop)
    {
        // null means a new document with no observed quote: only then may
        // we use its countdown. A cancelled, pending or failed quote must
        // not be revived by an old countdown still visible during rendering.
        var invalid = Task.FromResult<Dictionary<string, Item>?>(null);
        Task<Dictionary<string, Item>?>? offers = null;
        IRequest? latestQuote = null;
        page.Request += (_, request) =>
        {
            if (!ChangesOffer(request) || !MainFrame(page, request)) return;
            latestQuote = request.Method == "POST" && Endpoint(request.Url) ? request : null;
            offers = invalid;
        };
        page.Response += (_, response) =>
        {
            // Inertia can follow a POST with a 303 and a partial GET. A
            // superseded POST must not replace the newer offer on arrival.
            if (response.Status != 200) return;
            if (latestQuote != null && Endpoint(response.Url) && Original(response.Request) == latestQuote)
            {
                latestQuote = null;
                offers = Items(response);
            }
            else if (response.Request is { IsNavigationRequest: true, Method: "GET" } document &&
                MainFrame(page, document)) offers = null;
        };
        return page.RouteAsync(Endpoint, async route =>
        {
            var request = route.Request;
            if (request.Method != "PUT")
            {
                await route.FallbackAsync();
                return;
            }
            // Falling back here would send a stale decision outside the FIFO.
            if (stop.IsCancellationRequested || !MainFrame(page, request) || !Endpoint(page.Url))
            {
                report("withdrawn");
                await Abort(route);
                return;
            }
            var choices = Choices(request.PostDataBuffer);
            var entry = choices == null ? null : new Entry(page, choices);
            var reason = entry == null ? "invalid" : Join(entry);
            if (entry == null || reason != null)
            {
                if (reason != "busy") report(reason!);
                await Abort(route);
                return;
            }
            await Submit(entry, route, offers, report, stop);
        });
    }

    private static async Task Abort(IRoute route)
    {
        try { await route.AbortAsync("aborted"); }
        catch (PlaywrightException) { } // Tab closed during withdrawal.
    }

    // A tab opened directly on an existing offer has no preceding quote
    // response. Read just the displayed countdown, never cookies or inputs.
    private static async Task<TimeSpan> Remaining(Entry entry, Task<Dictionary<string, Item>?>? offers,
        CancellationToken stop)
    {
        if (offers != null)
        {
            if (await offers.WaitAsync(stop) is not { } items) return TimeSpan.Zero;
            var earliest = DateTimeOffset.MaxValue;
            foreach (var id in entry.Choices.Keys)
            {
                if (!items.TryGetValue(id, out var item) || item.Status != "offered")
                    return TimeSpan.Zero;
                if (item.Expires is { } expires && expires < earliest) earliest = expires;
            }
            if (earliest != DateTimeOffset.MaxValue) return earliest - DateTimeOffset.UtcNow;
        }
        var seconds = await entry.Page.EvaluateAsync<int>("""
            () => {
              for (const p of document.querySelectorAll("p")) {
                const m = /^Offer expires in (\d{1,4}):([0-5]\d)$/.exec(p.textContent.trim());
                if (m && p.getClientRects().length && getComputedStyle(p).visibility === "visible")
                  return Number(m[1]) * 60 + Number(m[2]);
              }
              return 0;
            }
            """).WaitAsync(stop);
        // The displayed clock rounds up and may be one tick behind.
        return TimeSpan.FromSeconds(seconds - 2);
    }

    private async Task Submit(Entry entry, IRoute route, Task<Dictionary<string, Item>?>? offers,
        Action<string> report, CancellationToken stop)
    {
        var page = entry.Page;
        var request = route.Request;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stop);
        void Withdraw()
        {
            try { waiting.Cancel(); } catch (ObjectDisposedException) { }
        }
        void Closed(object? _, IPage p) => Withdraw();
        void Navigated(object? _, IFrame frame) { if (frame == page.MainFrame) Withdraw(); }
        void Changed(object? _, IRequest r)
        {
            if (r != request && ChangesOffer(r) && MainFrame(page, r)) Withdraw();
        }
        void Failed(object? _, IRequest r) { if (r == request) Withdraw(); }
        page.Close += Closed;
        page.Crash += Closed;
        page.FrameNavigated += Navigated;
        page.Request += Changed;
        page.RequestFailed += Failed;
        bool sent = false;
        string outcome = "withdrawn";
        try
        {
            waiting.CancelAfter(MaxWait);
            var remaining = await Remaining(entry, offers, waiting.Token);
            if (remaining <= TimeSpan.Zero) { outcome = "expired"; return; }
            var deadline = Environment.TickCount64 + (long)remaining.TotalMilliseconds;
            var turn = entry.Turn.Task;
            bool queued = !turn.IsCompleted;
            if (queued) report("queued");
            if (!await (remaining < MaxWait ? turn.WaitAsync(remaining, waiting.Token) : turn.WaitAsync(waiting.Token)))
            { outcome = "stopped"; return; }
            if ((queued && await Remaining(entry, offers, waiting.Token) <= TimeSpan.Zero) ||
                Environment.TickCount64 >= deadline) { outcome = "expired"; return; }
            if (page.IsClosed || request.Failure != null || !Endpoint(page.Url)) return;
            waiting.Token.ThrowIfCancellationRequested();

            // Playwright continues to BrowserHost's egress route only after
            // this handler returns. Arm the observer BEFORE falling back.
            var receipt = new TaskCompletionSource<IResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Observe(entry, request, receipt, report);
            sent = true;
            report("sending");
            try { await route.FallbackAsync(); }
            catch (PlaywrightException) { receipt.TrySetResult(null); }
        }
        catch (TimeoutException) { outcome = "expired"; }
        catch (Exception ex) when (ex is OperationCanceledException or PlaywrightException) { }
        finally
        {
            page.Close -= Closed;
            page.Crash -= Closed;
            page.FrameNavigated -= Navigated;
            page.Request -= Changed;
            page.RequestFailed -= Failed;
            if (!sent)
            {
                Leave(entry);
                report(outcome);
                await Abort(route);
            }
        }
    }

    private async Task Observe(Entry entry, IRequest request, TaskCompletionSource<IResponse?> receipt, Action<string> report)
    {
        var page = entry.Page;
        IResponse? final = null;
        void Closed(object? _, IPage p) => receipt.TrySetResult(null);
        void Failed(object? _, IRequest r) { if (Original(r) == request) receipt.TrySetResult(null); }
        void Received(object? _, IResponse response)
        {
            if (Original(response.Request) == request &&
                (response.Status is not (301 or 302 or 303 or 307 or 308) || !response.Headers.ContainsKey("location")))
                final = response;
        }
        void Finished(object? _, IRequest r) { if (r == final?.Request) receipt.TrySetResult(final); }
        page.Close += Closed;
        page.Crash += Closed;
        page.RequestFailed += Failed;
        page.Response += Received;
        page.RequestFinished += Finished;
        // Close/failure could race the handoff from the waiting observers.
        if (page.IsClosed || request.Failure != null) receipt.TrySetResult(null);
        bool confirmed = false, timedOut = false;
        using var deadline = new CancellationTokenSource(_receiptTimeout);
        try
        {
            var response = await receipt.Task.WaitAsync(deadline.Token);
            if (response != null) confirmed = Confirmed(entry.Choices, await Items(response).WaitAsync(deadline.Token));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            timedOut = true;
            Drain();
            report("unknown");
            await receipt.Task;
        }
        finally
        {
            page.Close -= Closed;
            page.Crash -= Closed;
            page.RequestFailed -= Failed;
            page.Response -= Received;
            page.RequestFinished -= Finished;
            Leave(entry, sent: true, confirmed);
            if (!timedOut) report(confirmed ? "confirmed" : "unknown");
        }
    }
}
