using System.IO.Compression;
using System.Net;
using System.Text;

namespace LocateDesk;

// Only selected site documents use this path. Assets, downloads and API
// responses still stream through YARP without buffering or decoding.
internal static class HtmlRewrite
{
    internal static async Task ApplyAsync(HttpResponseMessage response, Func<string, string> edit, CancellationToken stop,
        Action? beforeRead = null)
    {
        var original = response.Content;
        var type = original.Headers.ContentType;
        if (response.StatusCode != HttpStatusCode.OK ||
            type?.MediaType?.Equals("text/html", StringComparison.OrdinalIgnoreCase) != true ||
            type.CharSet?.Trim('"').ToLowerInvariant() is not (null or "utf-8") ||
            original.Headers.ContentDisposition != null || response.Headers.CacheControl?.NoTransform == true) return;
        var encoding = original.Headers.ContentEncoding;
        if (encoding.Count != 0 && !encoding.SequenceEqual(["gzip"], StringComparer.OrdinalIgnoreCase)) return;
        stop.ThrowIfCancellationRequested();
        beforeRead?.Invoke();
        // Bound the decoded size, not just the bytes on the wire.
        using var decoded = encoding.Count == 0 ? original :
            new StreamContent(new GZipStream(await original.ReadAsStreamAsync(stop), CompressionMode.Decompress));
        await decoded.LoadIntoBufferAsync(8 * 1024 * 1024, stop);
        var html = edit(await decoded.ReadAsStringAsync(stop));
        if (encoding.Count > 0)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            using (var writer = new StreamWriter(gzip)) writer.Write(html);
            response.Content = new ByteArrayContent(buffer.GetBuffer(), 0, (int)buffer.Length);
            response.Content.Headers.ContentEncoding.Add("gzip");
        }
        else response.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(html));
        response.Content.Headers.ContentType = type;
        response.Headers.ETag = null;
        original.Dispose();
    }
}
