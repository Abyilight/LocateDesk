using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace LocateDesk;

public static class Destinations
{
    // Give each freely typed HTTPS origin a stable, separate browser host. Never
    // borrow a managed site's credentials, or put browsing history in the site list.
    public static Site WebSite(string requested, Hosting options)
    {
        if (requested.Length > 4096 || !Uri.TryCreate(requested, UriKind.Absolute, out var address))
            throw new DeskError(400, "Invalid URL.");
        var origin = ValidateUrl(address.GetLeftPart(UriPartial.Authority), options);
        if (origin.AbsoluteUri == TestSite.Url)
            throw new DeskError(403, "Open the test site from an approved shortcut.");
        var canonical = "https://" + origin.IdnHost + "/";
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(canonical));
        return new Site("web-" + Convert.ToHexStringLower(digest.AsSpan(0, 14)), origin.IdnHost, canonical, true, null);
    }

    // A path is bound to the origin that owns the ticket, including for shared credentials.
    public static string StartPath(Uri configured, string? requested)
    {
        if (requested == null) return configured.PathAndQuery;
        if (requested.Length is < 1 or > 4096 || requested.Contains('\\') || requested.Any(char.IsControl) ||
            !Uri.TryCreate(requested, UriKind.Absolute, out var destination) ||
            destination.Scheme != configured.Scheme || destination.Port != configured.Port ||
            destination.IdnHost != configured.IdnHost || destination.UserInfo.Length != 0 ||
            destination.AbsolutePath.StartsWith("//", StringComparison.Ordinal) ||
            destination.AbsolutePath.StartsWith("/.locatedesk/", StringComparison.OrdinalIgnoreCase))
            throw new DeskError(400, "The URL is invalid or does not match this site.");
        return destination.PathAndQuery + destination.Fragment;
    }

    public static Uri ValidateUrl(string? input, Hosting options)
    {
        if (input is not { Length: > 0 and <= 2048 } ||
            !Uri.TryCreate(input, UriKind.Absolute, out var u) || u.Scheme != "https" || !u.IsDefaultPort ||
            u.HostNameType != UriHostNameType.Dns || !BrowserDomain(u) ||
            u.IsLoopback || u.UserInfo != "" || u.Query != "" || u.Fragment != "" ||
            u.IdnHost.EndsWith('.') || u.AbsolutePath.StartsWith("//", StringComparison.Ordinal) || input.Contains('\\') ||
            u.AbsolutePath.StartsWith("/.locatedesk/", StringComparison.OrdinalIgnoreCase) ||
            options.Lan is { } lan && (u.IdnHost == lan.IdnHost || u.IdnHost.EndsWith("." + lan.IdnHost)))
            throw new DeskError(400, "Enter a public HTTPS URL without credentials, a query string, a fragment or a custom port.");
        if (u.GetLeftPart(UriPartial.Authority) + "/" == TestSite.Url && u.AbsolutePath != "/")
            throw new DeskError(400, "Use the root URL for the built-in test site.");
        return u;
    }

    // WHATWG URL treats a final numeric label as an IPv4 candidate, even
    // when System.Uri classified the whole host as DNS (e.g. example.123).
    private static bool BrowserDomain(Uri url)
    {
        try
        {
            var host = url.IdnHost;
            var dot = host.LastIndexOf('.');
            if (dot <= 0 || dot == host.Length - 1) return false;
            var last = host.AsSpan(dot + 1);
            if (!last.ContainsAnyExceptInRange('0', '9') ||
                last.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                last[2..].IndexOfAnyExcept("0123456789abcdefABCDEF") < 0) return false;
            if (host.Contains("xn--", StringComparison.OrdinalIgnoreCase))
                _ = new System.Globalization.IdnMapping().GetUnicode(host);
            return true;
        }
        catch (Exception e) when (e is UriFormatException or ArgumentException) { return false; }
    }

    private static readonly System.Net.IPNetwork[] Deny = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
        "::/3", "4000::/2", "8000::/1", "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(System.Net.IPNetwork.Parse).ToArray();

    public static bool Public(IPAddress address) =>
        !address.IsIPv4MappedToIPv6 && !Deny.Any(range => range.Contains(address));

    private static async Task<IPAddress[]> ResolvePublic(string host, int port, CancellationToken cancel)
    {
        if (port != 443) throw new SecurityException("External destinations require port 443.");
        var ips = await Dns.GetHostAddressesAsync(host, cancel);
        if (ips.Length == 0 || ips.Any(a => !Public(a))) throw new SecurityException("Destination is not public.");
        return ips;
    }

    // Resolve once per direct socket and connect to the validated addresses.
    public static ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken cancel) =>
        ConnectPublic(context.DnsEndPoint, cancel);

    internal static async ValueTask<Stream> ConnectPublic(DnsEndPoint endpoint, CancellationToken cancel)
    {
        var ips = await ResolvePublic(endpoint.Host, endpoint.Port, cancel);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(ips, endpoint.Port, cancel);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    // Validate every new CONNECT tunnel, not every HTTP/2 stream using an
    // already validated tunnel. Never cache DNS approval for a future socket.
    internal static async ValueTask<Stream> ConnectProxy(SocketsHttpConnectionContext context, int port, CancellationToken stop)
    {
        var connect = context.InitialRequestMessage;
        if (context.DnsEndPoint.Host != "127.0.0.1" || context.DnsEndPoint.Port != port ||
            connect.Method != HttpMethod.Connect || connect.Headers.Host is not { } authority ||
            !authority.EndsWith(":443", StringComparison.Ordinal))
            throw new SecurityException("Unexpected proxy tunnel.");
        return await ConnectLocalProxy(authority[..^4], port, stop);
    }

    internal static async ValueTask<Stream> ConnectLocalProxy(string host, int port, CancellationToken stop)
    {
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.'))
            throw new SecurityException("Unexpected proxy host.");
        using (var lookup = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            lookup.CancelAfter(TimeSpan.FromSeconds(10));
            await ResolvePublic(host, 443, lookup.Token);
        }
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, stop);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    // The configured loopback proxy is trusted for its own DNS and egress
    // policy. Keep the per-request checks separate from connection pooling.
    internal sealed class LocalProxyGuard(HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            if (request.RequestUri is not { Scheme: "https", HostNameType: UriHostNameType.Dns, UserInfo: "" } url ||
                url.Port != 443 || request.Headers.Authorization != null || !url.IdnHost.Contains('.'))
                throw new SecurityException("Only public web destinations may use the local proxy.");
            try { return await base.SendAsync(request, stop); }
            catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.SecureConnectionError &&
                e.InnerException is IOException && !stop.IsCancellationRequested && request.Content == null &&
                (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head))
            {
                // A proxy may close the tunnel during the TLS handshake. Retry
                // that handshake once, never a write, a certificate error or a response.
                return await base.SendAsync(request, stop);
            }
        }
    }
}
