using System.Net;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using QRCoder;

sealed record LimitInput(double Warn, double Crit, double Max);
sealed record LimitsInput(LimitInput Cpu, LimitInput Gpu);
/// <param name="Token">null = keep the saved one, "" = remove it.</param>
sealed record PhoneInput(bool Enabled, string Server, string? Token);

/// <summary>
/// The settings screen. The dashboard has no password, so everything here answers only to a browser on this PC.
/// The one exception is /pair/{code}: a random link, valid for a few minutes, that the QR code hands to the phone.
/// </summary>
static partial class SettingsApi
{
    static readonly SemaphoreSlim FileLock = new(1, 1);
    static readonly TimeSpan PairLifetime = TimeSpan.FromMinutes(10);
    static (string Code, DateTime Expires)? _pair;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")] private static partial Regex TopicPattern();

    public static string NewTopic() => "pctemps-" + RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyz23456789", 20);

    /// <summary>Loopback connection, addressed as localhost (blocks DNS rebinding), and for changes sent by
    /// our own page (blocks other websites open in this PC's browser).</summary>
    public static bool IsThisPc(HttpContext c)
    {
        if (c.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)) return false;
        if (c.Request.Host.Host is not ("localhost" or "127.0.0.1")) return false;
        return HttpMethods.IsGet(c.Request.Method) || c.Request.Headers.Origin == $"http://{c.Request.Host}";
    }

    public static void Map(WebApplication app)
    {
        IResult Page(HttpContext c)
        {
            c.Response.Headers.CacheControl = "no-cache";
            c.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
            return Results.File(Path.Combine(app.Environment.WebRootPath, "setup.html"), "text/html; charset=utf-8");
        }
        app.MapGet("/setup", Page);
        app.MapGet("/welcome", Page);

        var api = app.MapGroup("/api/settings").AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            if (!IsThisPc(ctx.HttpContext)) return Fail("Settings can only be changed on the PC itself.", 403);
            try { return await next(ctx); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            { return Fail("Couldn't save appsettings.json: " + e.Message, 500); }
        });

        api.MapGet("", (IOptionsMonitor<AlertOptions> opts, SensorService s) => Results.Json(Current(opts.CurrentValue, s)));

        api.MapPost("/limits", async (LimitsInput input, IOptionsMonitor<AlertOptions> opts, SensorService s) =>
        {
            if (Check("CPU", input.Cpu) is { } e1) return Fail(e1);
            if (Check("GPU", input.Gpu) is { } e2) return Fail(e2);
            await Save(app, alerts =>
            {
                Write(Child(alerts, "Cpu"), input.Cpu);
                Write(Child(alerts, "Gpu"), input.Gpu);
            });
            return Results.Json(Current(opts.CurrentValue, s));
        });

        api.MapPost("/phone", async (PhoneInput input, IOptionsMonitor<AlertOptions> opts, SensorService s) =>
        {
            var server = (input.Server ?? "").Trim().TrimEnd('/');
            if (!Uri.TryCreate(server, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.PathAndQuery != "/")
                return Fail("The ntfy server should look like https://ntfy.sh");
            var serverChanged = !string.Equals(server, opts.CurrentValue.Ntfy.Server.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
            await Save(app, alerts =>
            {
                var ntfy = Child(alerts, "Ntfy");
                ntfy["Enabled"] = input.Enabled;
                ntfy["Server"] = server;
                // Never send a saved token to a different server.
                if (input.Token != null || serverChanged) ntfy["Token"] = input.Token?.Trim() ?? "";
                if (!TopicPattern().IsMatch(opts.CurrentValue.Ntfy.Topic)) ntfy["Topic"] = NewTopic();
            });
            _pair = null;
            return Results.Json(Current(opts.CurrentValue, s));
        });

        api.MapPost("/topic", async (IOptionsMonitor<AlertOptions> opts, SensorService s) =>
        {
            await Save(app, alerts => Child(alerts, "Ntfy")["Topic"] = NewTopic());
            _pair = null;
            return Results.Json(Current(opts.CurrentValue, s));
        });

        api.MapPost("/pair", () =>
        {
            var code = RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyz23456789", 24);
            _pair = (code, DateTime.UtcNow + PairLifetime);
            var url = Net.LanUrl() + "pair/" + code;
            using var data = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
            using var qr = new SvgQRCode(data);
            var svg = qr.GetGraphic(6, "#0b0f14", "#ffffff", true, SvgQRCode.SizingMode.ViewBoxAttribute);
            return Results.Json(new { url, svg, seconds = (int)PairLifetime.TotalSeconds });
        });

        api.MapPost("/test-phone", async (AlertService alerts, CancellationToken ct) =>
            await alerts.SendTestPhone(ct) is { } error ? Fail(error, 502) : Results.Json(new { ok = true }));

        app.MapGet("/pair/{code}", (string code, HttpContext c, IOptionsMonitor<AlertOptions> opts) =>
        {
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers["Referrer-Policy"] = "no-referrer";
            c.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
            var ok = _pair is { } p && p.Expires > DateTime.UtcNow
                     && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(p.Code), System.Text.Encoding.UTF8.GetBytes(code));
            var html = File.ReadAllText(Path.Combine(app.Environment.ContentRootPath, "pair.html"));
            var n = opts.CurrentValue.Ntfy;
            var uri = new Uri(n.Server);
            var link = $"ntfy://{uri.Authority}/{n.Topic}" + (uri.Scheme == "http" ? "?secure=false" : "");
            html = html.Replace("{{state}}", ok ? "ready" : "expired")
                       .Replace("{{topic}}", ok ? HtmlEncoder.Default.Encode(n.Topic) : "")
                       .Replace("{{server}}", ok ? HtmlEncoder.Default.Encode(n.Server) : "")
                       .Replace("{{custom}}", ok && uri.Host != "ntfy.sh" ? "custom" : "")
                       .Replace("{{link}}", ok ? HtmlEncoder.Default.Encode(link) : "");
            return Results.Content(html, "text/html; charset=utf-8", statusCode: ok ? 200 : 410);
        });
    }

    static IResult Fail(string error, int status = 400) => Results.Json(new { error }, statusCode: status);

    static object Current(AlertOptions o, SensorService s)
    {
        static object L(LimitOptions l) => new { warn = l.Warn, crit = l.Crit, max = l.Max };
        var snap = s.Snapshot;
        return new
        {
            cpu = new { name = snap.Cpu.Name, detectedMax = s.CpuMax, limits = L(o.Cpu) },
            gpu = new { name = snap.Gpu.Name, hasHotspot = snap.Gpu.HasHotspot, limits = L(o.Gpu) },
            // The access token itself never leaves the settings file.
            phone = new { enabled = o.Ntfy.Enabled, server = o.Ntfy.Server, topic = o.Ntfy.Topic, hasToken = !string.IsNullOrEmpty(o.Ntfy.Token) }
        };
    }

    static string? Check(string name, LimitInput? l)
    {
        if (l is null) return $"{name} limits are missing.";
        if (l.Warn < 40 || l.Max > 125) return $"{name} limits must be between 40 and 125 °C.";
        if (l.Warn >= l.Crit) return $"{name}: the warning must be lower than the critical limit.";
        if (l.Crit > l.Max) return $"{name}: the critical limit can't be above the hardware maximum.";
        return null;
    }

    static JsonObject Child(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject o) return o;
        o = new JsonObject();
        parent[name] = o;
        return o;
    }

    static void Write(JsonObject target, LimitInput l) { target["Warn"] = l.Warn; target["Crit"] = l.Crit; target["Max"] = l.Max; }

    /// <summary>Edits only the Alerts section, keeps everything else, and replaces the file in one step.</summary>
    static async Task Save(WebApplication app, Action<JsonObject> edit)
    {
        await FileLock.WaitAsync();
        try
        {
            var path = Path.Combine(app.Environment.ContentRootPath, "appsettings.json");
            var opt = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var root = File.Exists(path) ? JsonNode.Parse(await File.ReadAllTextAsync(path), null, opt) as JsonObject ?? new() : new JsonObject();
            edit(Child(root, "Alerts"));
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, root.ToJsonString(new() { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
            ((IConfigurationRoot)app.Configuration).Reload(); // apply now instead of waiting for the file watcher
        }
        finally { FileLock.Release(); }
    }
}
