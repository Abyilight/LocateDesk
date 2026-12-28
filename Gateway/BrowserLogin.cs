using Microsoft.Playwright;

namespace LocateDesk;

// A context belongs to one shortcut. Before publication it is owned exclusively
// by the local preview; a viewer can never create a private setup window.
internal sealed class BrowserLogin : IAsyncDisposable
{
    private readonly IBrowserContext _context;
    private readonly Site _shortcut;
    private readonly Hosting _hosting;
    private readonly SemaphoreSlim _newTab = new(1);
    private static readonly SemaphoreSlim SpareSlots = new(4, 4);
    private readonly Lock _spareGate = new();
    private Spare? _spare;
    private volatile IPage? _setup;
    private IPage? _template;
    public volatile bool Closed;
    public string Host { get; }
    internal ArtemisDecisionQueue? Decisions { get; }
    public BrowserSettings Settings { get; private set; } = new();

    public BrowserLogin(IBrowserContext context, Site shortcut, Hosting hosting)
    {
        _context = context;
        _shortcut = shortcut;
        _hosting = hosting;
        var origin = new Uri(shortcut.Url);
        Host = origin.IdnHost;
        if (ArtemisSite.Matches(origin)) Decisions = new();
        Configure(shortcut.Settings);
    }

    public bool ReadyFor(Site site) => !Closed && ReferenceEquals(site, _shortcut) && _setup == null &&
        (!Settings.TabMode || _template is { IsClosed: false }) &&
        _context.Pages.All(p => p == _template || p.IsClosed);

    internal static bool WebUrl(string address, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? url) =>
        Uri.TryCreate(address, UriKind.Absolute, out url) &&
        url is { Scheme: "https", Port: 443, HostNameType: UriHostNameType.Dns, UserInfo: "", IsLoopback: false }
        && url.IdnHost.Contains('.') && !url.IdnHost.EndsWith('.');

    // Only applied by a local preview. Exact hostnames, not suffixes, domains
    // visited during sign-in, URLs supplied by viewers or wildcard patterns.
    public void Configure(BrowserSettings? options)
    {
        if (options == null) return;
        if (options.Domains is { Length: > 8 })
            throw new DeskError(400, "Use at most eight additional app domains.");
        var domains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in options.Domains ?? [])
        {
            if (name is not { Length: > 0 and <= 253 } || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '.') ||
                name.Split('.').Any(s => s.Length is 0 or > 63 || s.StartsWith('-') || s.EndsWith('-')))
                throw new DeskError(400, "Enter exact app domains, without paths, ports or wildcards.");
            var domain = Destinations.ValidateUrl("https://" + name + "/", _hosting).IdnHost;
            if (domain != Host) domains.Add(domain);
        }
        string? start = null;
        if (!string.IsNullOrWhiteSpace(options.StartUrl))
        {
            // A manually chosen landing page, never the sign-in URL captured
            // from the browser. Allow a simple SPA route but no query or token.
            var parts = options.StartUrl.Trim().Split('#', 2);
            var address = Destinations.ValidateUrl(parts[0], _hosting);
            if (address.IdnHost != Host && !domains.Contains(address.IdnHost))
                throw new DeskError(400, "The start page must be on one of this app's domains.");
            if (parts.Length > 1 && (parts[1].Length > 1024 || !parts[1].StartsWith('/') ||
                parts[1].StartsWith("//", StringComparison.Ordinal) ||
                parts[1].Any(c => !char.IsAsciiLetterOrDigit(c) && !"/-._~".Contains(c))))
                throw new DeskError(400, "Use a simple app path such as #/dashboard without parameters.");
            start = address.AbsoluteUri + (parts.Length > 1 ? "#" + parts[1] : "");
        }
        Settings = new(options.TabMode, [.. domains], start);
    }

    public bool Approved(string? host) => host != null && (host == Host || Settings.Domains?.Contains(host) == true);

    public string StartPage(string requested)
    {
        if (Settings.StartUrl == null) return requested;
        // A typed deep link is already bound to the original host by Open().
        // Only replace a launch of the shortcut itself.
        var url = new Uri(requested);
        return url.IdnHost == Host && url.PathAndQuery == new Uri(_shortcut.Url).PathAndQuery && url.Fragment == ""
            ? Settings.StartUrl : requested;
    }

    // Chromium may not have created a frame yet for the first request of a
    // popup. Only a completely private context may follow a sign-in provider.
    public bool Allows(IRequest request, Uri url) =>
        !request.IsNavigationRequest || Approved(url.IdnHost) || _setup is { IsClosed: false };

    public event Action<IPage, string>? Blocked;
    public bool KeepCurrentPage(IRequest request, Uri url)
    {
        IFrame frame;
        try { frame = request.Frame; }
        catch (PlaywrightException) { return false; } // A new popup has no document to keep.
        if (frame != frame.Page.MainFrame || VisibleHost(frame.Page) == null) return false;
        Blocked?.Invoke(frame.Page, url.IdnHost);
        return true;
    }

    // Recheck redirects at the actual top-level document before frames/input.
    public string? VisibleHost(IPage page) => WebUrl(page.Url, out var url) &&
        (Approved(url.IdnHost) || _setup is { IsClosed: false }) ? url.IdnHost : null;

    private sealed class Spare(Task<IPage> opening)
    {
        public Task<IPage> Opening { get; } = opening;
        public TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One never-navigated tab per published context; no document, session
    // or history is moved between contexts. Abandoned viewer loads expire.
    internal bool WarmTab()
    {
        lock (_spareGate)
        {
            if (Closed || _setup != null || _spare != null || !SpareSlots.Wait(0)) return false;
            _spare = new Spare(CreateTab(false));
            _ = Expire(_spare);
            return true;
        }
    }

    private async Task Expire(Spare spare)
    {
        try
        {
            await spare.Claimed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            lock (_spareGate)
            {
                if (_spare != spare) return; // Claimed concurrently with timeout.
                _spare = null;
            }
            if (await TakeBlank(spare) is { } page) await CloseTab(page);
        }
        finally { SpareSlots.Release(); }
    }

    private static async Task<IPage?> TakeBlank(Spare spare)
    {
        try
        {
            var page = await spare.Opening;
            if (!page.IsClosed && page.Url == "about:blank") return page;
            await CloseTab(page);
        }
        catch (Exception e) when (e is PlaywrightException or DeskError or TimeoutException or ObjectDisposedException) { }
        return null;
    }

    public async Task<IPage> NewTab(bool privateSetup = false)
    {
        if (!privateSetup)
        {
            Spare? spare;
            lock (_spareGate)
            {
                spare = _spare;
                _spare = null;
            }
            if (spare != null)
            {
                spare.Claimed.TrySetResult();
                if (await TakeBlank(spare) is { } page) return page;
            }
        }
        return await CreateTab(privateSetup);
    }

    private async Task<IPage> CreateTab(bool privateSetup)
    {
        IPage tab;
        if (privateSetup || !Settings.TabMode) tab = await _context.NewPageAsync();
        else
        {
            // Each popup event has exactly one waiting viewer, even when several
            // devices connect at once. No page code runs in the blank parent.
            await _newTab.WaitAsync();
            try
            {
                if (_template is not { IsClosed: false } blank)
                    throw new DeskError(409, "Tab sign-in ended. Sign in again on the server.");
                tab = await DetachedChild(blank);
            }
            finally { _newTab.Release(); }
        }
        if (privateSetup)
        {
            _setup = tab;
            tab.Close += (_, page) => { if (_setup == page) _setup = null; };
        }
        tab.SetDefaultNavigationTimeout(25000);
        tab.FileChooser += (_, _) => { }; // No server file picker.
        return tab;
    }

    // The browser itself opens a new tab, inheriting tab-scoped site state as
    // it normally would. Never read, export, log or inject storage values. Sever
    // the opener before loading any website. No document/history is inherited.
    private static async Task<IPage> DetachedChild(IPage blank)
    {
        if (blank.Url != "about:blank") throw new DeskError(409, "Could not prepare tab mode.");
        var tab = await blank.RunAndWaitForPopupAsync(() => blank.EvaluateAsync("""
            () => {
                if (location.href !== 'about:blank') throw new Error('Not a blank page');
                const child = window.open('about:blank', '_blank');
                child.opener = null;
            }
            """), new() { Timeout = 5000 });
        if (tab.Url == "about:blank" && await tab.EvaluateAsync<bool>("window.opener === null")) return tab;
        await CloseTab(tab);
        throw new DeskError(409, "Could not prepare an independent tab.");
    }

    public async Task FinishPreviewTab(IPage tab, bool check)
    {
        if (!Approved(VisibleHost(tab)))
            throw new DeskError(403, "Return to the configured website before sharing.");
        if (tab == _setup && (check || Settings.TabMode))
        {
            // Discard the entire sign-in document before creating the empty
            // template. Keep it during a check so the admin can try tab mode
            // without re-entering credentials if a normal new tab signs out.
            await tab.GotoAsync("about:blank");
            _template = await DetachedChild(tab);
        }
        await tab.CloseAsync();
        _setup = null;
        foreach (var leftover in _context.Pages.Where(p => p != _template).ToArray()) await CloseTab(leftover);
        if (!check && !Settings.TabMode && _template != null)
        {
            await _template.CloseAsync();
            _template = null;
        }
    }

    public static async Task CloseTab(IPage tab)
    {
        try { await tab.CloseAsync(); }
        catch (PlaywrightException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _context.CloseAsync(); }
        catch (PlaywrightException) { }
    }
}
