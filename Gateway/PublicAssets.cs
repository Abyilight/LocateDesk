using System.Collections.Frozen;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Options;

namespace LocateDesk;

// A separate, bounded output cache *inside* site authorization. The normal
// portal, managed shortcuts, documents and streams never enter this pipeline.
internal sealed class PublicAssets : IOutputCachePolicy
{
    private static readonly string[] Variants = ["Accept", "Accept-Encoding", "Accept-Language", "Origin", "User-Agent"];
    private static readonly FrozenSet<string> BrowserHeaders = Variants.Concat([
        "Connection", "Host", "Cookie", "Referer", "Priority", "Sec-Fetch-Dest", "Sec-Fetch-Mode",
        "Sec-Fetch-Site", "Sec-CH-UA", "Sec-CH-UA-Mobile", "Sec-CH-UA-Platform"
    ]).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> AssetTypes = new[] {
        "text/css", "text/javascript", "application/javascript", "application/wasm",
        "font/woff", "font/woff2", "font/ttf", "font/otf", "application/font-woff",
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif", "image/x-icon",
        "image/vnd.microsoft.icon", "image/svg+xml"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> Extensions = new[] {
        ".css", ".js", ".mjs", ".wasm", ".woff", ".woff2", ".ttf", ".otf",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".avif", ".svg", ".ico"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Match the end of the filename stem, not a hash in a directory or query.
    private static bool Fingerprinted(ReadOnlySpan<char> stem)
    {
        if (stem.EndsWith(".min", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        var hash = stem[(stem.LastIndexOfAny('.', '-', '_') + 1)..];
        if (hash.Length is < 8 or > 64) return false;
        foreach (var ch in hash)
            if (!char.IsAsciiHexDigit(ch)) return false;
        return true;
    }

    // Coalesce generated JS/CSS bundle requests before the first response.
    // A Vite-style suffix is only a hint: still require an explicit public
    // immutable response for reuse and keep the 1 MiB / 5 minute limits.
    private static bool Bundle(ReadOnlySpan<char> stem)
    {
        if (stem.EndsWith(".chunk", StringComparison.OrdinalIgnoreCase))
            return Fingerprinted(stem[..^6]);
        if (stem.Length < 10 || stem[^9] != '-') return false;
        bool upper = false, lower = false, digit = false;
        foreach (var ch in stem[^8..])
        {
            if (char.IsAsciiLetterUpper(ch)) upper = true;
            else if (char.IsAsciiLetterLower(ch)) lower = true;
            else if (char.IsAsciiDigit(ch)) digit = true;
            else if (ch is not ('-' or '_')) return false;
        }
        return upper && lower && digit;
    }

    internal enum FileKind { Generic, Fingerprinted, Bundle, YouTubeBundle, YouTubeFeed }
    internal sealed record Fetch(string Site, Func<Task> Forward, FileKind Kind = FileKind.Generic)
    {
        public TimeSpan? Lifetime { get; set; }
    }

    internal static void Configure(OutputCacheOptions options)
    {
        options.SizeLimit = 32 * 1024 * 1024;
        options.MaximumBodySize = 1024 * 1024;
        options.UseCaseSensitivePaths = true;
        options.AddBasePolicy(new PublicAssets());
    }

    // Both pipelines share the same bounded store. Allow larger individual
    // entries only on the versioned static file path.
    private sealed class BundleServices(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type type)
        {
            if (type != typeof(IOptions<OutputCacheOptions>)) return inner.GetService(type);
            var options = new OutputCacheOptions();
            Configure(options);
            options.MaximumBodySize = 4 * 1024 * 1024;
            return Options.Create(options);
        }
    }

    internal static RequestDelegate Pipeline(IServiceProvider services, bool largeFiles = false)
    {
        var pipeline = new ApplicationBuilder(largeFiles ? new BundleServices(services) : services);
        pipeline.UseOutputCache();
        pipeline.Run(c => c.Features.Get<Fetch>()!.Forward());
        return pipeline.Build();
    }

    internal static FileKind? Candidate(HttpRequest request, Access access, MediaAsset? asset = null, MediaSite? media = null)
    {
        var kind = asset == null && media != null ? media.PublicFile(request) : FileKind.Generic;
        if (!Eligible(request, access, asset, kind)) return null;
        if (asset != null || kind != FileKind.Generic) return kind;

        // On plain LAN HTTP, even a streaming API GET may lack Fetch Metadata.
        // Don't run arbitrary downloads or long polls through the output cache.
        var path = request.Path.Value.AsSpan();
        var name = path[(path.LastIndexOf('/') + 1)..];
        var extension = Path.GetExtension(name);
        if (Extensions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extension))
        {
            if (!request.QueryString.HasValue)
            {
                var stem = name[..^extension.Length];
                if (Fingerprinted(stem)) return FileKind.Fingerprinted;
                if ((extension is ".js" or ".mjs" or ".css") &&
                    (path.StartsWith("/assets/", StringComparison.Ordinal) ||
                     path.StartsWith("/build/", StringComparison.Ordinal) ||
                     path.StartsWith("/dist/", StringComparison.Ordinal) ||
                     path.StartsWith("/static/", StringComparison.Ordinal)) && Bundle(stem))
                    return FileKind.Bundle;
            }
            return kind;
        }
        var accept = request.Headers.Accept.ToString();
        return request.Headers["Sec-Fetch-Dest"].Count > 0 ||
            accept.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
            accept.StartsWith("font/", StringComparison.OrdinalIgnoreCase) ||
            accept.StartsWith("text/css", StringComparison.OrdinalIgnoreCase) ? kind : null;
    }

    internal static bool Eligible(HttpRequest request, Access access, MediaAsset? asset = null, FileKind kind = FileKind.Generic)
    {
        // Only IP-mode grants have an upstream cookie jar. Browser cookies
        // (including the HttpOnly grant) are never sent upstream in this mode.
        var h = request.Headers;
        if (!access.Site.OnDemand || access.Site.Shared || access.UpstreamCookies == null ||
            request.Path == "/" || !AssetRequest(request, kind == FileKind.YouTubeFeed) ||
            h.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)) return false;
        if (asset != null)
        {
            if (!asset.VersionedBundle && !asset.PublicPoster) return false;
        }
        else if ((kind is FileKind.Generic or FileKind.Fingerprinted or FileKind.Bundle) &&
            access.UpstreamCookies.Count != 0) return false;
        // Bypass range, reload, conditional and custom credential headers.
        if (!PlainHeaders(h)) return false;
        if (kind == FileKind.YouTubeFeed) return YouTubeDelivery.IsFeed(request);
        return !request.QueryString.HasValue || request.QueryString.Value.Length <= 128 &&
            request.Query.Keys.All(key => key is "v" or "ver" or "version" or "hash" or "cb" or "lang");
    }

    private static bool AssetRequest(HttpRequest request, bool feed = false)
    {
        if (!HttpMethods.IsGet(request.Method) || SiteTransformer.IsDocument(request)) return false;
        var dest = request.Headers["Sec-Fetch-Dest"];
        if (dest.Count > 0) return feed ? dest == "empty" : dest.ToString() is "style" or "image" or "font" or "script";
        // Chrome omits Fetch Metadata on insecure LAN origins.
        return !request.IsHttps && request.Headers["Sec-Fetch-Mode"].Count == 0;
    }

    internal static bool PlainAsset(HttpRequest request) =>
        AssetRequest(request) && !request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) &&
        PlainHeaders(request.Headers);

    internal static bool PlainHeaders<T>(IEnumerable<KeyValuePair<string, T>> headers)
    {
        foreach (var header in headers)
            if (!BrowserHeaders.Contains(header.Key)) return false;
        return true;
    }

    // A .js URL can also return a login page or JSON. Check the actual response.
    internal static bool IsStatic(HttpRequest request, HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType is { } type && AssetTypes.Contains(type) && AssetRequest(request);

    internal static TimeSpan? Lifetime(HttpResponseMessage response, TimeSpan maxAge, bool versioned = false)
    {
        var h = response.Headers;
        if (h.CacheControl?.SharedMaxAge is { } shared && shared < maxAge) maxAge = shared;
        var age = h.Age ?? TimeSpan.Zero;
        if (h.Date is { } date)
        {
            var elapsed = DateTimeOffset.UtcNow - date;
            if (elapsed > age) age = elapsed;
        }
        var seconds = Math.Min(versioned ? 3600 : 300, (maxAge - age).TotalSeconds);
        return seconds >= 1 ? TimeSpan.FromSeconds(seconds) : null;
    }

    // Called only after the transformer has checked the *original* request,
    // cookies, cache directives, status and resource type, before headers change.
    internal static void Admit(HttpContext c, HttpResponseMessage response, TimeSpan ttl, MediaAsset? asset = null)
    {
        if (c.Features.Get<Fetch>() is not { } fetch ||
            (fetch.Kind is FileKind.YouTubeBundle or FileKind.Bundle) && response.Content.Headers.ContentType?.MediaType is not
                ("text/javascript" or "application/javascript" or "text/css") ||
            fetch.Kind == FileKind.YouTubeFeed && !IsFeedResponse(response) ||
            ((fetch.Kind is FileKind.Generic or FileKind.Bundle) && asset?.VersionedBundle != true && asset?.PublicPoster != true &&
             response.Headers.CacheControl?.Extensions.Any(x => x.Name.Equals("immutable", StringComparison.OrdinalIgnoreCase)) != true) ||
            response.Headers.Vary.Any(v => !Variants.Contains(v, StringComparer.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentDisposition != null || response.Headers.Location != null) return;
        fetch.Lifetime = ttl;
    }

    internal static bool IsFeedResponse(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType is "text/xml" or "application/xml" or "application/atom+xml";

    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken token)
    {
        if (context.HttpContext.Features.Get<Fetch>() is not { } fetch) return ValueTask.CompletedTask;
        context.EnableOutputCaching = context.AllowCacheLookup = context.AllowCacheStorage = true;
        // Concurrent clients can share a successful public fill. Never make
        // arbitrary unversioned requests (including long polls) wait in line.
        context.AllowLocking = fetch.Kind != FileKind.Generic;
        context.CacheVaryByRules.CacheKeyPrefix = fetch.Site;
        context.CacheVaryByRules.HeaderNames = Variants;
        // Include the exact version string, not a sorted or case-folded query.
        context.CacheVaryByRules.VaryByValues["version"] = context.HttpContext.Request.QueryString.Value ?? "";
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken token) => ValueTask.CompletedTask;

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken token)
    {
        var c = context.HttpContext;
        var ttl = c.Features.Get<Fetch>()?.Lifetime;
        context.AllowCacheStorage = ttl != null && c.Response.StatusCode == 200 && c.Response.Headers.SetCookie.Count == 0;
        context.ResponseExpirationTimeSpan = ttl;
        return ValueTask.CompletedTask;
    }
}
