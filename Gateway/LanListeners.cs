using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Options;

namespace LocateDesk;

// An IPv4 literal has no wildcard subdomains. Bind extra ports only as authorized
// sites open, feeding the original sockets (and their real peer addresses) to the
// same Kestrel HTTP pipeline. No relay, forwarded headers or extra hosts.
internal sealed class LanListeners
    : IConnectionListenerFactory, IConnectionListenerFactorySelector, IConnectionListener
{
    private readonly IPEndPoint _portal;
    private readonly Uri _origin;
    private readonly DeskState _state;
    private readonly IConnectionListenerFactory _transport;
    private readonly Channel<ConnectionContext> _incoming = Channel.CreateBounded<ConnectionContext>(128);
    private readonly SemaphoreSlim _bind = new(1);
    // One immutable origin per bound socket, not one UriBuilder per resource.
    internal sealed record SiteEndpoint(string Id, Uri Origin);
    private sealed record Binding(SiteEndpoint? Site, IConnectionListener Listener, Task Pump);
    private readonly ConcurrentDictionary<int, Binding> _ports = new();
    private bool _stopped;

    public LanListeners(Hosting hosting, DeskState state, IOptions<SocketTransportOptions> options, ILoggerFactory logs)
        : this(hosting.Lan!, state, new SocketTransportFactory(options, logs)) { }

    internal LanListeners(Uri origin, DeskState state, IConnectionListenerFactory transport)
    {
        _origin = origin;
        _portal = new(IPAddress.Parse(origin.Host), origin.Port);
        _state = state;
        _transport = transport;
    }

    public EndPoint EndPoint => _portal;
    public bool CanBind(EndPoint endpoint) => _portal.Equals(endpoint);
    public SiteEndpoint? SiteAt(int port) => _ports.GetValueOrDefault(port)?.Site;

    public async ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken stop)
    {
        if (!CanBind(endpoint)) throw new ArgumentException("Unexpected LAN endpoint.");
        await _bind.WaitAsync(stop);
        try
        {
            if (_stopped) throw new DeskError(503, "The server is shutting down.");
            if (!_ports.ContainsKey(_portal.Port))
            {
                var listener = await _transport.BindAsync(_portal, stop);
                _ports[_portal.Port] = new(null, listener, Pump(listener));
            }
            return this;
        }
        finally { _bind.Release(); }
    }

    public async Task<Uri> OpenSite(string site, CancellationToken stop)
    {
        if (!Hosting.ValidSiteId(site)) throw new DeskError(400, "Invalid site identifier.");
        await _bind.WaitAsync(stop);
        try
        {
            if (_stopped) throw new DeskError(503, "The server is shutting down.");
            var candidates = _state.SitePorts(site, out var assigned);
            foreach (var port in candidates)
            {
                stop.ThrowIfCancellationRequested();
                if (_ports.TryGetValue(port, out var existing))
                {
                    if (existing.Site?.Id != site) throw new InvalidOperationException("Duplicate LAN site port.");
                    return existing.Site.Origin;
                }
                // Binding, not a snapshot of active listeners, decides availability.
                // Windows excluded ranges can fail with WSAEACCES even on an idle port.
                IConnectionListener listener;
                try { listener = await _transport.BindAsync(new IPEndPoint(_portal.Address, port), stop); }
                catch (Exception e) when (e is AddressInUseException or SocketException)
                {
                    if (!assigned && (e is AddressInUseException or SocketException
                        { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })) continue;
                    throw new DeskError(503, $"Site port {port} is unavailable. Contact your administrator.");
                }
                try
                {
                    stop.ThrowIfCancellationRequested();
                    var endpoint = new SiteEndpoint(site, Hosting.SiteUri(_origin, site, port));
                    if (!assigned) _state.SaveSitePort(site, port);
                    _ports[port] = new(endpoint, listener, Pump(listener));
                    return endpoint.Origin;
                }
                catch
                {
                    await listener.DisposeAsync();
                    throw;
                }
            }
            throw new DeskError(503, "No LAN site ports are available.");
        }
        finally { _bind.Release(); }
    }

    private async Task Pump(IConnectionListener listener)
    {
        while (await listener.AcceptAsync() is { } connection)
        {
            if (_incoming.Writer.TryWrite(connection)) continue;
            try { await _incoming.Writer.WriteAsync(connection); }
            catch (ChannelClosedException) { await connection.DisposeAsync(); return; }
        }
    }

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken stop)
    {
        while (await _incoming.Reader.WaitToReadAsync(stop))
            if (_incoming.Reader.TryRead(out var connection)) return connection;
        return null;
    }

    public async ValueTask UnbindAsync(CancellationToken stop = default)
    {
        await _bind.WaitAsync(stop);
        try
        {
            if (_stopped) return;
            _stopped = true;
            _incoming.Writer.TryComplete();
            foreach (var binding in _ports.Values)
            {
                await binding.Listener.UnbindAsync(stop);
                await binding.Pump;
                await binding.Listener.DisposeAsync();
            }
        }
        finally { _bind.Release(); }
    }

    public ValueTask DisposeAsync() => UnbindAsync();
}
