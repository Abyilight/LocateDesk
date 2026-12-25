using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using LocateDesk;

int? quickPort = null;
if (args is [var first, ..] && !first.StartsWith("--", StringComparison.Ordinal))
{
    if (!int.TryParse(first, out int port) || port is < 1 or > 65535)
    {
        Console.Error.WriteLine("Usage: LocateDesk.exe [LAN port: 1-65535]  (example: LocateDesk.exe 8000)");
        Environment.ExitCode = 1;
        return;
    }
    quickPort = port;
    args = args[1..];
}

SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args, ContentRootPath = AppContext.BaseDirectory
});
var hosting = builder.Configuration.GetSection("Desk").Get<Hosting>() ?? new Hosting();
hosting.Configure(builder, quickPort);
builder.Services.AddWindowsService(o => o.ServiceName = "LocateDesk");
builder.Services.AddSingleton(hosting);
builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<DeskState>();
builder.Services.AddSingleton<GatewayInventory>();
builder.Services.AddSingleton<Examples>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Examples>());
builder.Services.AddHttpForwarder();
builder.Services.AddOutputCache(PublicAssets.Configure);
builder.Services.AddSingleton(_ => new ArtemisDelivery(ProxyAdapter.CreateInvoker(true, hosting.LocalWebProxyPort)));
builder.Services.AddSingleton<ISiteAdapter,ProxyAdapter>();
builder.Services.AddSingleton<ISiteAdapter,TestSite>();
builder.Services.AddSingleton<BrowserHost>();
builder.Services.AddSingleton<VideoPool>();
builder.Services.AddSingleton<BrowserAdapter>();
builder.Services.AddSingleton<ISiteAdapter>(sp => sp.GetRequiredService<BrowserAdapter>());
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    foreach (var (policy, count) in new[] { ("login", 8), ("enroll", 30), ("launch", 180) })
        options.AddPolicy(policy, ctx => RateLimitPartition.GetFixedWindowLimiter(
            Portal.Address(ctx), _ => new FixedWindowRateLimiterOptions { PermitLimit = count, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
var state = app.Services.GetRequiredService<DeskState>();
var lanListeners = app.Services.GetService<LanListeners>();
var handlers = app.Services.GetServices<ISiteAdapter>().ToDictionary(a => a.Kind);
app.UseWebSockets();
app.Use(async (ctx, next) =>
{
    try
    {
        var endpoint = hosting.Endpoint(ctx);
        if (endpoint == null) { ctx.Response.StatusCode = 400; return; }
        ctx.Items["portal"] = endpoint;
        // On a literal IP the socket port, not the Host header, selects the site.
        if (ctx.Connection.LocalPort != endpoint.Port || !Hosting.SameHost(ctx, endpoint))
        {
            await SiteRouter.Run(ctx, endpoint, state, handlers, lanListeners?.SiteAt(ctx.Connection.LocalPort));
            return;
        }
        Portal.SecurityHeaders(ctx);
        var path = ctx.Request.Path;
        if (Hosting.IsIpPortal(endpoint) && (path.StartsWithSegments("/admin") ||
            path.StartsWithSegments("/api/admin") || path.StartsWithSegments("/api/login")))
            throw new DeskError(403, "Open the admin console on the server.");
        if (ctx.Request.Path.StartsWithSegments("/api") && !Portal.ValidApi(ctx, endpoint))
            throw new DeskError(403, "Use the LocateDesk portal to perform this action.");
        await next(ctx);
    }
    catch (DeskError error) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = error.Status;
        await ctx.Response.WriteAsJsonAsync(new { error = error.Message });
    }
    catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
});
app.UseRouting();
app.UseRateLimiter();
app.MapStaticAssets();
app.MapPortal();
app.Lifetime.ApplicationStarted.Register(() =>
{
    // On upgrades with enabled browser shortcuts start only the sandbox,
    // never a website, a sign-in or a saved user profile.
    if (state.HasBrowserSites)
        _ = app.Services.GetRequiredService<BrowserHost>().WarmBrowser(app.Lifetime.ApplicationStopping);
    Console.WriteLine($"LocateDesk   {hosting.Local}   |   Admin: {hosting.Local}admin");
    Console.WriteLine(hosting.Lan == null ? "Local-only mode" : $"LAN: {hosting.Lan}");
    if (Environment.UserInteractive && builder.Configuration.GetValue<bool>("OpenPortal"))
    {
        var address = state.NeedsSetup ? new Uri(hosting.Local, "admin") : hosting.Local;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Console.WriteLine($"Open in browser: {address}"); }
    }
});
using var cleanup = new Timer(_ => state.Sweep(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
await app.RunAsync();
