using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;

namespace LocateDesk;

public sealed class DeskError(int status, string message) : Exception(message)
{
    public int Status => status;
}

/// <summary>Rename a device or replace its assignments using the access version from the admin view.
/// Address is only used to select a discovered, unconfigured device.</summary>
public sealed record DeviceChange(string Action, string? Name = null, string[]? Sites = null, string? Address = null,
    long? AccessVersion = null);
/// <summary>Confirmed changes for the entire list: rule IDs, or observed addresses for unsaved devices.</summary>
public sealed record UpdateAllDevicesRequest(string Action, string[]? Targets);
/// <summary>Change a shortcut. Replacing the device selection requires its admin access version.</summary>
public sealed record SiteChange(string Action, string? Name, string? Url, string? Bearer, string[]? DeviceIds = null,
    long? AccessVersion = null);
public record Login(string? User, string? Password, bool Setup);
/// <summary>Current credentials and the replacement password for the signed-in administrator.</summary>
public sealed record UpdatePasswordRequest(string? CurrentPassword, string? NewPassword);
public record Access(Site Site, CancellationToken Revoked, string Device, CookieContainer? UpstreamCookies = null)
{
    internal BrowserLogin? Login { get; init; }
}
public record Handoff(string Device, Site Site, string Authority, DateTimeOffset Until, string Start);

public sealed class DeskState
{
    private readonly object _gate = new();
    private readonly Database _db;
    private readonly Hosting _hosting;
    private readonly IDataProtector _secrets;
    // Keyed by canonical socket address. Id identifies this particular rule for grants and edits.
    private readonly Dictionary<string,Device> _devices;
    private readonly Dictionary<string,Site> _sites;
    // Only the choice of mode is durable. Browser profiles and admin previews are never serialized.
    private readonly Dictionary<string,BrowserLogin> _logins = new();
    private readonly Dictionary<string,int> _lanPorts;
    private sealed class Presence
    {
        public DateTimeOffset At;
        public DateTimeOffset RecentUntil;
        public int Streams;
        public bool Online => Streams > 0 || RecentUntil > Now;
    }
    private readonly Dictionary<string,Presence> _activity = new();
    private readonly Dictionary<string,DateTimeOffset> _admins = new();
    private readonly Dictionary<string,Handoff> _tickets = new();
    private sealed record Grant(string Device, Site Site, string Authority, DateTimeOffset Until,
        CancellationTokenSource Stop, CookieContainer? UpstreamCookies);
    private readonly Dictionary<string,Grant> _grants = new();
    private readonly PasswordHasher<string> _hasher = new();
    private string? _password;
    private TaskCompletionSource _changed = Signal();
    private TaskCompletionSource _adminChanged = Signal();
    public static string RandomId(int bytes = 32) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    public DeskState(Database db, Hosting hosting, IDataProtectionProvider protection)
    {
        _db = db;
        _hosting = hosting;
        _secrets = protection.CreateProtector("site-secret.v1");
        _password = db.Load<string>("settings").GetValueOrDefault("admin");
        _devices = db.LoadDevices();
        _sites = db.LoadSites();
        // Upgrade only the old default label, never a custom name or assignment.
        foreach (var site in _sites.Values.Where(s => s is { Url: TestSite.Url, Name: "Login test" }).ToArray())
            _sites[site.Id] = site with { Name = "Test site" };
        _lanPorts = db.Load<int>("lan-port");
        if (!string.IsNullOrEmpty(hosting.TestSitesDirectory))
        {
            foreach (var site in new[] {
                new Site("pulse", "Signal monitor", "/", true, null),
                new Site("board", "Team board", "/", true, null)
            })
            {
                if (_sites.TryAdd(site.Id, site)) db.Write("site", site.Id, site, null);
            }
        }
        else
        {
            // Retired built-ins may still be stored in an upgraded database.
            // Leave their port reservations intact and never broaden a device's scope.
            _sites.Remove("pulse");
            _sites.Remove("board");
        }
    }

    public Task Changes(bool admin) { lock (_gate) return admin ? _adminChanged.Task : _changed.Task; }

    // Read the value and subscribe under one lock: no missed login between
    // loading the page and opening the socket, or between successive updates.
    internal (string? Code, Task Changed)? WatchTest(Access access)
    {
        lock (_gate)
        {
            if (access.Revoked.IsCancellationRequested ||
                _sites.GetValueOrDefault(access.Site.Id) is not { Url: TestSite.Url, Enabled: true, Shared: false } site ||
                !site.Includes(access.Device)) return null;
            return (site.TestLoginCode, _changed.Task);
        }
    }
    public bool NeedsSetup { get { lock (_gate) return _password is null; } }
    internal bool HasBrowserSites { get { lock (_gate) return _sites.Values.Any(s => s.Enabled && s.Browser); } }
    private void Notify(bool adminOnly = false)
    {
        _adminChanged.TrySetResult();
        _adminChanged = Signal();
        if (adminOnly) return;
        _changed.TrySetResult();
        _changed = Signal();
    }

    public string Login(Login form, bool local, string address)
    {
        string? current;
        lock (_gate) current = _password;
        if (form.Setup && (!local || current != null)) throw new DeskError(403, "Initial setup is available only on the server, before an admin account exists.");
        if (current is null && !form.Setup) throw new DeskError(409, "Set an admin password on the server first.");
        if (form.Password is not { Length: >= 6 and <= 128 } password || form.User != "admin")
            throw new DeskError(400, form.Setup ? "The password must be 6 to 128 characters long." : "Incorrect username or password.");
        if (current != null && _hasher.VerifyHashedPassword("admin", current, password) == PasswordVerificationResult.Failed)
            throw new DeskError(401, "Incorrect username or password.");
        string hash = current ?? _hasher.HashPassword("admin", password);
        lock (_gate)
        {
            if (_password != current) throw new DeskError(409, "Admin settings changed. Sign in again.");
            _db.Write("settings", "admin", hash, new(Now, form.Setup ? "Admin account created" : "Admin signed in", "admin", address));
            _password = hash;
            Notify();
            return NewSession();
        }
    }

    private string NewSession()
    {
        var key = RandomId();
        _admins[key] = Now.AddHours(8);
        return key;
    }

    public string UpdatePassword(string? session, UpdatePasswordRequest form, string address)
    {
        string? current;
        lock (_gate) current = _password;
        if (form.NewPassword is not { Length: >= 6 and <= 128 } password)
            throw new DeskError(400, "The new password must be 6 to 128 characters long.");
        if (current == null || form.CurrentPassword is not { Length: >= 6 and <= 128 } old ||
            _hasher.VerifyHashedPassword("admin", current, old) == PasswordVerificationResult.Failed)
            throw new DeskError(400, "The current password is incorrect.");
        var hash = _hasher.HashPassword("admin", password);
        lock (_gate)
        {
            if (_password != current || !IsAdmin(session)) throw new DeskError(401, "Sign in to the admin console again.");
            _db.Write("settings", "admin", hash, new(Now, "Password changed", "admin", address));
            _password = hash;
            _admins.Clear();
            // A refresh before the replacement cookie is delivered would log this browser out too.
            return NewSession();
        }
    }

    public bool IsAdmin(string? key)
    {
        lock (_gate) return key != null && _admins.TryGetValue(key, out var until) && until > Now;
    }

    public void Logout(string? key)
    {
        lock (_gate) if (key != null) _admins.Remove(key);
    }

    private const int DeviceLimit = 500;

    private Device NewDevice(DevicePeer peer, bool connected)
    {
        if (_devices.Count >= DeviceLimit && !_devices.ContainsKey(peer.Address))
            throw new DeskError(429, "Device limit reached. Ask an administrator to remove unused devices.");
        return new(RandomId(16), "", peer.Address, connected ? Now : null, "pending", null,
            HostName: peer.HostName, Mac: peer.Mac);
    }

    private SiteSummary SiteView(Site site) =>
        new(site.Id, site.Name, site.Url, site.Enabled, site.Demo, site.Shared, site.TestLoginCode,
            !site.Browser ? null : _logins.ContainsKey(site.Id) ? "active" : "waiting");

    // A site's own selection can narrow a device's assignments, never expand
    // them. A manually entered, unlisted address has no managed login.
    private static bool Allowed(Device d, Site s) =>
        d.Status == "active" && s.Enabled &&
        (s.OnDemand || ((d.Sites == null || d.Sites.Contains(s.Id)) && s.Includes(d.Id)));

    private Site? CurrentSite(Device d, Site issued)
    {
        var site = issued.OnDemand ? issued : _sites.GetValueOrDefault(issued.Id);
        return site != null && Allowed(d, site) && site.OriginId == issued.OriginId &&
            (!site.Browser || _logins.ContainsKey(site.Id)) ? site : null;
    }

    // Called under _gate. Ordinary HTTP requests count briefly; idle open streams remain online.
    private Presence Seen(Device d)
    {
        if (!_activity.TryGetValue(d.Id, out var activity)) _activity[d.Id] = activity = new();
        if (!activity.Online) Notify(adminOnly: true);
        activity.At = Now;
        activity.RecentUntil = activity.At.AddSeconds(45);
        return activity;
    }

    private sealed class Connection(DeskState owner, string id) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!owner._activity.TryGetValue(id, out var activity) || --activity.Streams != 0) return;
                activity.At = Now;
                activity.RecentUntil = activity.At;
                owner.Notify(adminOnly: true);
            }
        }
    }

    public IDisposable? Track(DevicePeer peer, string? expectedId = null)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(peer.Address, out var d) || d.Created == null || !peer.Matches(d) ||
                (expectedId != null && expectedId != d.Id)) return null;
            Seen(d).Streams++;
            return new Connection(this, d.Id);
        }
    }

    public ClientDevice? Client(DevicePeer peer, bool join = false, Uri? portal = null)
    {
        lock (_gate)
        {
            var ip = peer.Address;
            var d = _devices.GetValueOrDefault(ip);
            if (d == null && !join) return null;
            if (d?.Mac != null && peer.Mac == null)
                throw new DeskError(403, "Could not verify this device’s network address. Try reconnecting later.");
            if (d == null || !peer.Matches(d))
            {
                // A different network adapter took the address. Do not transfer the old rule or grants.
                var fresh = NewDevice(peer, true);
                _db.Write("machine", ip, fresh, new(Now, d == null ? "Device connected" : "Device changed, approval required", fresh.DisplayName(), ip));
                if (d != null) Retire(d);
                _devices[ip] = d = fresh;
            }
            d = RecordContact(d, peer);
            var sites = _sites.Values.Where(s => Allowed(d, s)).Select(s =>
                s.Demo && portal != null && !Hosting.IsIpPortal(portal)
                    ? SiteView(s) with { Url = Hosting.SiteUri(portal, s.Id, portal.Port).AbsoluteUri } : SiteView(s));
            return new(d.DisplayName(), d.Status, sites.ToArray());
        }
    }

    // Only after checking the peer under _gate. First contact pins the observed
    // adapter and timestamps a pre-approval without changing its permissions.
    private Device RecordContact(Device d, DevicePeer peer)
    {
        // GatewayInventory owns name discovery. Never send a connected peer's
        // address to the system DNS resolver, including when discovery is off.
        var activity = Seen(d);
        if (d.Created == null || d.Mac != peer.Mac || activity.At - (d.SeenAt ?? d.Created) >= TimeSpan.FromMinutes(1))
        {
            d = d with { Created = d.Created ?? activity.At, SeenAt = activity.At, Mac = peer.Mac };
            _db.Write("machine", d.Address, d, null);
            _devices[d.Address] = d;
        }
        return d;
    }

    // Snapshot only. Network checks must never hold the shared grant lock.
    internal Dictionary<string,bool> DeviceActivity()
    {
        lock (_gate) return _devices.Values.ToDictionary(d => d.Address, d => _activity.GetValueOrDefault(d.Id)?.Online == true);
    }

    public Dashboard Overview(string current)
    {
        lock (_gate)
        {
            var devices = _devices.Values.OrderByDescending(d => d.Created).Select(d =>
            {
                var activity = _activity.GetValueOrDefault(d.Id);
                return new DeviceRow(d.Id, d.DisplayName(), d.Address, d.Created, activity?.At ?? d.SeenAt ?? d.Created,
                    activity?.Online ?? false, d.Status, d.Sites?.Where(_sites.ContainsKey).ToArray(), d.Name.Length > 0,
                    d.HostName, d.AccessVersion);
            }).ToArray();
            var known = devices.Select(d => d.Id).ToHashSet();
            var sites = _sites.Values.Select(site => SiteView(site) with
            {
                DeviceIds = site.DeviceIds?.Where(known.Contains).ToArray(),
                AccessVersion = site.AccessVersion,
                SharingVersion = site.SharingVersion,
                Settings = site.Settings
            }).ToArray();
            return new(devices, sites, _db.History().Select(e => e.ForDisplay(_devices.Values)).ToArray(),
                _hosting.Lan?.AbsoluteUri, current);
        }
    }

    private static string Name(string? value)
    {
        if (value?.Trim() is not { Length: > 0 and <= 48 } name || name.Any(char.IsControl))
            throw new DeskError(400, "Enter a name between 1 and 48 characters long.");
        return name;
    }

    private void Retire(Device d)
    {
        _activity.Remove(d.Id);
        Revoke((device, _) => device == d.Id);
    }

    public void EditDevice(string id, DeviceChange edit, string ip, DevicePeer? listed = null)
    {
        lock (_gate)
        {
            Device d;
            if (id == "new" && listed != null && edit.Action != "remove")
            {
                if (_devices.ContainsKey(listed.Address)) throw new DeskError(409, "The device status changed. Review it and try again.");
                d = NewDevice(listed, false);
            }
            else d = _devices.Values.FirstOrDefault(device => device.Id == id) ?? throw new DeskError(404, "Device not found.");
            // Compare the original dialog's version under the same lock as the write.
            // A rename never needs to replay the device's shortcut selection.
            if (edit.Action == "edit" && id != "new" && edit.AccessVersion != d.AccessVersion)
                throw new DeskError(409, "Shortcut assignments changed. Reopen device settings to review them.");
            if (edit.Sites?.Any(s => !_sites.ContainsKey(s)) == true) throw new DeskError(400, "Website not found.");
            var (next, action) = edit.Action switch
            {
                "allow" => (d with { Status = "active" }, "Access allowed"),
                "deny" => (d with { Status = "blocked" }, "Access blocked"),
                "rename" when id != "new" => (d with { Name = Name(edit.Name) }, "Device updated"),
                "edit" => (d with
                {
                    Name = edit.Name == null && id != "new" ? d.Name : Name(edit.Name),
                    Sites = edit.Sites?.Distinct().ToArray(),
                    AccessVersion = d.AccessVersion + 1
                }, "Device updated"),
                "remove" => ((Device?)null, "Device removed"),
                _ => throw new DeskError(400, "Unknown action.")
            };
            if (next != null && _activity.TryGetValue(d.Id, out var activity)) next = next with { SeenAt = activity.At };
            _db.Write("machine", d.Address, next, new(Now, action, $"{(next ?? d).DisplayName()} · {d.Address}", ip));
            if (next is null)
            {
                _devices.Remove(d.Address);
                Retire(d);
            }
            else
            {
                _devices[d.Address] = next;
                Revoke((device, site) => device == d.Id && CurrentSite(next, site) == null);
            }
            Notify();
        }
    }

    public void EditAllDevices(UpdateAllDevicesRequest edit, DevicePeer current, NetworkResponse? network, string ip)
    {
        if (edit.Action is not ("allow" or "deny") || edit.Targets is not { Length: > 0 })
            throw new DeskError(400, "Select the devices to update and an action.");
        var allow = edit.Action == "allow";
        lock (_gate)
        {
            // Compute the scope here. A client-supplied target can never create an arbitrary IP rule.
            var changes = _devices.Values.Where(d => (d.Status == "active") != allow)
                .ToDictionary(d => d.Id, d => d with {
                    Status = allow ? "active" : "blocked", SeenAt = _activity.GetValueOrDefault(d.Id)?.At ?? d.SeenAt
                });
            if (allow)
            {
                var peers = new[] { DevicePeer.Server, current }.Concat((network?.Devices ?? [])
                    .Select(p => new DevicePeer(p.Address, p.Mac, p.Name)));
                var unsaved = peers.DistinctBy(p => p.Address).Where(p => !_devices.ContainsKey(p.Address)).ToArray();
                if (_devices.Count + unsaved.Length > DeviceLimit)
                    throw new DeskError(409, "Device limit exceeded. Remove unused devices first. No permissions were changed.");
                foreach (var peer in unsaved)
                    changes.Add(peer.Address, NewDevice(peer, false) with { Status = "active" });
            }
            if (changes.Count != edit.Targets.Length || !changes.Keys.ToHashSet().SetEquals(edit.Targets))
                throw new DeskError(409, "The device list or permissions changed. Refresh the list and try again. No permissions were changed.");

            _db.WriteDevices(changes.Values, new(Now, allow ? "Access allowed for all" : "Access blocked for all", Audit.DeviceCount(changes.Count), ip));
            foreach (var d in changes.Values) _devices[d.Address] = d;
            if (!allow) Revoke((device, _) => changes.ContainsKey(device));
            Notify();
        }
    }

    internal Site PreviewSite(string id, string? admin, bool local)
    {
        lock (_gate)
        {
            if (!local || !IsAdmin(admin)) throw new DeskError(403, "Open the admin console on the server.");
            if (!_sites.TryGetValue(id, out var site)) throw new DeskError(404, "Website not found.");
            if (!site.Enabled || site.Demo || site.Url == TestSite.Url || site.SealedToken != null ||
                (!site.Browser && site.Handler != "proxy"))
                throw new DeskError(409, "This shortcut cannot start a shared browser.");
            return site;
        }
    }

    internal bool PreviewCurrent(Site original, string? admin)
    {
        lock (_gate) return IsAdmin(admin) && ReferenceEquals(_sites.GetValueOrDefault(original.Id), original);
    }

    // Only a local admin preview can publish its own fresh context. Check again
    // under the grant lock: logout, an edit or a concurrent replacement wins.
    internal void Publish(Site original, string? admin, string ip, BrowserLogin login)
    {
        lock (_gate)
        {
            if (!PreviewCurrent(original, admin) || !login.ReadyFor(original))
                throw new DeskError(409, "The website or admin session changed. Open shared access again.");
            var site = original with { Adapter = BrowserAdapter.KindName, Settings = login.Settings,
                SharingVersion = original.SharingVersion + 1 };
            _db.Write("site", site.Id, site, new(Now, "Shared browser enabled", site.Name, ip));
            DisconnectSite(site.Id);
            _sites[site.Id] = site;
            _logins.Add(site.Id, login);
            Notify();
        }
    }

    internal void BrowserClosed(string id, BrowserLogin login)
    {
        lock (_gate)
        {
            if (_logins.GetValueOrDefault(id) != login) return;
            _logins.Remove(id);
            Revoke((_, site) => site.Id == id);
            Notify();
        }
    }

    private void DisconnectSite(string id)
    {
        Revoke((_, site) => site.Id == id);
        if (_logins.Remove(id, out var login)) _ = login.DisposeAsync();
    }

    public void EditSite(string id, SiteChange edit, string ip, bool local)
    {
        lock (_gate)
        {
            Site? next;
            string action, subject;
            if (edit.Action == "create" && id == "new")
            {
                var target = Destinations.ValidateUrl(edit.Url, _hosting);
                if (_sites.Count >= 100) throw new DeskError(400, "Website limit reached. Remove a website before adding another.");
                // Never reuse a deleted site's browser origin for a different upstream.
                id = "s-" + RandomId(6);
                next = new Site(id, Name(edit.Name), target.AbsoluteUri, true, null);
                if (!string.IsNullOrWhiteSpace(edit.Bearer)) next = SetBearer(next, edit.Bearer, local);
                action = "Website added";
                subject = next.Name;
            }
            else
            {
                if (!_sites.TryGetValue(id, out var old)) throw new DeskError(404, "Website not found.");
                if (edit.Action == "stop-sharing" && !local) throw new DeskError(403, "Manage shared access on the server.");
                if (edit.Action is "limit-devices" or "inherit-devices" && edit.AccessVersion != old.AccessVersion)
                    throw new DeskError(409, "Device selection changed. Reopen website access to review it.");
                subject = old.Name;
                (next, action) = edit.Action switch
                {
                    "enable" => (old with { Enabled = true }, "Website enabled"),
                    "disable" => (old with { Enabled = false, TestLoginCode = null }, "Website disabled"),
                    "stop-sharing" when old.Browser =>
                        (old with { Adapter = "proxy", Settings = null }, "Shared browser stopped"),
                    "test-login" when old.Url == TestSite.Url && old.Enabled && !old.Shared =>
                        (old with { TestLoginCode = old.TestLoginCode ?? RandomId(4).ToUpperInvariant().Insert(4, "-") },
                            "Test account signed in"),
                    "test-logout" when old.Url == TestSite.Url =>
                        (old with { TestLoginCode = null }, "Test account signed out"),
                    "edit" => (old with { Name = Name(edit.Name) }, "Website updated"),
                    "limit-devices" when !old.Demo =>
                        (old with { DeviceIds = SelectedDevices(edit.DeviceIds), AccessVersion = old.AccessVersion + 1 },
                            "Website limited to selected devices"),
                    "inherit-devices" when !old.Demo =>
                        (old with { DeviceIds = null, AccessVersion = old.AccessVersion + 1 }, "Website follows device assignments"),
                    "token" when !old.Demo && !old.Browser => (SetBearer(old, edit.Bearer, local), "Website access updated"),
                    "remove" when !old.Demo => ((Site?)null, "Website removed"),
                    _ => throw new DeskError(400, "Unsupported action.")
                };
                if (next != null && edit.Action is "stop-sharing" or "disable" or "token")
                    next = next with { SharingVersion = old.SharingVersion + 1 };
            }
            _db.Write("site", id, next, new(Now, action, subject, ip));
            if (next == null) _sites.Remove(id);
            else _sites[id] = next;
            if (edit.Action is "disable" or "token" or "remove" or "stop-sharing") DisconnectSite(id);
            // Do not reset the site's account, another site, or the retained viewers.
            if (edit.Action == "limit-devices")
                Revoke((device, site) => site.Id == id && !next!.Includes(device));
            Notify();
        }
    }

    private string[] SelectedDevices(string[]? ids)
    {
        if (ids == null || ids.Length > DeviceLimit || ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct().Count() != ids.Length)
            throw new DeskError(400, "Select a valid list of devices.");
        var known = _devices.Values.Select(d => d.Id).ToHashSet();
        if (!known.IsSupersetOf(ids))
            throw new DeskError(409, "The device list changed. Reopen website access to review it.");
        return [..ids];
    }

    private Site SetBearer(Site site, string? token, bool local)
    {
        if (!local) throw new DeskError(403, "Set the service token on the server itself.");
        token = token?.Trim();
        if (site.Url == TestSite.Url && !string.IsNullOrEmpty(token))
            throw new DeskError(400, "The test site uses only its built-in demo account.");
        if (token is { Length: > 8192 } || token?.Any(c => !char.IsAsciiLetterOrDigit(c) && !"-._~+/=".Contains(c)) == true)
            throw new DeskError(400, "Invalid service token format.");
        return site with { SealedToken = string.IsNullOrEmpty(token) ? null
            : _secrets.CreateProtector(site.Id + site.Url).Protect(token) };
    }

    public string? Bearer(Site site) => site.SealedToken == null ? null :
        _secrets.CreateProtector(site.Id + site.Url).Unprotect(site.SealedToken);

    // The listener serializes selection through binding. Never hold the grant
    // lock over socket work, and never move an origin a browser may have used.
    internal IEnumerable<int> SitePorts(string id, out bool assigned)
    {
        lock (_gate)
        {
            int first = _hosting.LanSitePortStart;
            assigned = _lanPorts.TryGetValue(id, out int port);
            if (assigned)
            {
                if (port < first || port >= first + Hosting.SitePortCount)
                    throw new DeskError(503, "The site port is outside the configured range.");
                return [port];
            }
            var reserved = _lanPorts.Values.ToHashSet();
            return Enumerable.Range(first, Hosting.SitePortCount).Where(p => !reserved.Contains(p));
        }
    }

    internal void SaveSitePort(string id, int port)
    {
        lock (_gate)
        {
            if (_lanPorts.ContainsKey(id) || _lanPorts.ContainsValue(port))
                throw new InvalidOperationException("Duplicate LAN site port.");
            _db.Write("lan-port", id, port, null);
            _lanPorts.Add(id, port);
        }
    }

    public (string Code, string SiteId)? Issue(DevicePeer peer, string site, Uri portal, string? requested)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(peer.Address, out var d) || !peer.Matches(d) || d.Status != "active" ||
                (d.Created == null && requested != null)) return null;
            var s = site == "web" && requested != null
                ? Destinations.WebSite(requested, _hosting)
                : _sites.GetValueOrDefault(site);
            if (s == null || !Allowed(d, s) || (s.Browser && !_logins.ContainsKey(s.Id))) return null;
            if (d.Created == null)
            {
                // “Open test” can be the first portal visit. Never initialize an
                // unused rule from a forwarded request or an external website.
                if (s.Url != TestSite.Url) return null;
                d = RecordContact(d, peer);
            }
            // Only the test fixtures use their published local URL as the input address.
            var target = s.Demo ? Hosting.SiteUri(portal, s.Id, _lanPorts.GetValueOrDefault(s.Id, portal.Port)) : new Uri(s.Url);
            var start = Destinations.StartPath(target, requested);
            var code = RandomId();
            _tickets.Add(code, new(d.Id, s, portal.Authority, Now.AddSeconds(30), start));
            return (code, s.OriginId);
        }
    }

    // Short-lived form handoff binds a browser grant to one device, portal and site.
    public (string Cookie, string Start)? Redeem(string code, string site, string authority, DevicePeer peer, string? current)
    {
        lock (_gate)
        {
            if (!_tickets.Remove(code, out var handoff) || handoff.Until <= Now ||
                handoff.Site.OriginId != site || handoff.Authority != authority ||
                !_devices.TryGetValue(peer.Address, out var d) || !peer.Matches(d) || d.Id != handoff.Device ||
                CurrentSite(d, handoff.Site) is not { } s)
                return null;
            // Only reuse this browser's site cookie. Different browsers share the rule, not session secrets.
            var cookie = current ?? "";
            if (!_grants.TryGetValue(cookie, out var existing) || existing.Device != d.Id || existing.Site.OriginId != site ||
                existing.Authority != authority || existing.Until <= Now)
            {
                cookie = RandomId();
                existing = null;
            }
            // Cookies have no port boundary. IP mode keeps host-only upstream
            // cookies in the grant, never in the shared browser IP cookie jar.
            var cookies = s.Handler == "proxy" && !s.Shared && _hosting.Lan is { } lan && Hosting.IsIpPortal(lan) && authority == lan.Authority
                ? existing?.UpstreamCookies ?? new CookieContainer() : null;
            _grants[cookie] = new Grant(d.Id, s, authority, Now.AddHours(24), existing?.Stop ?? new(), cookies);
            return (cookie, handoff.Start);
        }
    }

    public Access? Access(string? key, string site, string authority, DevicePeer peer)
    {
        lock (_gate)
        {
            if (key == null || !_grants.TryGetValue(key, out var grant) || grant.Site.OriginId != site ||
                grant.Authority != authority || grant.Until <= Now
                || !_devices.TryGetValue(peer.Address, out var d) || !peer.Matches(d) || d.Id != grant.Device
                || CurrentSite(d, grant.Site) is not { } s)
                return null;
            Seen(d);
            return new Access(s, grant.Stop.Token, d.Id, grant.UpstreamCookies) { Login = _logins.GetValueOrDefault(s.Id) };
        }
    }

    private void Revoke(Func<string,Site,bool> match)
    {
        foreach (var (key, ticket) in _tickets.ToArray())
            if (ticket.Until <= Now || match(ticket.Device, ticket.Site)) _tickets.Remove(key);
        foreach (var (key, grant) in _grants.ToArray())
        {
            if (grant.Until > Now && !match(grant.Device, grant.Site)) continue;
            _grants.Remove(key);
            _ = grant.Stop.CancelAsync();
        }
    }

    public void Sweep()
    {
        lock (_gate)
        {
            Revoke((_, _) => false);
            foreach (var (key, until) in _admins.ToArray())
                if (until <= Now) _admins.Remove(key);
        }
    }
}
