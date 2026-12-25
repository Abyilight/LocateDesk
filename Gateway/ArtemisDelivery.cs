using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace LocateDesk;

// Both transports use the same anonymous, fixed-origin fetch. Never cache a
// response to a browser request carrying a login, even for a hashed filename.
internal sealed class ArtemisDelivery(HttpMessageInvoker client) : IDisposable
{
    internal const string Origin = "https://artemis.ralota.com";
    private const int MaxBytes = 2 * 1024 * 1024;
    private static readonly Regex Build = new(
        @"^/build/assets/[a-zA-Z0-9_][a-zA-Z0-9_-]*-[a-zA-Z0-9_-]{8}\.(?:js|css|woff2?)\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private readonly MemoryCache _store = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 * 1024 });
    private readonly ConcurrentDictionary<(string Site, string Path), Lazy<Task<File?>>> _pending = new();
    // Chromium requests the parser-blocking theme script after the Link
    // preloads. Don't make it wait a second WAN round trip behind the fonts
    // and modules, even on a cold shared tab.
    private readonly SemaphoreSlim _slots = new(16);
    private readonly SemaphoreSlim _theme = new(1);
    private readonly SemaphoreSlim _signIn = new(1);
    private readonly CancellationTokenSource _stop = new();
    internal HttpMessageInvoker Client => client;

    internal sealed record File(byte[] Body, byte[]? Gzip, string ContentType, string? Policy, DateTimeOffset Until)
    {
        internal async Task Write(HttpContext c)
        {
            var h = c.Response.Headers;
            var gzip = Gzip != null && c.Request.GetTypedHeaders().AcceptEncoding?.Any(e =>
                e.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && e.Quality != 0) == true;
            var bytes = gzip ? Gzip! : Body;
            c.Response.ContentType = ContentType;
            c.Response.ContentLength = bytes.Length;
            h.Vary = "Accept-Encoding";
            h.CacheControl = $"private, max-age={Math.Max(0, (int)(Until - DateTimeOffset.UtcNow).TotalSeconds)}";
            h["X-Content-Type-Options"] = "nosniff";
            h["Cross-Origin-Resource-Policy"] = "same-origin";
            h.XFrameOptions = "DENY";
            if (Policy != null) h.ContentSecurityPolicy = Policy;
            h.Append("Content-Security-Policy", "frame-ancestors 'none'");
            if (gzip) h.ContentEncoding = "gzip";
            await c.Response.Body.WriteAsync(bytes.AsMemory(), c.RequestAborted);
        }
    }

    internal static bool IsFile(string path) => path is "/assets/artemis-watermark.png" or "/assets/favicon.svg" ||
        path.Length <= 200 && Build.IsMatch(path);

    internal static bool Candidate(HttpRequest request) =>
        request.Path.Value is { } path && IsFile(path) && !request.QueryString.HasValue &&
        request.ContentLength is null or 0 && PublicAssets.PlainAsset(request);

    // Only warm resources the site's own document already preloads. Opening
    // an unrelated shortcut never starts an Artemis connection.
    internal void Warm(string site, string path, CancellationToken revoked)
    {
        if (revoked.IsCancellationRequested || !IsFile(path)) return;
        var key = (site, path);
        if (!_store.TryGetValue(key, out _) && !_pending.ContainsKey(key)) _ = Queue(key, revoked);
    }

    // A new private context has no sign-in. Discover the current build from
    // anonymous Link headers while Chromium starts, not on each viewer open.
    // Never request a document body or carry over cookies or redirects.
    internal async Task WarmSignIn(string site, CancellationToken revoked)
    {
        if (revoked.IsCancellationRequested || !_signIn.Wait(0)) return;
        try
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(revoked, _stop.Token);
            timer.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Head, Origin + "/login")
            {
                Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            using var response = await client.SendAsync(request, timer.Token);
            if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "text/html" &&
                response.Headers.TryGetValues("Link", out var links))
                ArtemisSite.WarmHints(ArtemisSite.MapLinks(links), this, site, revoked, includeFonts: true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or
            System.Security.SecurityException or ObjectDisposedException or FormatException) { }
        finally { _signIn.Release(); }
    }

    internal Task<File?> Fetch(string site, string path, CancellationToken revoked)
    {
        if (revoked.IsCancellationRequested || !IsFile(path)) return Task.FromResult<File?>(null);
        var key = (site, path);
        if (_store.TryGetValue<File>(key, out var file)) return Task.FromResult(file);
        if (_pending.TryGetValue(key, out var queued)) return queued.Value;
        return Queue(key, revoked);
    }

    private Task<File?> Queue((string Site, string Path) key, CancellationToken revoked)
    {
        if (_pending.Count >= 64)
            return _pending.TryGetValue(key, out var queued) ? queued.Value : Task.FromResult<File?>(null);
        return _pending.GetOrAdd(key, static (k, state) => new Lazy<Task<File?>>(
            () => state.Owner.Fill(k, state.Stop)), (Owner: this, Stop: revoked)).Value;
    }

    private static bool MatchesType(string path, string? mime) => Path.GetExtension(path) switch
    {
        ".js" => mime is "application/javascript" or "text/javascript",
        ".css" => mime == "text/css",
        ".woff" => mime is "font/woff" or "application/font-woff",
        ".woff2" => mime == "font/woff2",
        ".png" => mime == "image/png",
        ".svg" => mime == "image/svg+xml",
        _ => false
    };

    private static TimeSpan? Freshness(HttpResponseMessage response, bool build)
    {
        var headers = response.Headers;
        var content = response.Content.Headers;
        if (headers.Contains("Set-Cookie") || headers.Contains("Pragma") || headers.Contains("Location") ||
            headers.Contains("WWW-Authenticate") || headers.Contains("Vary") &&
            headers.Vary.Any(v => !v.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) ||
            content.Contains("Content-Disposition") || content.Contains("Content-Range")) return null;
        TimeSpan age;
        if (headers.Contains("Cache-Control"))
        {
            if (headers.CacheControl is not { Public: true, Private: false, NoCache: false, NoStore: false,
                NoTransform: false, MaxAge: { } explicitAge }) return null;
            age = explicitAge;
        }
        else
        {
            // Artemis supplies strong validators but no freshness directive
            // for Vite files. Require both validators for heuristic freshness.
            if (headers.ETag is not { IsWeak: false } || content.LastModified is not { } modified ||
                headers.Date is not { } date || modified >= date) return null;
            age = content.Contains("Expires") ? (content.Expires ?? date) - date : (date - modified) / 10;
        }
        return PublicAssets.Lifetime(response, age, versioned: build);
    }

    private async Task<File?> Fill((string Site, string Path) key, CancellationToken revoked)
    {
        SemaphoreSlim? slot = null;
        try
        {
            if (_store.TryGetValue<File>(key, out var cached)) return cached;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(revoked, _stop.Token);
            timer.CancelAfter(TimeSpan.FromSeconds(15));
            var ct = timer.Token;
            if (key.Path.StartsWith("/build/assets/theme-script-", StringComparison.Ordinal) &&
                key.Path.EndsWith(".js", StringComparison.Ordinal) && _theme.Wait(0)) slot = _theme;
            else
            {
                await _slots.WaitAsync(ct);
                slot = _slots;
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, Origin + key.Path)
            {
                Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            request.Headers.AcceptEncoding.ParseAdd("gzip");
            using var response = await client.SendAsync(request, ct);
            var h = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.OK || h.ContentLength is > MaxBytes or 0 ||
                !MatchesType(key.Path, h.ContentType?.MediaType) ||
                Freshness(response, key.Path.StartsWith("/build/", StringComparison.Ordinal)) is not { } ttl) return null;
            var until = DateTimeOffset.UtcNow + ttl;
            var compressed = h.ContentEncoding.Count == 1 && h.ContentEncoding.First() == "gzip";
            if (!compressed && h.ContentEncoding.Count != 0) return null;
            await response.Content.LoadIntoBufferAsync(MaxBytes, ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0 || h.ContentLength is { } size && size != bytes.Length) return null;
            byte[]? gzip = null;
            if (compressed)
            {
                gzip = bytes;
                using var decoded = new StreamContent(new GZipStream(new MemoryStream(gzip, writable: false), CompressionMode.Decompress));
                await decoded.LoadIntoBufferAsync(MaxBytes, ct);
                bytes = await decoded.ReadAsByteArrayAsync(ct);
            }
            if (bytes.Length == 0 || until <= DateTimeOffset.UtcNow || ct.IsCancellationRequested) return null;
            var policy = response.Headers.TryGetValues("Content-Security-Policy", out var values) ? string.Join(", ", values) : null;
            var result = new File(bytes, gzip, h.ContentType!.ToString(), policy, until);
            _store.Set(key, result, new MemoryCacheEntryOptions
            {
                AbsoluteExpiration = until, Size = bytes.Length + (gzip?.Length ?? 0) + 512 + 2 * (policy?.Length ?? 0)
            });
            return result;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or
            InvalidDataException or System.Security.SecurityException or ObjectDisposedException or FormatException)
        {
            return null; // Use the normal transport; never substitute an error for a script.
        }
        finally
        {
            slot?.Release();
            _pending.TryRemove(key, out _);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        client.Dispose();
        _store.Dispose();
        _stop.Dispose();
    }
}
