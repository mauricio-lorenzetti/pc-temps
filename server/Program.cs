using System.Text.Json;
using System.Text.Json.Serialization;

// Portable = started on its own (zip release): everything lives next to the exe.
// Otherwise the project folder is used (dotnet run, or --contentRoot from the autostart task).
var contentRootArg = new ConfigurationBuilder().AddCommandLine(args).Build()["contentRoot"];
var portable = contentRootArg is null && !File.Exists("RemoteMonitor.csproj");
var firstRun = Setup.EnsureSettings(portable ? AppContext.BaseDirectory : contentRootArg ?? Directory.GetCurrentDirectory());
#if WINDOWS
Setup.OfferPawnIo();
#endif

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = portable ? AppContext.BaseDirectory : null
});
if (builder.Configuration["urls"] is null && Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null)
    builder.WebHost.UseUrls("http://0.0.0.0:8085");
builder.Services.AddSingleton<SensorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SensorService>());
builder.Services.Configure<AlertOptions>(builder.Configuration.GetSection("Alerts"));
#if WINDOWS
builder.Services.AddSingleton<INotifier, WindowsToastNotifier>();
#else
builder.Services.AddSingleton<INotifier, LinuxDesktopNotifier>();
#endif
builder.Services.AddSingleton<INotifier, NtfyNotifier>();
builder.Services.AddSingleton<AlertService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlertService>());
builder.Services.AddHostedService<TrayService>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

// Thresholds come from appsettings.json, which ASP.NET reloads automatically when the file changes.
// assetVersion changes whenever a file in wwwroot changes or the server restarts; open pages reload themselves.
var bootId = DateTime.UtcNow.Ticks.ToString("x");
var assetRev = 0;
var watcher = new FileSystemWatcher(app.Environment.WebRootPath) { IncludeSubdirectories = true, EnableRaisingEvents = true };
FileSystemEventHandler bump = (_, _) => Interlocked.Increment(ref assetRev);
watcher.Changed += bump; watcher.Created += bump; watcher.Deleted += bump;
watcher.Renamed += (_, _) => Interlocked.Increment(ref assetRev);

object Payload(TempSnapshot s) => new
{
    s.Timestamp, s.Cpu, s.Gpu, s.Ram, s.Vram,
    Stats = app.Services.GetRequiredService<SensorService>().Stats.ToJson(),
    Thresholds = new
    {
        Cpu = app.Configuration.GetValue("Thresholds:Cpu", 85.0),
        Gpu = app.Configuration.GetValue("Thresholds:Gpu", 95.0)
    },
    HasSetup = true, // tells the page that this server has the settings screen
    AssetVersion = $"{bootId}-{Volatile.Read(ref assetRev)}",
    Alerts = app.Services.GetRequiredService<AlertService>().Active
};

SettingsApi.Map(app);
app.Lifetime.ApplicationStarted.Register(() =>
{
    Net.Port = new Uri(app.Urls.First()).Port;
    if (firstRun && Environment.UserInteractive) Setup.OpenAsUser(Net.LocalUrl + "welcome");
});

app.MapGet("/api/alerts", (AlertService a) => Results.Json(new
{
    active = a.Active,
    recent = a.Recent.Select(x => new { x.Time, x.SensorId, kind = x.Kind.ToString(), x.Title, x.Body })
}, json));
app.MapPost("/api/alerts/test", async (AlertService a, CancellationToken ct) => Results.Json(await a.SendTest(ct), json));

// Works from any device on the network, like the page itself, but not from other websites.
app.MapPost("/api/stats/reset", (HttpContext c, SensorService s) =>
{
    if (c.Request.Headers.Origin != $"{c.Request.Scheme}://{c.Request.Host}") return Results.StatusCode(403);
    s.Stats.Reset(s.Snapshot);
    return Results.Json(Payload(s.Snapshot), json);
});

// App names say what the user is doing, so other devices see them only when that is switched on.
app.MapGet("/api/processes", (HttpContext c, SensorService s) =>
    app.Configuration.GetValue("ShowProcessesOnNetwork", false) || SettingsApi.IsThisPc(c)
        ? Results.Json(Processes.Report(s.Snapshot.Ram?.Used), json) : Results.StatusCode(403));

app.MapGet("/api/temps", (SensorService s) => Results.Json(Payload(s.Snapshot), json));
app.MapGet("/api/sensors", (SensorService s) => Results.Json(s.ListSensors(), json));
app.MapGet("/api/stream", async (HttpContext ctx, SensorService s) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";
    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
    // Also end on shutdown, otherwise an open dashboard delays stopping the server by up to 30 s.
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping);
    var ct = stop.Token;
    try
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(Payload(s.Snapshot), json)}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
        } while (await timer.WaitForNextTickAsync(ct));
    }
    catch (OperationCanceledException) { }
});

try { app.Run(); }
catch (IOException e) when (portable) { Setup.ShowStartError(e); Environment.ExitCode = 1; }

record CpuInfo(string? Name, double? Temp);
record GpuInfo(string? Name, double? Hotspot, double? Core, bool HasHotspot = false);
/// <summary>Memory in GB (1024-based, as Windows and most tools show it).</summary>
record MemInfo(double Used, double? Total)
{
    public static MemInfo FromBytes(double used, double? total) => new(Gb(used), total is > 0 ? Gb(total.Value) : null);
    /// <summary>Linux: swap space.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public MemInfo? Swap { get; init; }
    /// <summary>Windows: memory promised to programs, and the limit (RAM + page file).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public MemInfo? Committed { get; init; }
    /// <summary>RAM holding file data that the system can take back at any time.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Cached { get; init; }
    /// <summary>MB per second moving to and from swap.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Paging { get; init; }
    /// <summary>Video memory only: system RAM borrowed by the GPU.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public MemInfo? Shared { get; init; }
    public static double Gb(double bytes) => Math.Round(bytes / (1L << 30), 2);
}
record TempSnapshot(DateTime Timestamp, CpuInfo Cpu, GpuInfo Gpu, MemInfo? Ram = null, MemInfo? Vram = null);
