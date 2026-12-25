using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using DnsClient;
using DnsClient.Protocol;
using Microsoft.AspNetCore.Connections.Features;

namespace LocateDesk;

/// <summary>A named address or local neighbor. Discovery alone never grants access.</summary>
public sealed record NetworkDeviceResponse(string Address, string? Name, bool Reachable, bool Neighbor,
    [property: JsonIgnore] string? Mac, string? VerifiedBy = null);

/// <summary>A read-only snapshot of the local network, visible only to signed-in administrators.</summary>
public sealed record NetworkResponse(string? Gateway, string? GatewayName, string ServerName, string? ServerAddress,
    string Source, DateTimeOffset UpdatedAt, NetworkDeviceResponse[] Devices, string? Notice);

public sealed class GatewayInventory(Hosting options, DeskState state, IHostApplicationLifetime lifetime, ILogger<GatewayInventory> log)
{
    private readonly SemaphoreSlim _refresh = new(1);
    private NetworkResponse? _last;
    private NetworkResponse? _directory;
    private sealed record Selection(WindowsLan? Lan, long Expires);
    private volatile Selection? _selected;

    private WindowsLan? SelectLan(bool refresh = false)
    {
        var saved = _selected;
        if (!refresh && saved != null && saved.Expires > Environment.TickCount64) return saved.Lan;
        var lan = WindowsLan.Select(options.Lan is { } origin && Hosting.IsIpPortal(origin)
            ? origin.Host : options.LanAddress);
        _selected = new(lan, Environment.TickCount64 + 60_000);
        return lan;
    }

    // Bind requests to the socket peer, not cookies, User-Agent, Host or forwarded headers.
    // For a directly attached LAN, ask Windows once per connection, not per HTTP/2 stream.
    public DevicePeer Connection(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress!;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        var local = context.Connection.LocalIpAddress;
        if (local?.IsIPv4MappedToIPv6 == true) local = local.MapToIPv4();
        if (IPAddress.IsLoopback(remote) || remote.Equals(local)) return DevicePeer.Server;
        if (remote.AddressFamily != AddressFamily.InterNetwork) return new(remote.ToString());
        var items = context.Features.Get<IConnectionItemsFeature>()?.Items;
        if (items == null) return Observe(remote);
        lock (items)
        {
            if (items.TryGetValue(this, out var cached) && cached is DevicePeer peer) return peer;
            var observed = Observe(remote);
            // The neighbor table can briefly lack a MAC while Windows refreshes the link.
            if (observed.Mac != null) items[this] = observed;
            return observed;
        }
    }

    private DevicePeer Observe(IPAddress remote)
    {
        try
        {
            var lan = SelectLan();
            var mac = lan?.IsPeer(remote) == true ? lan.Neighbors().GetValueOrDefault(remote).Mac : null;
            return new(remote.ToString(), mac);
        }
        catch (NetworkInformationException) { return new(remote.ToString()); }
    }

    // Only a signed-in administrator may create a rule before the device connects.
    public async Task<DevicePeer> ListedPeer(string? address, DevicePeer current, CancellationToken stop)
    {
        if (address == DevicePeer.Server.Address) return DevicePeer.Server;
        if (address == current.Address) return current;
        var snapshot = await Read(false, stop);
        var entry = snapshot.Devices.FirstOrDefault(p => p.Address == address)
            ?? throw new DeskError(409, "The LAN device list changed. Refresh the list and try again.");
        return new(entry.Address, entry.Mac, entry.Name);
    }

    // The first admin request populates the cache. Concurrent admin tabs share one lookup.
    public async Task<NetworkResponse> Read(bool refresh, CancellationToken stop)
    {
        await _refresh.WaitAsync(stop);
        try
        {
            if (_last != null && DateTimeOffset.UtcNow - _last.UpdatedAt < TimeSpan.FromSeconds(refresh ? 3 : 12))
                return _last;
            if (!options.EnableDiscovery) return _last = Empty("disabled", null);
            try
            {
                var lan = SelectLan(refresh);
                if (lan == null) return _last = Empty("unavailable", "No local gateway found. Only this server and saved devices are shown.");
                // A DNS name can outlive the device. Cache directory lookups separately from liveness.
                var shutdown = lifetime.ApplicationStopping;
                if (_directory == null || _directory.ServerAddress != lan.Address.ToString() ||
                    _directory.Gateway != lan.Gateway.ToString() ||
                    DateTimeOffset.UtcNow - _directory.UpdatedAt >= TimeSpan.FromSeconds(refresh ? 10 : 120))
                    _directory = await ReadDirectory(lan, shutdown);
                return _last = await CheckDevices(lan, _directory, refresh, shutdown);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Local device inventory unavailable ({Reason}).", ex.GetType().Name);
                return _last = Empty("unavailable", "LAN discovery failed. Only this server and saved devices are shown.");
            }
        }
        finally { _refresh.Release(); }
    }

    private static NetworkResponse Empty(string source, string? message) =>
        new(null, null, Environment.MachineName, null, source, DateTimeOffset.UtcNow, [], message);

    private async Task<NetworkResponse> CheckDevices(WindowsLan lan, NetworkResponse directory, bool refresh, CancellationToken stop)
    {
        var neighbors = lan.Neighbors();
        var activity = state.DeviceActivity();
        var entries = directory.Devices.ToDictionary(d => IPAddress.Parse(d.Address));
        // Include saved devices even after their DNS or neighbor records have expired.
        var candidates = new HashSet<IPAddress>(entries.Keys);
        candidates.UnionWith(neighbors.Keys);
        foreach (var address in activity.Keys)
            if (IPAddress.TryParse(address, out var parsed)) candidates.Add(parsed);
        var addresses = candidates
            .Where(lan.IsPeer).OrderBy(ip => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes())).ToArray();
        var rows = new NetworkDeviceResponse[addresses.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, addresses.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = stop }, async (i, ct) =>
            {
                var ip = addresses[i];
                var address = ip.ToString();
                var entry = entries.GetValueOrDefault(ip);
                var link = neighbors.GetValueOrDefault(ip);
                // A manual refresh rechecks even recently reachable neighbors, except for active clients.
                string? via = activity.GetValueOrDefault(address) ? "connection" :
                    !refresh && link.Reachable ? "neighbor" : null;
                var mac = link.Mac;
                if (via == null)
                {
                    // A stale neighbor or a DNS entry alone never counts as online.
                    mac = lan.ConfirmNeighbor(ip);
                    if (mac != null) via = "arp";
                    else if (await Echo(ip, ct)) via = "icmp";
                }
                rows[i] = new(address, entry?.Name, via != null, mac != null || neighbors.ContainsKey(ip),
                    mac ?? link.Mac ?? entry?.Mac, via);
            });
        return directory with { UpdatedAt = DateTimeOffset.UtcNow, Devices = rows };
    }

    private static async Task<bool> Echo(IPAddress ip, CancellationToken stop)
    {
        try
        {
            using var ping = new Ping();
            var result = await ping.SendPingAsync(ip, TimeSpan.FromMilliseconds(500), new byte[16],
                new PingOptions(1, false), stop);
            return result.Status == IPStatus.Success && ip.Equals(result.Address);
        }
        catch (Exception ex) when (ex is PingException or SocketException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<NetworkResponse> ReadDirectory(WindowsLan lan, CancellationToken stop)
    {
        var neighbors = lan.Neighbors();
        var names = new ConcurrentDictionary<IPAddress, string>();
        var answers = 0;
        var failed = 0;
        if (lan.GatewayDns)
        {
            var dns = new LookupClient(new LookupClientOptions(lan.Gateway)
            {
                AutoResolveNameServers = false, Recursion = false, UseCache = false,
                Retries = 0, Timeout = TimeSpan.FromMilliseconds(650), ThrowDnsErrors = false
            });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            async Task Lookup(IPAddress ip, CancellationToken ct)
            {
                try
                {
                    var response = await dns.QueryReverseAsync(ip, ct);
                    if (response.Header.ResponseCode is not (DnsHeaderResponseCode.NoError or DnsHeaderResponseCode.NotExistentDomain))
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }
                    Interlocked.Increment(ref answers);
                    var host = response.Answers.OfType<PtrRecord>().FirstOrDefault()?.PtrDomainName.Value;
                    var name = host?.Split('.')[0];
                    if (name is { Length: > 0 and <= 63 } && name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
                        names[ip] = name;
                }
                catch (Exception ex) when (ex is DnsResponseException or SocketException or TimeoutException)
                {
                    Interlocked.Increment(ref failed);
                }
            }
            try
            {
                await Task.WhenAll(Lookup(lan.Gateway, timeout.Token), Lookup(lan.Address, timeout.Token));
                if (answers != 0)
                {
                    var addresses = neighbors.Keys.Concat(lan.LocalNames()).Distinct()
                        .Where(ip => !ip.Equals(lan.Address) && !ip.Equals(lan.Gateway)).Take(512);
                    await Parallel.ForEachAsync(addresses,
                        new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = timeout.Token },
                        async (ip, ct) =>
                        {
                            await Lookup(ip, ct);
                            await Task.Delay(15, ct);
                        });
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { failed++; }
        }
        var gatewayName = names.GetValueOrDefault(lan.Gateway);
        names.TryRemove(lan.Gateway, out _);
        names.TryRemove(lan.Address, out _);
        var rows = neighbors.Keys.Union(names.Keys)
            .OrderBy(ip => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes()))
            .Select(ip => new NetworkDeviceResponse(ip.ToString(), names.GetValueOrDefault(ip),
                neighbors.GetValueOrDefault(ip).Reachable, neighbors.ContainsKey(ip),
                neighbors.GetValueOrDefault(ip).Mac)).ToArray();
        var message = answers == 0 ? "The gateway returned no local DNS records. Showing the Windows neighbor list instead." :
            failed > 0 ? "Some names could not be resolved. The list may be incomplete." : null;
        return new(lan.Gateway.ToString(), gatewayName, Environment.MachineName, lan.Address.ToString(),
            answers == 0 ? "neighbors" : "dns", DateTimeOffset.UtcNow, rows, message);
    }

}
