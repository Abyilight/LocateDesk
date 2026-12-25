using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace LocateDesk;

// Used only for anonymous YouTube launches on the IP portal.
internal sealed class YouTubeDelivery(HttpMessageInvoker transport) : IDisposable
{
    private const string Site = "https://www.youtube.com";
    private static readonly Regex VideoId = new(@"^/[a-zA-Z0-9_-]{11}\z", RegexOptions.NonBacktracking);
    private static readonly Regex Poster = new(@"^/vi/[a-zA-Z0-9_-]{11}/hqdefault\.jpg\z", RegexOptions.NonBacktracking);
    private static readonly Regex Feed = new(@"^\?channel_id=UC[a-zA-Z0-9_-]{22}\z", RegexOptions.NonBacktracking);
    private static readonly Regex Build = new(
        @"^/s/(?:(?:desktop|player)/[a-f0-9]{8,32}/.+\.(?:js|css)|_/ytmainappweb/_/(?:js|ss)/k=ytmainappweb\.[a-zA-Z0-9_.-]+/.+)\z",
        RegexOptions.NonBacktracking);
    private static readonly Regex Primary = new(
        "\"serverAbrStreamingUrl\"\\s*:\\s*\"https://([a-z0-9.-]+)/videoplayback\\?", RegexOptions.NonBacktracking);
    private static readonly Regex Cdn = new(@"^rr?[0-9]+---sn-[a-z0-9-]+\.googlevideo\.com\z", RegexOptions.NonBacktracking);
    private static readonly Regex PlayerScript = new(@"^/js/th/[a-zA-Z0-9_-]{10,128}\.js\z", RegexOptions.NonBacktracking);
    private static readonly Regex Icon = new(
        @"^youtube_(?:outline|fill)(?:_experimental)?/[a-z0-9_-]+/v[0-9]+/[0-9]+px\.svg\z", RegexOptions.NonBacktracking);
    private static readonly Regex FontSheet = new(
        """<link\s+rel=["']stylesheet["']\s+href=["'](?:https?:)?//fonts\.googleapis\.com/css2?\?""",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Desktop = new(
        """<script id="base-js" [^>]*?src="(/s/_/ytmainappweb/_/js/k=ytmainappweb\.[a-zA-Z0-9_.=/-]+/m=base)"[\s>]""",
        RegexOptions.NonBacktracking);

    internal static bool VideoHost(string host) => Cdn.IsMatch(host) && Uri.CheckHostName(host) == UriHostNameType.Dns;

    internal static bool IsPlayerScript(ReadOnlySpan<char> path) => PlayerScript.IsMatch(path);

    internal static bool IsIcon(string host, ReadOnlySpan<char> path)
    {
        var folder = host switch
        {
            "fonts.gstatic.com" => "/s/i/",
            "www.gstatic.com" => "/youtube/img/icons/web/",
            _ => null
        };
        return folder != null && path.StartsWith(folder, StringComparison.Ordinal) && Icon.IsMatch(path[folder.Length..]);
    }

    // The regular www/bare redirect rule does not cover youtu.be. Resolve
    // only video permalinks, before issuing the normal www site grant.
    internal static string Canonical(string address)
    {
        if (address.Length > 4096 || address.Contains('\\') || address.Any(char.IsControl) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.UserInfo.Length != 0 || !url.IsDefaultPort) return address;
        if (url.IdnHost == "youtu.be" && VideoId.IsMatch(url.AbsolutePath))
            return Site + "/watch?v=" + url.AbsolutePath[1..] + (url.Query.Length > 1 ? "&" + url.Query[1..] : "") + url.Fragment;
        if (url.IdnHost is "youtube.com" or "m.youtube.com" &&
            (url.AbsolutePath is "/" or "/watch" or "/results" or "/playlist" ||
             url.AbsolutePath.StartsWith("/shorts/", StringComparison.Ordinal) ||
             url.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal)))
            return Site + url.PathAndQuery + url.Fragment;
        return address;
    }

    internal static bool IsBundle(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && !request.QueryString.HasValue &&
        request.Path.Value is { } path && Build.IsMatch(path) && !SiteTransformer.IsDocument(request);

    internal static bool IsPoster(Uri target) =>
        target.IdnHost == "i.ytimg.com" && Poster.IsMatch(target.PathAndQuery);

    internal static bool IsFeed(HttpRequest request) =>
        request.Path.Value == "/feeds/videos.xml" && HttpMethods.IsGet(request.Method) &&
        request.QueryString.Value is { } query && Feed.IsMatch(query) &&
        request.Headers.Accept == "application/atom+xml, application/xml, text/xml" &&
        (request.Headers["Sec-Fetch-Dest"].Count == 0 || request.Headers["Sec-Fetch-Dest"] == "empty") &&
        !SiteTransformer.IsDocument(request);

    // A remote stylesheet in the parser's critical path also blocks every
    // subsequent synchronous script. Start with system fonts, and apply
    // the original stylesheet only when it actually finishes loading.
    internal static string DeferFonts(string html) => FontSheet.Replace(html,
        m => m.Value.Insert(5, " media=\"not all\" data-ld-font fetchpriority=\"low\""));

    // Move only the desktop app ahead of other parser dependencies. Loading
    // the large player module here too would compete with the first images.
    internal static string Preload(string html, string nonce)
    {
        if (html.Contains("m=late,app", StringComparison.Ordinal)) return "";
        var match = Desktop.Match(html);
        if (!match.Success || match.Groups[1].Length > 512) return "";
        var path = match.Groups[1].Value;
        if (path.Contains("..", StringComparison.Ordinal)) return "";
        return $"<link rel=\"preload\" href=\"{path}\" as=\"script\" nonce=\"{nonce}\" fetchpriority=\"high\">";
    }

    // Start only on a confirmed empty home. Mere renderer registrations
    // in the bootstrap script are not evidence that the feed is empty.
    internal static bool EmptyHome(string html)
    {
        var start = html.IndexOf("var ytInitialData =", StringComparison.Ordinal);
        if (start < 0) return false;
        var data = html.AsSpan(start);
        return data.Contains("\"richGridRenderer\":{\"contents\":[{\"richSectionRenderer\":{\"content\":{\"feedNudgeRenderer\":", StringComparison.Ordinal) &&
            !data.Contains("\"richItemRenderer\":", StringComparison.Ordinal) &&
            !data.Contains("\"richShelfRenderer\":", StringComparison.Ordinal) &&
            !data.Contains("\"videoRenderer\":", StringComparison.Ordinal) &&
            !data.Contains("\"lockupViewModel\":", StringComparison.Ordinal);
    }

    // Extract the hostname only. Never fetch, log or cache a signed segment
    // URL. The real player remains responsible for selecting and reading media.
    internal static string? PlayerHost(string html)
    {
        var match = Primary.Match(html);
        return match.Success && VideoHost(match.Groups[1].Value) ? match.Groups[1].Value : null;
    }

    private readonly MemoryCache _recent = new(new MemoryCacheOptions { SizeLimit = 64 });
    private int _warming;

    // Start the thumbnail, icon and player dependency connections while we
    // wait for the document. The first wave of icons would otherwise occupy
    // all of the browser's HTTP/1.1 sockets during the upstream handshake.
    internal void WarmPage(CancellationToken revoked)
    {
        Warm("i.ytimg.com", revoked);
        Warm("fonts.gstatic.com", revoked);
        Warm("www.google.com", revoked);
    }

    // Overlap DNS, CONNECT and TLS with the browser loading the player. Use
    // the exact guarded connection pool used for playback, without cookies.
    internal void Warm(string host, CancellationToken revoked)
    {
        if (revoked.IsCancellationRequested || host is not ("i.ytimg.com" or "fonts.gstatic.com" or "www.google.com") &&
            !VideoHost(host)) return;
        lock (_recent)
        {
            if (_warming >= 4 || _recent.TryGetValue(host, out _)) return;
            _recent.Set(host, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) });
            _warming++;
        }
        _ = Connect(host, revoked);
    }

    private async Task Connect(string host, CancellationToken revoked)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(revoked);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var probe = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/generate_204")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            using var response = await transport.SendAsync(probe, timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or
            ObjectDisposedException or System.Security.SecurityException)
        {
            // Optional warm-up must never fail the page or trigger a media retry.
        }
        finally { lock (_recent) _warming--; }
    }

    internal HttpMessageInvoker Client => transport;

    public void Dispose()
    {
        _recent.Dispose();
        transport.Dispose();
    }
}
