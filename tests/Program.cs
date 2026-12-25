using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

// Run only in-process fixtures. Do this before even choosing a port. No
// gateway, HTTP listener, browser egress proxy, discovery or public sites.
static async Task OfflineChecks(DirectoryInfo data)
{
    FrameDeltaTests.Run();
    await DisplayPolicyTests.Run();
    DeviceRuleTests.Run(data.CreateSubdirectory("rules").FullName);
    await IpPortalTests.Run(data.CreateSubdirectory("ip").FullName);
    await IpPortalTests.CheckRedirects();
    await AssetTests.Run();
    await ArtemisTests.Run();
    await MediaTests.Run();
    await YouTubeTests.Run();
    await BrowserOfflineTests.Run(data.CreateSubdirectory("display").FullName);
}
if (args is ["--offline"])
{
    var scratch = Directory.CreateTempSubdirectory("LocateDesk-offline-");
    try { await OfflineChecks(scratch); }
    finally { scratch.Delete(true); }
    return;
}

// A real Kestrel process, fresh state, HTTPS with an ephemeral test certificate,
// no system trust-store changes, no DNS or live third-party dependencies.
var binary = Path.GetFullPath(args.FirstOrDefault() ?? "Gateway/bin/Release/net10.0/LocateDesk.exe");
if (!File.Exists(binary)) throw new FileNotFoundException("Build the gateway first.", binary);
var data = Directory.CreateTempSubdirectory("LocateDesk-smoke-");
var pfx = Path.Combine(data.FullName, "test.pfx");
using var key = RSA.Create(2048);
var req = new CertificateRequest("CN=desk.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder();
san.AddDnsName("desk.test");
san.AddDnsName("*.desk.test");
req.CertificateExtensions.Add(san.Build());
using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddDays(1));
File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx));

static int Port()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}
int local = Port(), lan = Port();
var localOrigin = $"http://localhost:{local}";
var root = $"https://desk.test:{lan}";
var pulse = $"https://pulse.desk.test:{lan}";
var board = $"https://board.desk.test:{lan}";
var password = Guid.NewGuid().ToString();
var checkGateway = Environment.GetEnvironmentVariable("LD_TEST_DISCOVERY") == "1";
using var deadline = new CancellationTokenSource();
var stop = deadline.Token;
HttpClient Client()
{
    var handler = new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, actual, _, errors) =>
                actual?.GetCertHashString() == cert.Thumbprint && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0
        },
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, true);
            }
            catch { socket.Dispose(); throw; }
        }
    };
    return new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version20 };
}
using var admin = Client();

Process? process = null;
async Task Start(string? executable = null)
{
    var info = new ProcessStartInfo(executable ?? binary)
    {
        UseShellExecute = false, CreateNoWindow = true,
        Environment =
        {
            ["Desk__LocalPort"] = local.ToString(), ["Desk__LanOrigin"] = root, ["Desk__LanAddress"] = "127.0.0.1",
            ["Desk__CertificatePath"] = pfx, ["LOCATEDESK_PFX_PASSWORD"] = "",
            ["Desk__DataDirectory"] = data.FullName, ["LD_TEST_SITES"] = Path.Combine(AppContext.BaseDirectory, "sites"),
            ["Desk__EnableDiscovery"] = checkGateway ? "true" : "false",
            ["Logging__LogLevel__Default"] = "Warning", ["Logging__LogLevel__Yarp"] = "Critical"
        }
    };
    process = Process.Start(info)!;
    while (!process.HasExited)
    {
        try { using var check = await admin.GetAsync(localOrigin + "/api/admin", stop); check.EnsureSuccessStatusCode(); return; }
        catch (HttpRequestException) { await Task.Delay(100, stop); }
    }
    throw new Exception($"Gateway exited {process.ExitCode}");
}
void Stop()
{
    if (process is { HasExited: false }) { process.Kill(); process.WaitForExit(5000); }
    process?.Dispose();
    process = null;
}
static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
}
async Task<string> Request(HttpClient http, string url, int expected = 200, object? body = null, string? origin = null)
{
    using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
    if (url.StartsWith("https:")) request.Version = HttpVersion.Version20;
    if (body != null)
    {
        request.Headers.Add("Origin", origin ?? new Uri(url).GetLeftPart(UriPartial.Authority));
        request.Headers.Add("X-Desk", "1");
        request.Content = body as HttpContent ?? JsonContent.Create(body);
    }
    using var result = await http.SendAsync(request, stop);
    var text = await result.Content.ReadAsStringAsync(stop);
    Check((int)result.StatusCode == expected, $"{url}: expected {expected} got {(int)result.StatusCode} {text[..Math.Min(140,text.Length)]}");
    if (url.StartsWith("https:")) Check(result.Version.Major == 2, "Expected HTTP/2");
    return text;
}
async Task<string> Issue(HttpClient client, string site)
{
    var html = await Request(client, root + "/launch/" + site);
    var ticket = Regex.Match(html, "name=\"ticket\" value=\"([0-9a-f]+)\"").Groups[1].Value;
    Check(ticket.Length == 64, "missing handoff");
    return ticket;
}
static FormUrlEncodedContent Form(string field, string value)
{
    var body = new FormUrlEncodedContent(new Dictionary<string,string> { [field] = value });
    _ = body.Headers.ContentLength;
    return body;
}
async Task Redeem(HttpClient client, string host, string ticket, int status = 303, string? origin = null)
{
    // A browser form has a known length; do not stream the form body.
    await Request(client, host + "/.locatedesk/enter", status, Form("ticket", ticket), origin ?? root);
}
async Task Edit(string id, string action) =>
    await Request(admin, root + "/api/admin/devices/" + id, 204, new { action });
async Task ConnectDevice(HttpClient client)
{
    var response = JsonSerializer.Deserialize<JsonElement>(await Request(client, root + "/api/join", 200, new { }));
    var device = response.GetProperty("device");
    Check(!device.TryGetProperty("id", out _) && device.GetProperty("status").GetString() == "pending",
        "New device must be locked and have no visible code");
}
async Task<JsonElement> Dashboard() =>
    JsonSerializer.Deserialize<JsonElement>(await Request(admin, root + "/api/admin")).GetProperty("dashboard");

var clients = Enumerable.Range(0, 20).Select(_ => Client()).ToArray();
var streams = Enumerable.Range(0, 200).Select(_ => new ClientWebSocket()).ToArray();
try
{
    await OfflineChecks(data);
    deadline.CancelAfter(TimeSpan.FromSeconds(65));
    await SharedAccessTests.Run(data.CreateSubdirectory("shared").FullName);
    var previous = Environment.GetEnvironmentVariable("LD_TEST_PREVIOUS");
    await Start(previous == null ? null : Path.GetFullPath(previous));
    var setup = new { user = "admin", password, setup = true };
    await Request(admin, root + "/api/login", 403, setup);
    await Request(admin, localOrigin + "/api/login", 400, new { user = "admin", password = "12345", setup = true });
    await Request(admin, localOrigin + "/api/login", 204, setup);
    await Request(admin, root + "/api/login", 204, new { user = "admin", password });
    var a = clients[0];
    if (previous != null)
    {
        await Request(a, root + "/api/join", 200, new { });
        var oldId = (await Dashboard()).GetProperty("devices")[0].GetProperty("id").GetString()!;
        await Edit(oldId, "allow");
        await Request(clients[1], root + "/api/join", 200, new { });
        Stop();
        await Start();
        await Request(admin, localOrigin + "/api/login", 204, new { user = "admin", password });
        await Request(admin, root + "/api/login", 204, new { user = "admin", password });
        var restored = await Request(a, root + "/api/client");
        var overview = await Dashboard();
        Check(overview.GetProperty("devices").GetArrayLength() == 1 &&
            restored.Contains("\"active\"") && !restored.Contains(oldId) &&
            !overview.GetProperty("history").ToString().Contains(oldId) &&
            overview.GetProperty("devices")[0].GetProperty("name").GetString() != "裝置 " + oldId[..4],
            "Previous authorization or old labels were not migrated correctly");
        Check((await Request(clients[2], root + "/api/client")).Contains("\"active\""), "New browser was not admitted after upgrade");
        await Edit(overview.GetProperty("devices")[0].GetProperty("id").GetString()!, "remove");
        Console.WriteLine("PASS: previous release permissions merged; fresh browser admitted without a profile cookie.");
    }
    await Request(a, root + "/api/admin/network", 401);
    await Request(admin, localOrigin + "/api/admin/password", 400, new { currentPassword = password, newPassword = "12345" });
    await Request(admin, localOrigin + "/api/admin/password", 400, new { currentPassword = "not-the-password", newPassword = "123456" });
    var newPassword = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    await Request(admin, localOrigin + "/api/admin/password", 204, new { currentPassword = password, newPassword });
    password = newPassword;
    await Request(admin, root + "/api/admin/network", 401); // Another admin session must be invalidated.
    await Request(admin, root + "/api/login", 204, new { user = "admin", password });
    var checkTimer = Stopwatch.StartNew();
    var network = JsonSerializer.Deserialize<JsonElement>(await Request(admin, root + "/api/admin/network"));
    var source = network.GetProperty("source").GetString();
    var peers = network.GetProperty("devices").EnumerateArray().ToArray();
    Check(peers.Select(d => d.GetProperty("address").GetString()).Distinct().Count() == peers.Length, "duplicate LAN addresses");
    if (checkGateway)
    {
        var counts = peers.GroupBy(p => p.GetProperty("verifiedBy").GetString() ?? "offline")
            .Select(g => $"{g.Key}={g.Count()}");
        Console.WriteLine($"Presence ({checkTimer.ElapsedMilliseconds} ms): " + string.Join(", ", counts));
        Check(peers.All(p => p.GetProperty("reachable").GetBoolean() ==
            (p.GetProperty("verifiedBy").GetString() is "arp" or "icmp" or "connection" or "neighbor") &&
            !p.TryGetProperty("mac", out _)), "Missing liveness evidence or exposed hardware address");
        Console.WriteLine($"Gateway: {network.GetProperty("gateway")}; source={source}; peers={peers.Length}; " +
            $"named={peers.Count(p => p.GetProperty("name").ValueKind == JsonValueKind.String)}; " +
            $"neighbors={peers.Count(p => p.GetProperty("neighbor").GetBoolean())}; notice={network.GetProperty("notice")}");
        Check(source is "dns" or "neighbors", "no LAN gateway available");
        if (peers.Length > 0)
            IpPortalTests.CheckQuickStart(data.FullName, network.GetProperty("serverAddress").GetString()!,
                peers[0].GetProperty("address").GetString()!);
    }
    else Check(source == "disabled" && peers.Length == 0, "discovery not disabled");
    Console.WriteLine("PASS: password length, verified password changes, session invalidation and admin-only inventory.");
    await Request(admin, root + "/api/admin/devices/new", 409, new { action = "allow", address = "203.0.113.1" });
    await Request(clients[0], root + "/api/admin/devices/new", 401, new { action = "allow", address = "127.0.0.1" });
    var allDevices = root + "/api/admin/devices/all";
    await Request(clients[0], allDevices, 401, new { action = "allow", targets = new[] { "127.0.0.1" } });
    await Request(admin, allDevices, 400, new { action = "allow", targets = Array.Empty<string>() });
    await Request(admin, allDevices, 409, new { action = "allow", targets = new[] { "203.0.113.1" } });
    Check((await Dashboard()).GetProperty("devices").GetArrayLength() == 0, "Unlisted device was granted access");
    await Request(clients[0], root + "/api/admin/devices/not-a-device", 401, new { action = "allow" });
    await Request(clients[0], pulse + "/", 403);
    await Request(clients[1], root + "/launch/pulse", 302);
    var browse = root + "/launch/web";
    const string unlisted = "https://elsewhere.test/report?a=1&b=2#today";
    await Request(clients[1], browse, 302, Form("address", unlisted));
    await Request(admin, root + "/api/admin/sites/new", 403, new { action = "create" }, board);
    var secret = Guid.NewGuid().ToString("N");
    var service = new { action = "create", name = "Controlled example", url = "https://upstream.test/app", bearer = secret };
    await Request(admin, root + "/api/admin/sites/new", 403, service);
    await Request(admin, localOrigin + "/api/admin/sites/new", 204, service);
    var view = await Request(admin, root + "/api/admin");
    Check(!view.Contains(secret) && !view.Contains("sealedToken") && view.Contains("Controlled example"), "credential visibility");
    foreach (string url in new[] { "https://127.0.0.1", "http://example.com", "https://user:pass@example.com", root, "https://example.com//escape" })
        await Request(admin, root + "/api/admin/sites/new", 400, new { action = "create", name = "invalid", url });
    await Task.WhenAll(clients.Select(ConnectDevice));
    var rows = (await Dashboard()).GetProperty("devices").EnumerateArray().ToArray();
    Check(rows.Length == 1 && rows[0].GetProperty("online").GetBoolean() &&
        !rows[0].TryGetProperty("browser", out _), "Concurrent visits must create only one device");
    var first = rows[0].GetProperty("id").GetString()!;
    await Edit(first, "allow");
    using (var fresh = Client())
    {
        fresh.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.1");
        Check((await Request(fresh, localOrigin + "/api/client")).Contains("\"active\""),
            "A cookie-free browser at the local origin did not inherit the same permission");
    }
    await Task.WhenAll(clients.Select(async client => await Redeem(client, pulse, await Issue(client, "pulse"))));
    var clientView = await Request(a, root + "/api/client");
    Check(!JsonSerializer.Deserialize<JsonElement>(clientView).GetProperty("device").TryGetProperty("id", out _),
        "Exposed device key in workspace");
    Check(!clientView.Contains(secret) && !clientView.Contains("sealedToken"), "service credential sent to client");
    var controlled = (await Dashboard()).GetProperty("sites").EnumerateArray()
        .Single(s => s.GetProperty("name").GetString() == "Controlled example").GetProperty("id").GetString()!;
    var launch = root + "/launch/" + controlled;
    await Request(a, launch, 403, Form("address", service.url), board);
    foreach (var bad in new[] { "https://different.test/", "https://upstream.test:8443/",
        "http://upstream.test/", "https://user@upstream.test/", "https://upstream.test//invalid",
        "https://upstream.test/.locatedesk/enter" })
        await Request(a, launch, 400, Form("address", bad));
    var siteRoot = $"https://{controlled}.desk.test:{lan}";
    var tabs = new List<(string Path, string Ticket)>();
    foreach (var path in new[] { "/report?a=1&b=2#chart", "/app/orders?view=open#top" })
    {
        var html = await Request(a, launch, 200, Form("address", "https://upstream.test" + path));
        tabs.Add((path, Regex.Match(html, "name=\"ticket\" value=\"([0-9a-f]+)\"").Groups[1].Value));
    }
    foreach (var tab in tabs.AsEnumerable().Reverse())
    {
        using var enter = new HttpRequestMessage(HttpMethod.Post, siteRoot + "/.locatedesk/enter")
            { Content = Form("ticket", tab.Ticket) };
        enter.Headers.Add("Origin", root);
        using var response = await a.SendAsync(enter, stop);
        Check((int)response.StatusCode == 303 && response.Headers.Location?.AbsoluteUri == siteRoot + tab.Path,
            "Typed navigation escaped its grant or changed another tab's start path");
    }
    Console.WriteLine("PASS: typed addresses respect site boundaries and keep independent per-tab URLs.");

    const string loginTest = "https://login.locatedesk.test/";
    var addSite = localOrigin + "/api/admin/sites/new";
    await Request(admin, addSite, 400, new { action = "create", name = "Test", url = loginTest, bearer = secret });
    await Request(admin, addSite, 400, new { action = "create", name = "Test", url = loginTest + "logout" });
    await Request(a, browse, 403, Form("address", loginTest));
    var testId = (await Dashboard()).GetProperty("sites").EnumerateArray()
        .Single(s => s.GetProperty("url").GetString() == loginTest).GetProperty("id").GetString()!;
    var testAdmin = localOrigin + "/api/admin/sites/" + testId;
    await Request(admin, testAdmin, 400, new { action = "token", bearer = secret });
    var signInTest = new { action = "test-login" };
    var signOutTest = new { action = "test-logout" };
    await Request(a, testAdmin, 401, signInTest);
    await Request(admin, localOrigin + "/api/admin/sites/" + controlled, 400, signInTest);
    var testRoot = $"https://{testId}.desk.test:{lan}";
    await Request(a, testRoot + "/", 403);
    await Request(a, testRoot + "/session", 403);
    await Request(a, testRoot + "/session/live", 403);
    await Request(a, testRoot + "/network/ping", 403);
    await Request(a, testRoot + "/network/download", 403);
    await Redeem(a, testRoot, await Issue(a, testId));
    await Request(a, testRoot + "/session/live", 400);
    Check((await Request(a, testRoot + "/")).Contains("Signed out"), "New login test not signed out");
    await Request(a, testRoot + "/network/ping", 204);
    await Request(a, testRoot + "/network/download", 405, new { });
    await Request(a, testRoot + "/network/upload", 404);
    using (var head = new HttpRequestMessage(HttpMethod.Head, testRoot + "/network/download"))
    using (var response = await a.SendAsync(head, stop))
        Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == 64 * 1024 * 1024 &&
            response.Headers.CacheControl is { NoStore: true, NoTransform: true } &&
            (await response.Content.ReadAsByteArrayAsync(stop)).Length == 0, "Invalid network test headers or HEAD body");
    using (var response = await a.GetAsync(testRoot + "/network/download", HttpCompletionOption.ResponseHeadersRead, stop))
    {
        var buffer = new byte[4096];
        await (await response.Content.ReadAsStreamAsync(stop)).ReadExactlyAsync(buffer, stop);
        Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "application/octet-stream" &&
            !response.Content.Headers.ContentEncoding.Any() && buffer.Distinct().Count() > 200,
            "Expected raw, nontrivial server-generated test bytes");
    }
    await Request(a, testRoot + "/network/ping", 204);
    Console.WriteLine("PASS: grant-protected network test, no upload, uncached stream and early disconnect.");
    await Request(a, testRoot + "/login", 403, new { }, board);
    await Request(a, testRoot + "/login", 405, Form("user", "demo"));
    var liveUrl = new Uri($"wss://{testId}.desk.test:{lan}/session/live");
    using (var wrongOrigin = new ClientWebSocket())
    {
        wrongOrigin.Options.SetRequestHeader("Origin", board);
        try
        {
            await wrongOrigin.ConnectAsync(liveUrl, a, stop);
            throw new Exception("Cross-origin test socket accepted");
        }
        catch (WebSocketException) { }
    }
    using var statusSocket = new ClientWebSocket();
    statusSocket.Options.SetRequestHeader("Origin", testRoot);
    await statusSocket.ConnectAsync(liveUrl, a, stop);
    var messageBytes = new byte[256];
    async Task CheckPush(string? code)
    {
        var frame = await statusSocket.ReceiveAsync(messageBytes.AsMemory(), stop);
        Check(frame.EndOfMessage && frame.MessageType == WebSocketMessageType.Text, "Invalid test status message");
        using var snapshot = JsonDocument.Parse(messageBytes.AsMemory(0, frame.Count));
        Check(snapshot.RootElement.GetProperty("code").GetString() == code &&
            snapshot.RootElement.GetProperty("account").GetString() == (code == null ? null : "demo"),
            "Test login push was incorrect");
    }
    await CheckPush(null);
    byte[] echo = [7, 4, 2, 9];
    await statusSocket.SendAsync(echo.AsMemory(), WebSocketMessageType.Binary, true, stop);
    var echoed = await statusSocket.ReceiveAsync(messageBytes.AsMemory(), stop);
    Check(echoed.EndOfMessage && echoed.MessageType == WebSocketMessageType.Binary &&
        echo.AsSpan().SequenceEqual(messageBytes.AsSpan(0, echoed.Count)), "Probe echo was incorrect");
    await Request(admin, testAdmin, 204, signInTest);
    var loginCode = (await Dashboard()).GetProperty("sites").EnumerateArray()
        .Single(s => s.GetProperty("id").GetString() == testId).GetProperty("testLoginCode").GetString()!;
    Check(Regex.IsMatch(loginCode, "^[A-F0-9]{4}-[A-F0-9]{4}$"), "Missing shared login code");
    await CheckPush(loginCode);
    await Request(a, testRoot + "/logout", 405, new { });
    await Request(a, testAdmin, 401, signOutTest);
    await Redeem(clients[1], testRoot, await Issue(clients[1], testId));
    foreach (var client in clients.Take(2))
    {
        var page = await Request(client, testRoot + "/");
        Check(page.Contains("Signed in") && page.Contains(loginCode), "Test login did not reach an approved client");
        Check((await Request(client, testRoot + "/session")).Contains(loginCode), "Test login not synchronized");
    }
    await Request(admin, testAdmin, 204, signOutTest);
    await CheckPush(null);
    await statusSocket.SendAsync("login"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, stop);
    await Closed(statusSocket);
    Check(statusSocket.CloseStatus == WebSocketCloseStatus.InvalidMessageType,
        "Status socket accepted an action instead of an RTT probe");
    Console.WriteLine("PASS: WSS test-site status pushes, probe echo, cross-origin denial and invalid input rejection.");
    foreach (var client in clients.Take(2))
    {
        var page = await Request(client, testRoot + "/");
        Check(page.Contains("Signed out") && !page.Contains(loginCode), "Test login outlived admin sign-out");
    }
    await Request(admin, testAdmin, 204, signInTest);
    var beforeRestart = await Request(a, testRoot + "/session");
    Check(!beforeRestart.Contains(loginCode) && beforeRestart.Contains("demo"), "Test session not renewed");
    Console.WriteLine("PASS: admin-only test sign-in and sign-out across existing and new HTTPS grants.");

    // No administrator entry is needed, but a device session, same-origin POST
    // and an isolated public HTTPS origin are still required to use the server.
    await Request(a, browse, 302);
    await Request(a, browse, 403, Form("address", unlisted), board);
    foreach (var bad in new[] { "javascript:alert(1)", "file:///C:/local", "http://elsewhere.test/",
        "https://127.0.0.1/", "https://localhost/", "https://[::1]/", "https://elsewhere.test:8888/",
        "https://desk.test", "https://portal.desk.test/", "https://user:password@elsewhere.test/",
        "https://elsewhere.test/.locatedesk/enter", "https://elsewhere.test//danger" })
        await Request(a, browse, 400, Form("address", bad));
    async Task<(string Origin, string Ticket)> Visit(string url)
    {
        var html = await Request(a, browse, 200, Form("address", url));
        var match = Regex.Match(html, "action=\"(https://web-[0-9a-f]{28}\\.desk\\.test:[0-9]+)/\\.locatedesk/enter\"");
        var ticket = Regex.Match(html, "name=\"ticket\" value=\"([0-9a-f]+)\"").Groups[1].Value;
        Check(match.Success && ticket.Length == 64 && !html.Contains(secret) && !html.Contains("elsewhere.test"),
            "Invalid on-demand site handoff");
        return (match.Groups[1].Value, ticket);
    }
    var open = await Visit(unlisted);
    var again = await Visit("https://ELSEWHERE.test:443/path");
    var different = await Visit("https://second.test/");
    var detached = await Visit(service.url);
    Check(open.Origin == again.Origin && different.Origin != open.Origin && detached.Origin != siteRoot,
        "Managed and unconfigured origins must remain isolated");
    await Redeem(a, different.Origin, again.Ticket, 403);
    await Redeem(a, open.Origin, open.Ticket);
    await Redeem(a, open.Origin, open.Ticket, 403);
    await Request(a, different.Origin + "/", 403);
    Check(!(await Request(a, root + "/api/client")).Contains("elsewhere.test") &&
        !(await Dashboard()).ToString().Contains("elsewhere.test"), "Typed web history appeared in the shortcuts");
    Console.WriteLine("PASS: unlisted websites, per-origin isolation, protected shared shortcuts, no history in dashboard.");
    await Request(a, board + "/identity", 403);
    var handoff = await Issue(a, "board");
    await Redeem(a, board, handoff, 403, pulse);
    await Redeem(a, board, handoff);
    await Redeem(a, board, handoff, 403);
    await Request(a, board + "/notes", 403, new { text = "test" }, pulse);
    await Request(a, board + "/notes", 204, new { text = "test" });
    using (var redirect = await a.GetAsync(pulse + "/start", stop))
        Check(redirect.Headers.Location?.AbsoluteUri == pulse + "/", "redirect did not stay on gateway");
    var identities = await Task.WhenAll(clients.Select(c => Request(c, pulse + "/identity")));
    Check(identities.Distinct().Count() == 1, "upstream team identity differs");
    Console.WriteLine("PASS: HTTPS, HTTP/2, local setup, access controls, scoped launch, replay denial, redirects and shared identity.");

    await Task.WhenAll(streams.Select(async (ws, i) =>
    {
        ws.Options.SetRequestHeader("Origin", pulse);
        await ws.ConnectAsync(new Uri($"wss://pulse.desk.test:{lan}/live"), clients[i / 10], stop);
    }));
    var timings = await Task.WhenAll(streams.Select(async ws =>
    {
        var bytes = new byte[1024];
        var times = new List<double>();
        for (int i = 1; i <= 35; i++)
        {
            var msg = await ws.ReceiveAsync(bytes.AsMemory(), stop);
            var now = Stopwatch.GetTimestamp();
            Check(msg.EndOfMessage && msg.MessageType == WebSocketMessageType.Text, "invalid frame");
            using var json = JsonDocument.Parse(bytes.AsMemory(0, msg.Count));
            Check(json.RootElement.GetProperty("seq").GetInt64() == i, "out-of-sequence");
            if (i > 5) times.Add(Stopwatch.GetElapsedTime(json.RootElement.GetProperty("sent").GetInt64(), now).TotalMilliseconds);
        }
        return times;
    }));
    var samples = timings.SelectMany(t => t).Order().ToArray();
    Console.WriteLine($"PASS: 20 clients x 10 WSS streams, 7,000 ordered messages, loopback post-warmup source-to-reader p50={samples[3000]:F2} ms p95={samples[5700]:F2} ms p99={samples[5940]:F2} ms.");

    async Task Closed(ClientWebSocket ws)
    {
        using var within = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            while ((await ws.ReceiveAsync(new byte[1024].AsMemory(), within.Token)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (WebSocketException) { }
    }
    var unused = await Issue(clients[1], "pulse");
    await Request(admin, allDevices, 204, new { action = "deny", targets = new[] { first } });
    await Request(a, browse, 302, Form("address", unlisted));
    await Request(a, open.Origin + "/", 403);
    await Request(a, launch, 302, Form("address", service.url));
    await Task.WhenAll(streams.Select(Closed));
    await Request(a, pulse + "/", 403);
    await Request(a, board + "/", 403);
    await Request(clients[1], pulse + "/identity", 403);
    await Request(clients[1], root + "/launch/pulse", 302);
    await Edit(first, "allow");
    await Redeem(clients[1], pulse, unused, 403);
    await Request(a, open.Origin + "/", 403);
    await Request(a, pulse + "/", 403); // old grants must not revive
    await Redeem(a, pulse, await Issue(a, "pulse"));
    await Request(a, pulse + "/identity");
    using var reconnected = new ClientWebSocket();
    reconnected.Options.SetRequestHeader("Origin", pulse);
    await reconnected.ConnectAsync(new Uri($"wss://pulse.desk.test:{lan}/live"), a, stop);
    await Request(admin, root + "/api/admin/sites/pulse", 204, new { action = "disable" });
    await Closed(reconnected);
    await Request(a, pulse + "/", 403);
    await Request(clients[1], pulse + "/", 403);
    Console.WriteLine("PASS: one device switch revoked all 200 streams and outstanding tickets; site revocation closed a new stream.");
    Stop();
    foreach (var file in data.GetFiles("desk.db*"))
        Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file.FullName)).Contains(secret), "service credential stored as plain text");
    await Start();
    var after = await Request(a, root + "/api/client");
    Check(!after.Contains(first) && after.Contains("\"active\"") && !after.Contains("\"pulse\""), "state not retained");
    await Request(admin, root + "/api/login", 204, new { user = "admin", password });
    var saved = (await Dashboard()).GetProperty("devices").EnumerateArray().ToArray();
    Check(saved.Length == 1 && saved.Single(d => d.GetProperty("online").GetBoolean()).GetProperty("id").GetString() == first,
        "Only the reconnected device should be online after restart");
    await Redeem(a, board, await Issue(a, "board"));
    await Request(a, board + "/identity");
    await Redeem(a, testRoot, await Issue(a, testId));
    Check(await Request(a, testRoot + "/session") == beforeRestart, "Test login changed on restart");
    testAdmin = root + "/api/admin/sites/" + testId; // The new admin session is on the HTTPS portal.
    using var restoredStatus = new ClientWebSocket();
    restoredStatus.Options.SetRequestHeader("Origin", testRoot);
    await restoredStatus.ConnectAsync(liveUrl, a, stop);
    await Request(admin, testAdmin, 204, new { action = "disable" });
    await Closed(restoredStatus);
    await Request(a, testRoot + "/session", 403);
    await Request(a, testRoot + "/network/ping", 403);
    await Request(a, testRoot + "/network/download", 403);
    await Request(admin, testAdmin, 400, signInTest);
    await Request(admin, testAdmin, 204, new { action = "enable" });
    await Redeem(a, testRoot, await Issue(a, testId));
    Check((await Request(a, testRoot + "/")).Contains("Signed out"), "Disabled test retained its login");
    await Request(admin, testAdmin, 204, new { action = "remove" });
    await Request(a, testRoot + "/session", 403);
    Console.WriteLine("PASS: device grants, site settings and admin password survived restart; new handoff succeeded.");
}
finally
{
    foreach (var ws in streams) ws.Dispose();
    foreach (var client in clients) client.Dispose();
    Stop();
    if (data.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
        data.Name.StartsWith("LocateDesk-smoke-")) data.Delete(true);
}
