using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LocateDesk;

// Keep the original origin and adapter ID so existing shortcuts, assignments
// and demo logins work in place. This adapter never forwards to an upstream.
internal sealed class TestSite(DeskState state, IHostApplicationLifetime lifetime) : ISiteAdapter
{
    internal const string Url = "https://login.locatedesk.test/";
    internal const string AdapterName = "login-test";
    public string Kind => AdapterName;

    private const int DownloadMiB = 64;
    private static readonly byte[] Block = RandomNumberGenerator.GetBytes(64 * 1024);

    /// <summary>The test account active on this shortcut, or nulls when signed out.</summary>
    private sealed record Session(string? Code)
    {
        public string? Account => Code == null ? null : "demo";
    }

    public async Task Serve(HttpContext context, Access access, Uri browserOrigin)
    {
        Portal.SecurityHeaders(context);
        var request = context.Request;
        var response = context.Response;
        var site = access.Site;
        if (site.Url != Url || site.OnDemand || site.Shared)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (request.Path == "/session/live" && context.WebSockets.IsWebSocketRequest)
        {
            if (request.Headers.Origin != browserOrigin.GetLeftPart(UriPartial.Authority))
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await Live(context, access);
            return;
        }
        // Only the authenticated admin console can change the test login.
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.Headers.Allow = "GET, HEAD";
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        using var stop = access.Revoked.Register(static c => ((HttpContext)c!).Abort(), context);
        if (request.Path.Value == "/network/download")
        {
            await Download(response, HttpMethods.IsHead(request.Method), context.RequestAborted);
            return;
        }
        var session = new Session(site.TestLoginCode);
        IResult result = request.Path.Value switch
        {
            "/" => TypedResults.Content(Page(session, context.Connection), "text/html; charset=utf-8"),
            "/session" => TypedResults.Ok(session),
            "/session/live" => TypedResults.BadRequest(),
            "/network/ping" => TypedResults.NoContent(),
            "/style.css" => Style.Serve(context),
            "/status.js" => Script.Serve(context),
            _ => TypedResults.NotFound()
        };
        await result.ExecuteAsync(context);
    }

    // A single writer pushes only this shortcut's demo status and returns
    // four-byte probe IDs. No upstream, commands, or arbitrary message relay.
    private async Task Live(HttpContext context, Access access)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, access.Revoked, lifetime.ApplicationStopping);
        var stop = connection.Token;
        using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            KeepAliveInterval = TimeSpan.FromSeconds(10), KeepAliveTimeout = TimeSpan.FromSeconds(10)
        });
        using var abort = stop.Register(static s => ((WebSocket)s!).Abort(), socket);
        try
        {
            var probe = new byte[4];
            var incoming = socket.ReceiveAsync(probe.AsMemory(), stop).AsTask();
            Session? sent = null;
            while (state.WatchTest(access) is { } current)
            {
                if (sent == null || sent.Code != current.Code)
                {
                    sent = new Session(current.Code);
                    var data = JsonSerializer.SerializeToUtf8Bytes(sent, JsonSerializerOptions.Web);
                    await socket.SendAsync(data.AsMemory(), WebSocketMessageType.Text, true, stop);
                }
                // Keep the same pending read across changes; never overlap receives.
                while (!current.Changed.IsCompleted)
                {
                    if (await Task.WhenAny(incoming, current.Changed) != incoming) break;
                    var message = await incoming;
                    if (!message.EndOfMessage || message.MessageType != WebSocketMessageType.Binary || message.Count != probe.Length)
                    {
                        await socket.CloseOutputAsync(message.MessageType == WebSocketMessageType.Close ?
                            WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.InvalidMessageType, null, stop);
                        return;
                    }
                    await socket.SendAsync(probe.AsMemory(), WebSocketMessageType.Binary, true, stop);
                    incoming = socket.ReceiveAsync(probe.AsMemory(), stop).AsTask();
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException || stop.IsCancellationRequested) { }
    }

    // Each request is bounded. Reuse incompressible bytes rather than
    // allocating the full download or timing disk reads / random generation.
    private static async Task Download(HttpResponse response, bool head, CancellationToken stop)
    {
        const int length = DownloadMiB * 1024 * 1024;
        response.ContentType = "application/octet-stream";
        response.ContentLength = length;
        response.Headers.CacheControl = "no-store, no-transform";
        if (head) return;
        for (var sent = 0; sent < length; sent += Block.Length)
        {
            stop.ThrowIfCancellationRequested();
            await response.Body.WriteAsync(Block, stop);
        }
    }

    // Only the two static interface files are reusable. No measurements,
    // device addresses or login details are present in either representation.
    private static readonly Asset Style = new("TestSite.css", "text/css; charset=utf-8");
    private static readonly Asset Script = new("TestSite.js", "text/javascript; charset=utf-8");

    private sealed class Asset
    {
        private readonly byte[] _plain, _gzip;
        private readonly string _type;
        public string Version { get; }

        public Asset(string file, string type)
        {
            _type = type;
            using var source = typeof(TestSite).Assembly.GetManifestResourceStream("LocateDesk." + file)!;
            using var output = new MemoryStream();
            source.CopyTo(output);
            _plain = output.ToArray();
            Version = Convert.ToHexStringLower(SHA256.HashData(_plain))[..16];
            output.SetLength(0);
            using (var zipper = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                zipper.Write(_plain);
            _gzip = output.ToArray();
        }

        public IResult Serve(HttpContext context)
        {
            var headers = context.Response.Headers;
            if (context.Request.Query["v"] == Version) headers.CacheControl = "private, max-age=31536000, immutable";
            headers.Vary = "Accept-Encoding";
            var compress = context.Request.GetTypedHeaders().AcceptEncoding?.Any(c =>
                c.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && c.Quality != 0) == true;
            if (compress) headers.ContentEncoding = "gzip";
            return TypedResults.Bytes(compress ? _gzip : _plain, _type);
        }
    }

    private static string Page(Session session, ConnectionInfo connection)
    {
        var signedIn = session.Account != null;
        var server = connection.LocalIpAddress;
        var client = connection.RemoteIpAddress;
        var local = client != null && (IPAddress.IsLoopback(client) || client.Equals(server));
        return $"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Test site · LocateDesk</title><link rel="stylesheet" href="/style.css?v={Style.Version}">
            <script src="/status.js?v={Script.Version}" defer></script></head>
            <body><main>
              <header>
                <svg aria-hidden="true" viewBox="0 0 40 40"><rect x="1" y="1" width="38" height="38" rx="11" fill="#2458ef"/>
                  <path d="M10 11h13v4H14v10h-4z" fill="#abc9ff"/>
                  <path d="M17 18h13v11H17z" stroke="white" stroke-width="3.5" fill="none" stroke-linejoin="round"/></svg>
                LocateDesk <h1>Test site</h1>
              </header>
              <section aria-labelledby="network" id="network-test" data-part-mib="{DownloadMiB}">
                <div class="row">
                  <h2 id="network">Network test</h2>
                  <button id="run" disabled><svg aria-hidden="true" viewBox="0 0 20 20"><path d="M5 3 16 10 5 17Z"/></svg>
                    <span>Run test</span></button>
                </div>
                <p>Tests only the connection to this server, not your internet speed.</p>
                <div class="route">
                  <div>
                    <svg aria-hidden="true" viewBox="0 0 24 24"><rect x="2" y="3" width="20" height="7" rx="2"/>
                      <rect x="2" y="14" width="20" height="7" rx="2"/><path d="M6 6.5h1m-1 11h1"/></svg>
                    <div>Server<small>{server}</small></div>
                  </div>
                  <div class="path" aria-hidden="true"></div>
                  <div>
                    <div>This device<small>{client}</small></div>
                    <svg aria-hidden="true" viewBox="0 0 24 24"><rect x="2" y="3" width="20" height="14" rx="2"/>
                      <path d="M12 17v4m-4 0h8"/></svg>
                  </div>
                </div>
                <dl class="metrics">
                  <div>
                    <dt><svg aria-hidden="true" viewBox="0 0 24 24"><path d="M2 12h5l3-9 4 18 3-9h5"/></svg>HTTP latency</dt>
                    <dd><span id="latency">—</span> ms</dd>
                    <dd class="detail">Request to first byte</dd>
                  </div>
                  <div>
                    <dt><svg aria-hidden="true" viewBox="0 0 24 24"><path d="M3 7h18l-4-4M21 17H3l4 4"/></svg>WebSocket</dt>
                    <dd><span id="socket-rtt">—</span> ms</dd>
                    <dd class="detail" id="socket-detail">Message round trip</dd>
                  </div>
                  <div>
                    <dt><svg aria-hidden="true" viewBox="0 0 24 24"><path d="M4 10v4m4-9v14m4-11v8m4-13v18m4-11v4"/></svg>Jitter</dt>
                    <dd><span id="jitter">—</span> ms</dd>
                    <dd class="detail">HTTP variation</dd>
                  </div>
                  <div>
                    <dt><svg aria-hidden="true" viewBox="0 0 24 24"><path d="M12 3v13m-5-5 5 5 5-5M4 16v4h16v-4"/></svg>Download</dt>
                    <dd><span id="speed">—</span> Mbps</dd>
                    <dd class="detail" id="rate">Server to device</dd>
                  </div>
                </dl>
                <progress max="100" value="0" aria-label="Network test progress" hidden></progress>
                <p id="result" aria-live="polite"></p>
                <p id="range"></p>
                <p id="quality" aria-live="polite"></p>
                {(local ? """<p class="local">Same computer: results depend on CPU load. Use another device to measure LAN speed.</p>""" : "")}
                <noscript>Enable JavaScript to run the network test.</noscript>
              </section>
              <section aria-labelledby="local-title" id="local-test">
                <div class="row">
                  <h2 id="local-title">Local response</h2>
                  <button id="tap" disabled>Tap to test</button>
                </div>
                <p>Click to next animation frame in this browser. No network or shared screen.</p>
                <div class="reading" aria-live="polite">
                  <span><b id="local-ms">—</b> ms</span>
                  <span id="local-summary">Tap a few times to compare.</span>
                </div>
              </section>
              <section aria-labelledby="login">
                <div class="row">
                  <h2 id="login">Login test</h2>
                  <strong id="badge" role="status" class="{(signedIn ? "in" : "out")}">{(signedIn ? "Signed in" : "Signed out")}</strong>
                  <a href="/" id="check"><svg aria-hidden="true" viewBox="0 0 24 24"><path d="M20 10a8 8 0 1 0-1 6M20 4v6h-6"/></svg>Check again</a>
                </div>
                <p>The administrator controls this login for all approved devices.</p>
                <dl class="account">
                  <div><dt>Account</dt><dd id="account">{session.Account ?? "—"}</dd></div>
                  <div><dt>Login code</dt><dd id="code">{HtmlEncoder.Default.Encode(session.Code ?? "—")}</dd></div>
                </dl>
              </section>
            </main></body></html>
            """;
    }
}
