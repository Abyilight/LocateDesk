using LocateDesk;
using Microsoft.Playwright;

internal static class BrowserScreenshotTests
{
    // Use a fresh page with no network resources. The green region is only
    // visible when the entire scrolled viewport, not its top-left crop, is used.
    internal static async Task Check(IPage page)
    {
        await page.SetViewportSizeAsync(1440, 900);
        await page.SetContentAsync("""
            <style>
              body { margin:0; width:3000px; height:3000px; background:red }
              div { position:absolute; left:1600px; top:1700px; width:200px; height:200px; background:lime }
            </style>
            <div></div><script>scrollTo(300,900)</script>
            """);

        async Task Verify(BrowserFrames.Profile profile, int width, int height)
        {
            var bytes = await BrowserScreenshot.Capture(page, profile);
            var ok = await page.EvaluateAsync<bool>("""
                async ([jpeg, width, height]) => {
                  const img = new Image();
                  img.src = "data:image/jpeg;base64," + jpeg;
                  await img.decode();
                  const ctx = document.createElement("canvas").getContext("2d");
                  ctx.drawImage(img, width - 10, height - 10, 1, 1, 0, 0, 1, 1);
                  return img.width === width && img.height === height && ctx.getImageData(0, 0, 1, 1).data[1] > 200 &&
                    innerWidth === 1440 && innerHeight === 900 && scrollX === 300 && scrollY === 900;
                }
                """, new object[] { Convert.ToBase64String(bytes), width, height });
            if (!ok) throw new Exception($"Fallback capture did not preserve the scrolled viewport at {width}x{height}.");
        }

        await Verify(new(1152, 768, 57), 1152, 720); // Width bound.
        await Verify(new(896, 500, 48), 800, 500);   // Height bound.
        await Verify(BrowserFrames.Sharp, 1440, 900); // Never upscale.
        Console.WriteLine("PASS: fallback JPEG respects quality profile bounds, scroll position and viewport.");
    }
}
