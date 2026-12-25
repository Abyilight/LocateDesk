using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace LocateDesk;

public sealed class Hosting
{
    public int LocalPort { get; init; } = 5180;
    public string LanOrigin { get; init; } = "";
    public string LanAddress { get; init; } = "";
    public string LanNetworks { get; init; } = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,fc00::/7";
    public int LanSitePortStart { get; init; } = 21000;
    public int LocalWebProxyPort { get; init; }
    public bool BrowserGpuCompositing { get; init; }
    public int MaxVideoViewers { get; init; } = 3;
    internal const int SitePortCount = 1024;
    private IPAddress? _ipAddress;
    private WindowsLan? _quickLan;
    private System.Net.IPNetwork[] _networks = [];
    public string CertificatePath { get; init; } = "";
    public string DataDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocateDesk");
    // Only the integration test harness supplies these local upstreams.
    // Older releases shipped with EnableDemos=true; ignore that setting on upgrade.
    internal string? TestSitesDirectory { get; init; } = Environment.GetEnvironmentVariable("LD_TEST_SITES");
    public bool EnableDiscovery { get; init; } = true;
    public Uri Local { get; private set; } = null!;
    public Uri? Lan { get; private set; }

    public void Configure(WebApplicationBuilder builder, int? quickPort = null)
    {
        if (LocalPort is < 1 or > 65535) throw new InvalidOperationException("Invalid local port.");
        if (LocalWebProxyPort is < 0 or > 65535 || LocalWebProxyPort == LocalPort)
            throw new InvalidOperationException("Invalid local outbound HTTP proxy port.");
        Local = new Uri($"http://localhost:{LocalPort}");
        Uri? uri = null;
        if (!string.IsNullOrWhiteSpace(LanOrigin) &&
            (!Uri.TryCreate(LanOrigin, UriKind.Absolute, out uri) || uri.UserInfo != "" ||
             uri.PathAndQuery != "/" || uri.Fragment != "" || uri.Port <= 0))
            throw new InvalidOperationException("Desk:LanOrigin must be an origin without a path or credentials.");
        if (quickPort is int port)
        {
            if (port is < 1 or > 65535) throw new InvalidOperationException("Invalid LAN port.");
            if (uri != null && (uri.Scheme != "http" || !IsIpPortal(uri)))
                throw new InvalidOperationException("Quick start cannot replace an HTTPS or invalid LAN configuration.");
            var preferred = uri?.Host ?? LanAddress;
            _quickLan = WindowsLan.Select(preferred);
            if (_quickLan == null || (preferred != "" && preferred != _quickLan.Address.ToString()))
                throw new InvalidOperationException("No matching LAN IPv4 interface found. Check the server network settings.");
            uri = new Uri($"http://{_quickLan.Address}:{port}/");
        }
        if (uri != null)
        {
            if (uri.Scheme == "http" && uri.HostNameType == UriHostNameType.IPv4)
            {
                _ipAddress = IPAddress.Parse(uri.Host);
                if ((!WindowsLan.Private(_ipAddress) && !IPAddress.IsLoopback(_ipAddress)) ||
                    (LanAddress != "" && LanAddress != uri.Host) ||
                    (IPAddress.IsLoopback(_ipAddress) && uri.Port == LocalPort))
                    throw new InvalidOperationException("HTTP LAN requires a specific private IPv4 address matching Desk:LanAddress.");
                if (LanSitePortStart is < 1024 or > 65536 - SitePortCount ||
                    (uri.Port >= LanSitePortStart && uri.Port < LanSitePortStart + SitePortCount))
                    throw new InvalidOperationException("Invalid LAN site port range or overlap with the portal.");
                builder.Services.AddSingleton<LanListeners>();
                builder.Services.AddSingleton<IConnectionListenerFactory>(sp => sp.GetRequiredService<LanListeners>());
            }
            else if (uri.Scheme != "https" || uri.HostNameType != UriHostNameType.Dns ||
                !uri.Host.Contains('.') || uri.IsLoopback || uri.Port == LocalPort)
                throw new InvalidOperationException("Use a private HTTP IPv4 origin or an HTTPS DNS origin on a separate port.");
            _networks = LanNetworks.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(System.Net.IPNetwork.Parse).ToArray();
            if (_networks.Length == 0) throw new InvalidOperationException("Desk:LanNetworks cannot be empty.");
            Lan = uri;
        }
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("LocateDesk requires Windows.");
        var dir = Directory.CreateDirectory(DataDirectory);
        builder.Services.AddDataProtection().SetApplicationName("LocateDesk")
            .PersistKeysToFileSystem(dir.CreateSubdirectory("keys")).ProtectKeysWithDpapi();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
            server.ListenLocalhost(LocalPort, o => o.Protocols = HttpProtocols.Http1);
            if (Lan is null) return;
            if (_ipAddress != null)
            {
                server.Listen(_ipAddress, Lan.Port, o => o.Protocols = HttpProtocols.Http1);
                return;
            }
            var cert = X509CertificateLoader.LoadPkcs12FromFile(
                Path.GetFullPath(CertificatePath, AppContext.BaseDirectory),
                Environment.GetEnvironmentVariable("LOCATEDESK_PFX_PASSWORD"));
            if (!cert.HasPrivateKey || !cert.MatchesHostname(Lan.Host) || !cert.MatchesHostname(DeskState.RandomId(8) + "." + Lan.Host)
                || cert.NotAfter < DateTime.Now || cert.NotBefore > DateTime.Now)
                throw new InvalidOperationException("Certificate must cover the portal and its wildcard subdomains.");
            if (string.IsNullOrEmpty(LanAddress))
                server.ListenAnyIP(Lan.Port, o => o.UseHttps(cert));
            else
                server.Listen(IPAddress.Parse(LanAddress), Lan.Port, o => o.UseHttps(cert));
        });
    }

    // Never trust forwarded headers or use a client-supplied Host as a destination.
    public Uri? Endpoint(HttpContext ctx)
    {
        if (ctx.Connection.RemoteIpAddress is not { } ip) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var local = ctx.Connection.LocalIpAddress;
        if (local?.IsIPv4MappedToIPv6 == true) local = local.MapToIPv4();
        if (!ctx.Request.IsHttps && ctx.Connection.LocalPort == LocalPort &&
            local != null && IPAddress.IsLoopback(local) && IPAddress.IsLoopback(ip)) return Local;
        if (Lan == null || !AllowedPeer(ip)) return null;
        if (_quickLan != null && !ip.Equals(_quickLan.Address) && !_quickLan.IsPeer(ip)) return null;
        if (_ipAddress != null)
        {
            int port = ctx.Connection.LocalPort;
            return !ctx.Request.IsHttps && _ipAddress.Equals(local) && (WindowsLan.Private(ip) || IPAddress.IsLoopback(ip)) &&
                (port == Lan.Port || (port >= LanSitePortStart && port < LanSitePortStart + SitePortCount)) ? Lan : null;
        }
        if (ctx.Request.IsHttps && ctx.Connection.LocalPort == Lan.Port) return Lan;
        return null;
    }

    private bool AllowedPeer(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        foreach (var network in _networks)
            if (network.Contains(ip)) return true;
        return false;
    }

    public static bool IsIpPortal(Uri portal) => portal.HostNameType == UriHostNameType.IPv4;
    internal static bool ValidSiteId(string id) =>
        id.Length is >= 1 and <= 32 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    public static Uri SiteUri(Uri portal, string id, int port) => IsIpPortal(portal)
        ? new UriBuilder(portal) { Port = port }.Uri
        : new UriBuilder(portal) { Host = id + "." + portal.Host }.Uri;

    public static bool SameHost(HttpContext ctx, Uri expected) =>
        string.Equals(ctx.Request.Host.Value, expected.Authority, StringComparison.OrdinalIgnoreCase);
}
