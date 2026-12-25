using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;

namespace LocateDesk;

// Chromium must not bypass the gateway's public-address checks, including for
// subresources, redirects and WSS. Only CONNECT is supported; TLS remains end
// to end between the isolated browser and the website.
internal sealed class BrowserEgress : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    private readonly Hosting _hosting;
    private readonly string _authorization;
    public Microsoft.Playwright.Proxy Proxy { get; }

    public BrowserEgress(Hosting hosting)
    {
        _hosting = hosting;
        _listener.Start();
        var password = DeskState.RandomId();
        Proxy = new()
        {
            Server = $"http://{_listener.LocalEndpoint}", Bypass = "<-loopback>",
            Username = "browser", Password = password
        };
        _authorization = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("browser:" + password));
        _accept = Accept(_stop.Token);
    }

    private async Task Accept(CancellationToken stop)
    {
        using var slots = new SemaphoreSlim(256);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(stop);
                if (!slots.Wait(0)) { client.Dispose(); continue; }
                _ = Tunnel(client, slots, stop);
            }
        }
        catch (Exception e) when (stop.IsCancellationRequested && e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task Tunnel(TcpClient client, SemaphoreSlim slots, CancellationToken stop)
    {
        using var connection = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        try
        {
            client.NoDelay = true;
            var browser = client.GetStream();
            var lines = (await Header(browser, ct)).Split("\r\n");
            if (lines[0].Split(' ') is not ["CONNECT", var address, "HTTP/1.1"] ||
                !address.EndsWith(":443", StringComparison.Ordinal)) return;
            var host = address[..^4];
            if (!host.Contains('.') || Uri.CheckHostName(host) != UriHostNameType.Dns ||
                host.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '.') ||
                _hosting.Lan is { } lan && (host.Equals(lan.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + lan.IdnHost, StringComparison.OrdinalIgnoreCase))) return;
            if (!lines.Any(line => line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)
                && line[20..].Trim() == _authorization))
            {
                await browser.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"LocateDesk\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                return;
            }

            var port = _hosting.LocalWebProxyPort;
            using var upstream = port == 0
                ? await Destinations.ConnectPublic(new DnsEndPoint(host, 443), ct)
                : await Destinations.ConnectLocalProxy(host, port, ct);
            if (port != 0)
            {
                // Never pass the private proxy authorization or arbitrary client headers along.
                await upstream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {address} HTTP/1.1\r\nHost: {address}\r\n\r\n"), ct);
                if ((await Header(upstream, ct)).Split(' ', 3) is not ["HTTP/1.1" or "HTTP/1.0", "200", _]) return;
            }
            await browser.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), ct);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            var upload = browser.CopyToAsync(upstream, ct);
            var download = upstream.CopyToAsync(browser, ct);
            await Task.WhenAny(upload, download);
            await timeout.CancelAsync();
            await Task.WhenAll(upload, download);
        }
        catch (Exception e) when (e is IOException or SocketException or SecurityException or OperationCanceledException or ObjectDisposedException) { }
        finally { if (!stop.IsCancellationRequested) slots.Release(); }
    }

    private static async Task<string> Header(Stream stream, CancellationToken stop)
    {
        var data = new byte[8192];
        var size = 0;
        while (size < data.Length)
        {
            var count = await stream.ReadAsync(data.AsMemory(size), stop);
            if (count == 0) break;
            size += count;
            if (data.AsSpan(0, size).EndsWith("\r\n\r\n"u8)) return Encoding.ASCII.GetString(data, 0, size);
        }
        throw new IOException("Incomplete CONNECT header.");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accept;
        _stop.Dispose();
    }
}
