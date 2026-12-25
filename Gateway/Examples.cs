using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace LocateDesk;

// A loopback-only, independently authenticated upstream, not a shortcut around the proxy.
// No server-side browser. Pages run their own JS, CSS, input and rendering in the client.
public sealed class Examples(Hosting options) : IHostedService
{
    private readonly string _pulse = DeskState.RandomId();
    private readonly string _board = DeskState.RandomId();
    private readonly string _team = DeskState.RandomId(3).ToUpperInvariant();
    private WebApplication? _app;
    public Uri Origin { get; private set; } = null!;
    public string Secret(string id) => id == "pulse" ? _pulse : _board;

    private sealed record Note(string Text, DateTimeOffset Time);
    private readonly List<Note> _notes = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sync = new();
    private record Entry(string? Text);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.TestSitesDirectory is not { Length: > 0 } directory) return;
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = b.Build();
        _app = app;
        app.UseWebSockets();
        app.Use(async (ctx, next) =>
        {
            var auth = ctx.Request.Headers.Authorization;
            string? scope = auth == "Bearer " + _pulse ? "pulse" : auth == "Bearer " + _board ? "board" : null;
            if (scope == null || ctx.Request.Headers.Cookie.Count != 0)
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            ctx.Items["scope"] = scope;
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; connect-src 'self'; object-src 'none'";
            await next(ctx);
        });
        static string Scope(HttpContext c) => (string)c.Items["scope"]!;
        IResult File(string name, string type) => Results.File(Path.Combine(directory, name), type);
        app.MapGet("/", (HttpContext c) => File(Scope(c) + ".html", "text/html; charset=utf-8"));
        app.MapGet("/site.js", (HttpContext c) => File(Scope(c) + ".js", "text/javascript; charset=utf-8"));
        app.MapGet("/site.css", () => File("site.css", "text/css; charset=utf-8"));
        app.MapGet("/identity", (HttpContext c) => Results.Ok(new { team = _team, site = Scope(c) }));
        app.MapGet("/start", (HttpContext c) => Results.Redirect($"http://{c.Request.Host}/"));
        app.MapGet("/live", async (HttpContext c) =>
        {
            if (Scope(c) != "pulse" || !c.WebSockets.IsWebSocketRequest)
            {
                c.Response.StatusCode = 403;
                return;
            }
            using var ws = await c.WebSockets.AcceptWebSocketAsync();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            var cancelled = c.RequestAborted;
            var input = new byte[256];
            var read = ws.ReceiveAsync(input.AsMemory(), cancelled).AsTask();
            long seq = 0;
            try
            {
                while (ws.State == WebSocketState.Open && await timer.WaitForNextTickAsync(cancelled))
                {
                    if (read.IsCompleted)
                    {
                        var msg = await read;
                        if (msg.MessageType == WebSocketMessageType.Close)
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancelled);
                            break;
                        }
                        read = ws.ReceiveAsync(input.AsMemory(), cancelled).AsTask();
                    }
                    var tick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var frame = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        tick, sent = System.Diagnostics.Stopwatch.GetTimestamp(), seq = ++seq,
                        value = 50 + 14 * Math.Sin(tick / 1700d) + 9 * Math.Cos(tick / 450d) + Random.Shared.NextDouble() * 5
                    });
                    await ws.SendAsync(frame.AsMemory(), WebSocketMessageType.Text, true, cancelled);
                }
            }
            catch (WebSocketException) { }
            finally
            {
                ws.Abort();
                try { await read; } catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
            }
        });

        app.MapPost("/notes", (HttpContext c, Entry entry) =>
        {
            if (Scope(c) != "board") return Results.StatusCode(403);
            if (entry.Text?.Trim() is not { Length: > 0 and <= 280 } text) return Results.BadRequest();
            lock (_sync)
            {
                _notes.Insert(0, new Note(text, DateTimeOffset.UtcNow));
                if (_notes.Count > 30) _notes.RemoveAt(30);
                _changed.TrySetResult();
                _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return Results.NoContent();
        });
        app.MapGet("/feed", async (HttpContext c) =>
        {
            if (Scope(c) != "board") { c.Response.StatusCode = 403; return; }
            c.Response.ContentType = "text/event-stream";
            var cancelled = c.RequestAborted;
            while (!cancelled.IsCancellationRequested)
            {
                Task wait;
                Note[] notes;
                lock (_sync) { wait = _changed.Task; notes = _notes.ToArray(); }
                await c.Response.WriteAsync($"data: {JsonSerializer.Serialize(notes)}\n\n", cancelled);
                await c.Response.Body.FlushAsync(cancelled);
                try { await wait.WaitAsync(TimeSpan.FromSeconds(20), cancelled); }
                catch (TimeoutException) { }
            }
        });
        await app.StartAsync(cancellationToken);
        Origin = new Uri(app.Urls.Single());
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app == null) return;
        await _app.StopAsync(cancellationToken);
        await _app.DisposeAsync();
    }
}
