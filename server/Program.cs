using System.Text.Json;
using LibreHardwareMonitor.Hardware;

// Portable = started on its own (zip release): everything lives next to the exe.
// Otherwise the project folder is used (dotnet run, or --contentRoot from the autostart task).
var contentRootArg = new ConfigurationBuilder().AddCommandLine(args).Build()["contentRoot"];
var portable = contentRootArg is null && !File.Exists("RemoteMonitor.csproj");
var firstRun = Setup.EnsureSettings(portable ? AppContext.BaseDirectory : contentRootArg ?? Directory.GetCurrentDirectory());
Setup.OfferPawnIo();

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
builder.Services.AddSingleton<INotifier, WindowsToastNotifier>();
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
    s.Timestamp, s.Cpu, s.Gpu,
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

app.MapGet("/api/temps", (SensorService s) => Results.Json(Payload(s.Snapshot), json));
app.MapGet("/api/sensors", (SensorService s) => Results.Json(s.ListSensors(), json));
app.MapGet("/api/stream", async (HttpContext ctx, SensorService s) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";
    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
    var ct = ctx.RequestAborted;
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
catch (IOException e) when (portable) { Setup.ShowStartError(e); }

record CpuInfo(string? Name, double? Temp);
record GpuInfo(string? Name, double? Hotspot, double? Core, bool HasHotspot = false);
record TempSnapshot(DateTime Timestamp, CpuInfo Cpu, GpuInfo Gpu);

sealed class SensorService : BackgroundService
{
    private readonly object _lock = new();
    private readonly Computer _computer = new() { IsCpuEnabled = true, IsGpuEnabled = true };
    private TempSnapshot _snap = new(DateTime.UtcNow, new(null, null), new(null, null, null));
    /// <summary>The CPU's own temperature limit, when it reports one (Intel: reading + distance to limit).</summary>
    public double? CpuMax { get; private set; }
    public TempSnapshot Snapshot { get { lock (_lock) return _snap; } }

    static double? R(float? v) => v is float f && !float.IsNaN(f) ? Math.Round(f, 1) : null;

    static IEnumerable<IHardware> All(IHardware h)
    {
        yield return h;
        foreach (var s in h.SubHardware) foreach (var x in All(s)) yield return x;
    }

    static void UpdateAll(IHardware h) { h.Update(); foreach (var s in h.SubHardware) UpdateAll(s); }

    public override Task StartAsync(CancellationToken ct)
    {
        lock (_lock) _computer.Open();
        return base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try { Refresh(); } catch (Exception e) { Console.Error.WriteLine(e.Message); }
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    void Refresh()
    {
        lock (_lock)
        {
            foreach (var h in _computer.Hardware) UpdateAll(h);
            var all = _computer.Hardware.SelectMany(All).ToList();

            var cpu = all.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            double? cpuTemp = null;
            if (cpu != null)
            {
                var temps = cpu.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue).ToList();
                const string distance = " Distance to TjMax";
                var left = temps.FirstOrDefault(s => s.Name.EndsWith(distance) && s.Value > 0);
                var core0 = left is null ? null : temps.FirstOrDefault(s => s.Name == left.Name[..^distance.Length]);
                if (core0?.Value is > 0) CpuMax = Math.Round(core0.Value.Value + left!.Value!.Value);
                temps.RemoveAll(s => s.Name.EndsWith(distance)); // a margin, not a temperature

                var pkg = temps.FirstOrDefault(s => s.Name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase));
                if (pkg != null) cpuTemp = R(pkg.Value);
                else
                {
                    var cores = temps.Where(s => s.Name.StartsWith("Core", StringComparison.OrdinalIgnoreCase)).ToList();
                    var pool = cores.Count > 0 ? cores : temps;
                    if (pool.Count > 0) cpuTemp = R(pool.Max(s => s.Value));
                }
            }

            // With several GPUs, prefer one that has a hotspot sensor (i.e. the dedicated card), then NVIDIA, then AMD.
            static bool IsHotspot(ISensor s) => s.SensorType == SensorType.Temperature &&
                (s.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("Junction", StringComparison.OrdinalIgnoreCase));
            var gpu = all.Where(h => h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel)
                .OrderByDescending(h => h.Sensors.Any(IsHotspot))
                .ThenBy(h => h.HardwareType switch { HardwareType.GpuNvidia => 0, HardwareType.GpuAmd => 1, _ => 2 })
                .FirstOrDefault();
            var hasHotspot = gpu?.Sensors.Any(IsHotspot) ?? false;
            double? hot = null, core = null;
            if (gpu != null)
            {
                var temps = gpu.Sensors.Where(s => s.SensorType == SensorType.Temperature).ToList();
                var hs = temps.FirstOrDefault(IsHotspot);

                var c = temps.FirstOrDefault(s => s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase))
                        ?? temps.FirstOrDefault();
                hot = R(hs?.Value); core = R(c?.Value);
            }
            _snap = new(DateTime.UtcNow, new(cpu?.Name, cpuTemp), new(gpu?.Name, hot, core, hasHotspot));
        }
    }

    public object ListSensors()
    {
        lock (_lock)
            return _computer.Hardware.SelectMany(All).SelectMany(h => h.Sensors.Select(s => new
            {
                hardware = h.Name, hardwareType = h.HardwareType.ToString(),
                sensor = s.Name, sensorType = s.SensorType.ToString(), value = s.Value
            })).ToList();
    }

    public override Task StopAsync(CancellationToken ct)
    {
        var t = base.StopAsync(ct);
        lock (_lock) _computer.Close();
        return t;
    }
}
