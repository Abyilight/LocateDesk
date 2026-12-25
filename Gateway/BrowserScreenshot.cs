using Microsoft.Playwright;

namespace LocateDesk;

internal static class BrowserScreenshot
{
    internal static async Task<byte[]> Capture(IPage page, BrowserFrames.Profile profile)
    {
        // BrowserHost uses a 1x viewport. Leave the ordinary screenshot path
        // alone when no downscaling is needed.
        if (page.ViewportSize is { } size && size.Width <= profile.Width && size.Height <= profile.Height)
            return await page.ScreenshotAsync(new() { Type = ScreenshotType.Jpeg, Quality = profile.Quality, Timeout = 3000 });

        // Scale the visible rectangle in Chromium, not the page layout. A clip
        // starts in document coordinates, so include the current scroll offset.
        var session = await page.Context.NewCDPSessionAsync(page);
        try
        {
            var metrics = await session.SendAsync("Page.getLayoutMetrics", options: new() { Timeout = 3000 });
            var view = metrics!.Value.GetProperty("cssVisualViewport");
            var width = view.GetProperty("clientWidth").GetDouble();
            var height = view.GetProperty("clientHeight").GetDouble();
            var scale = Math.Min(1, Math.Min(profile.Width / width, profile.Height / height));
            var capture = await session.SendAsync("Page.captureScreenshot", new()
            {
                ["format"] = "jpeg",
                ["quality"] = profile.Quality,
                ["captureBeyondViewport"] = false,
                ["clip"] = new
                {
                    x = view.GetProperty("pageX").GetDouble(),
                    y = view.GetProperty("pageY").GetDouble(),
                    width, height, scale
                }
            }, new() { Timeout = 3000 });
            return capture!.Value.GetProperty("data").GetBytesFromBase64();
        }
        finally { await session.DetachAsync(); }
    }
}
