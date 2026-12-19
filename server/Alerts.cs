using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using Windows.UI.Notifications;

// ---------------------------------------------------------------------------
// Options (section "Alerts" in appsettings.json, reloaded live on change)
// ---------------------------------------------------------------------------
public sealed class LimitOptions
{
    public double Warn { get; set; }
    public double Crit { get; set; }
    /// <summary>Hardware limit, only used in message text.</summary>
    public double Max { get; set; }
}

public sealed class WindowsAlertOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Extra beeps for critical alerts, audible even if Do Not Disturb hides the toast.</summary>
    public bool Beep { get; set; } = true;
}

public sealed class NtfyOptions
{
    public bool Enabled { get; set; }
    public string Server { get; set; } = "https://ntfy.sh";
    public string Topic { get; set; } = "";
    /// <summary>Optional access token for a protected/self-hosted topic.</summary>
    public string? Token { get; set; }
}

public sealed class AlertOptions
{
    public bool Enabled { get; set; } = true;
    public LimitOptions Cpu { get; set; } = new() { Warn = 90, Crit = 95, Max = 100 };
    public LimitOptions Gpu { get; set; } = new() { Warn = 105, Crit = 109, Max = 110 };
    /// <summary>A level must hold this long before alerting (hotspot readings spike).</summary>
    public int SustainSeconds { get; set; } = 5;
    /// <summary>Every step back down (back to normal, critical → warning, readings restored)
    /// must hold this long, so a single misread doesn't end an alert early.</summary>
    public int ConfirmSeconds { get; set; } = 3;
    /// <summary>Must drop this far below the warning level before "back to normal".</summary>
    public double Hysteresis { get; set; } = 5;
    /// <summary>Reminder interval while still hot / still no reading.</summary>
    public int RepeatMinutes { get; set; } = 10;
    /// <summary>Alert when a sensor returns null or 0 °C for this long.</summary>
    public int NoReadingSeconds { get; set; } = 15;
    /// <summary>Some GPUs have no hotspot sensor at all. By default those don't raise "no reading";
    /// set to true to be alerted even then.</summary>
    public bool RequireHotspot { get; set; }
    /// <summary>Link opened from the phone notification. Empty = http://&lt;first LAN IP&gt;:8085/</summary>
    public string? DashboardUrl { get; set; }
    public WindowsAlertOptions Windows { get; set; } = new();
    public NtfyOptions Ntfy { get; set; } = new();
}

// ---------------------------------------------------------------------------
// Alert model
// ---------------------------------------------------------------------------
public enum AlertKind { Warn, Crit, NoReading, Resolved, ReadingRestored, Test, TestAlarm }

public sealed record Alert(string SensorId, string Label, AlertKind Kind, double? Value, LimitOptions? Limits,
                           double? Peak = null, TimeSpan? Duration = null, bool Repeat = false)
{
    public DateTime Time { get; init; } = DateTime.UtcNow;

    public bool Urgent => Kind is AlertKind.Crit or AlertKind.NoReading or AlertKind.TestAlarm;

    public string Title => Kind switch
    {
        AlertKind.Crit => $"🔥 {Label} {(Repeat ? "still " : "")}critical: {Value:0.0}°C",
        AlertKind.Warn => $"⚠️ {Label} {(Repeat ? "still " : "")}hot: {Value:0.0}°C",
        AlertKind.NoReading => $"❓ {(Repeat ? "Still no" : "No")} {Label} temperature reading",
        AlertKind.Resolved => $"✅ {Label} back to normal: {Value:0.0}°C",
        AlertKind.ReadingRestored => $"✅ {Label} readings are back",
        AlertKind.TestAlarm => "🔥 Test alarm from PC Temps",
        _ => "🔔 Test alert from PC Temps"
    };

    public string Body => Kind switch
    {
        AlertKind.Crit => $"Above the {Limits!.Crit:0}°C critical level. The hard limit is {Limits.Max:0}°C — check fans, airflow and dust.",
        AlertKind.Warn => $"Above the {Limits!.Warn:0}°C warning level (critical at {Limits.Crit:0}°C, hard limit {Limits.Max:0}°C).",
        AlertKind.NoReading => $"The sensor has returned no value or 0°C. Monitoring may be broken — is the server still running as admin?",
        AlertKind.Resolved => $"Peak was {Peak:0.0}°C over {Fmt(Duration)}.",
        AlertKind.ReadingRestored => $"Currently {Value:0.0}°C.",
        AlertKind.TestAlarm => "This is how a critical alert looks and sounds. Click Dismiss to stop the sound.",
        _ => "If you can see this, alerts are reaching you."
    };

    static string Fmt(TimeSpan? d) => d is not { } t ? "?" :
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" :
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : $"{t.Seconds}s";
}

// ---------------------------------------------------------------------------
// Alert engine
// ---------------------------------------------------------------------------
sealed class AlertService : BackgroundService
{
    enum Level { Normal, Warn, Crit, NoReading }

    sealed class Tracker(string id, string label)
    {
        public readonly string Id = id, Label = label;
        public Level State;
        public DateTime? WarnSince, CritSince, NoReadSince, ValidSince, BelowWarnSince, BelowCritSince;
        public DateTime LastSent, EpisodeStart;
        public double Peak;
    }

    readonly SensorService _sensors;
    readonly IOptionsMonitor<AlertOptions> _opts;
    readonly IEnumerable<INotifier> _notifiers;
    readonly ILogger<AlertService> _log;
    readonly Tracker _cpu = new("cpu", "CPU"), _gpu = new("gpu", "GPU hotspot");
    readonly Channel<Alert> _queue = Channel.CreateUnbounded<Alert>();
    readonly LinkedList<Alert> _recent = new();
    DateTime _lastTest = DateTime.MinValue;

    public AlertService(SensorService sensors, IOptionsMonitor<AlertOptions> opts, IEnumerable<INotifier> notifiers, ILogger<AlertService> log)
    { _sensors = sensors; _opts = opts; _notifiers = notifiers; _log = log; }

    /// <summary>Current alert level per sensor ("warn", "crit", "noreading") or null.</summary>
    public object Active => new { cpu = Name(_cpu.State), gpu = Name(_gpu.State) };
    static string? Name(Level l) => l switch { Level.Warn => "warn", Level.Crit => "crit", Level.NoReading => "noreading", _ => null };

    public IReadOnlyList<Alert> Recent { get { lock (_recent) return _recent.ToList(); } }

    public bool AnyActive => _cpu.State != Level.Normal || _gpu.State != Level.Normal;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var dispatcher = Task.Run(() => DispatchLoop(ct), ct);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        await Task.Delay(TimeSpan.FromSeconds(2), ct); // let the sensor service take its first reading
        do
        {
            try
            {
                var o = _opts.CurrentValue;
                if (!o.Enabled) continue;
                var s = _sensors.Snapshot;
                var now = DateTime.UtcNow;
                foreach (var a in Evaluate(_cpu, s.Cpu.Temp, o.Cpu, o, now)) Enqueue(a);
                var noHotspotSensor = s.Gpu is { Hotspot: null, HasHotspot: false, Core: not null } && !o.RequireHotspot;
                if (!noHotspotSensor)
                    foreach (var a in Evaluate(_gpu, s.Gpu.Hotspot, o.Gpu, o, now)) Enqueue(a);
            }
            catch (Exception e) { _log.LogError(e, "Alert evaluation failed"); }
        } while (await timer.WaitForNextTickAsync(ct));
        await dispatcher;
    }

    static IEnumerable<Alert> Evaluate(Tracker t, double? v, LimitOptions lim, AlertOptions o, DateTime now)
    {
        var sustain = TimeSpan.FromSeconds(o.SustainSeconds);
        var repeat = TimeSpan.FromMinutes(Math.Max(1, o.RepeatMinutes));
        var confirm = TimeSpan.FromSeconds(o.ConfirmSeconds);

        // ---- no reading (null or 0 °C) ----
        if (v is null || v <= 0)
        {
            t.WarnSince = t.CritSince = t.ValidSince = t.BelowWarnSince = t.BelowCritSince = null;
            t.NoReadSince ??= now;
            if (now - t.NoReadSince >= TimeSpan.FromSeconds(o.NoReadingSeconds))
            {
                if (t.State != Level.NoReading) { t.State = Level.NoReading; t.LastSent = now; yield return new(t.Id, t.Label, AlertKind.NoReading, null, lim); }
                else if (now - t.LastSent >= repeat) { t.LastSent = now; yield return new(t.Id, t.Label, AlertKind.NoReading, null, lim, Repeat: true); }
            }
            yield break;
        }
        t.NoReadSince = null;
        t.ValidSince ??= now;
        var x = v.Value;
        if (t.State == Level.NoReading)
        {
            if (now - t.ValidSince < confirm) yield break; // wait for steady readings
            t.State = Level.Normal;
            yield return new(t.Id, t.Label, AlertKind.ReadingRestored, x, lim);
        }

        // ---- temperature levels ----
        t.WarnSince = x >= lim.Warn ? t.WarnSince ?? now : null;
        t.CritSince = x >= lim.Crit ? t.CritSince ?? now : null;
        t.BelowWarnSince = x < lim.Warn - o.Hysteresis ? t.BelowWarnSince ?? now : null;
        t.BelowCritSince = x < lim.Crit - o.Hysteresis ? t.BelowCritSince ?? now : null;
        if (t.State is Level.Warn or Level.Crit) t.Peak = Math.Max(t.Peak, x);

        if (t.CritSince is { } cs && now - cs >= sustain && t.State != Level.Crit)
        {
            if (t.State == Level.Normal) { t.EpisodeStart = cs; t.Peak = x; }
            t.State = Level.Crit; t.LastSent = now;
            yield return new(t.Id, t.Label, AlertKind.Crit, x, lim);
        }
        else if (t.WarnSince is { } ws && now - ws >= sustain && t.State == Level.Normal)
        {
            t.EpisodeStart = ws; t.Peak = x;
            t.State = Level.Warn; t.LastSent = now;
            yield return new(t.Id, t.Label, AlertKind.Warn, x, lim);
        }
        else if (t.State is Level.Warn or Level.Crit)
        {
            if (t.BelowWarnSince is { } bw && now - bw >= confirm)
            {
                t.State = Level.Normal;
                yield return new(t.Id, t.Label, AlertKind.Resolved, x, lim, t.Peak, now - t.EpisodeStart);
            }
            else if (t.State == Level.Crit && t.BelowCritSince is { } bc && now - bc >= confirm)
                t.State = Level.Warn; // calmed down a bit; stay in the episode silently
            else if (now - t.LastSent >= repeat)
            {
                t.LastSent = now;
                yield return new(t.Id, t.Label, t.State == Level.Crit ? AlertKind.Crit : AlertKind.Warn, x, lim, Repeat: true);
            }
        }
    }

    void Enqueue(Alert a)
    {
        _log.LogWarning("ALERT {Title} — {Body}", a.Title, a.Body);
        lock (_recent) { _recent.AddFirst(a); while (_recent.Count > 30) _recent.RemoveLast(); }
        _queue.Writer.TryWrite(a);
    }

    async Task DispatchLoop(CancellationToken ct)
    {
        try
        {
            await foreach (var a in _queue.Reader.ReadAllAsync(ct))
                await SendAll(a, ct);
        }
        catch (OperationCanceledException) { }
    }

    async Task<Dictionary<string, string>> SendAll(Alert a, CancellationToken ct)
    {
        var o = _opts.CurrentValue;
        var results = new Dictionary<string, string>();
        foreach (var n in _notifiers)
        {
            if (!n.IsEnabled(o)) { results[n.Name] = "disabled"; continue; }
            try { await n.SendAsync(a, o, ct); results[n.Name] = "sent"; }
            catch (Exception e) { results[n.Name] = "error: " + e.Message; _log.LogError(e, "{Notifier} failed", n.Name); }
        }
        return results;
    }

    /// <summary>Sends a test to the phone only. Returns an error message, or null when ntfy accepted it.</summary>
    public async Task<string?> SendTestPhone(CancellationToken ct)
    {
        var o = _opts.CurrentValue;
        var n = _notifiers.First(x => x.Name == "ntfy");
        if (!n.IsEnabled(o)) return "Turn on phone alerts first.";
        if (DateTime.UtcNow - _lastTest < TimeSpan.FromSeconds(3)) return "Wait a few seconds between tests.";
        _lastTest = DateTime.UtcNow;
        try { await n.SendAsync(new Alert("test", "Test", AlertKind.Test, null, null), o, ct); return null; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _log.LogWarning(e, "Phone test failed");
            return $"The test couldn't be sent through {o.Ntfy.Server}: {e.Message}";
        }
    }

    /// <summary>Fires a critical-style alarm (looping sound + beeps) on this PC only, no phone push.</summary>
    public async Task SendTestWindowsAlarm(CancellationToken ct)
    {
        var a = new Alert("test", "Test", AlertKind.TestAlarm, null, null);
        lock (_recent) { _recent.AddFirst(a); while (_recent.Count > 30) _recent.RemoveLast(); }
        var n = _notifiers.First(x => x.Name == "windows");
        await n.SendAsync(a, _opts.CurrentValue, ct);
    }

    /// <summary>Sends a test alert through every channel and reports the result of each.</summary>
    public async Task<object> SendTest(CancellationToken ct)
    {
        if (DateTime.UtcNow - _lastTest < TimeSpan.FromSeconds(10)) return new { error = "Wait a few seconds between tests." };
        _lastTest = DateTime.UtcNow;
        var a = new Alert("test", "Test", AlertKind.Test, null, null);
        lock (_recent) { _recent.AddFirst(a); while (_recent.Count > 30) _recent.RemoveLast(); }
        return await SendAll(a, ct);
    }
}

// ---------------------------------------------------------------------------
// Channels
// ---------------------------------------------------------------------------
public interface INotifier
{
    string Name { get; }
    bool IsEnabled(AlertOptions o);
    Task SendAsync(Alert a, AlertOptions o, CancellationToken ct);
}

/// <summary>Windows toast. Warnings use the "reminder" scenario and critical/no-reading the "alarm"
/// scenario, so they stay on screen until dismissed instead of sliding away after a few seconds.</summary>
public sealed class WindowsToastNotifier : INotifier
{
    const string Aumid = "PCTemps.Monitor";
    readonly string _iconPath;
    bool _registered;

    public WindowsToastNotifier(IWebHostEnvironment env) => _iconPath = Path.Combine(env.WebRootPath, "icon-192.png");

    public string Name => "windows";
    public bool IsEnabled(AlertOptions o) => o.Windows.Enabled;

    void Register()
    {
        if (_registered) return;
        // Registering an AppUserModelID lets an unpackaged app show toasts under its own name and icon.
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{Aumid}");
        key.SetValue("DisplayName", "PC Temps");
        key.SetValue("IconUri", _iconPath);
        key.SetValue("IconBackgroundColor", "FF0B0F14");
        _registered = true;
    }

    public Task SendAsync(Alert a, AlertOptions o, CancellationToken ct)
    {
        Register();
        string X(string s) => SecurityElement.Escape(s) ?? "";
        var scenario = a.Urgent ? "alarm" : a.Kind is AlertKind.Warn or AlertKind.Test ? "reminder" : null;
        var audio = a.Kind switch
        {
            AlertKind.Crit or AlertKind.TestAlarm => "<audio src=\"ms-winsoundevent:Notification.Looping.Alarm\" loop=\"true\"/>",
            AlertKind.NoReading => "<audio src=\"ms-winsoundevent:Notification.Looping.Alarm2\" loop=\"true\"/>",
            AlertKind.Warn or AlertKind.Test => "<audio src=\"ms-winsoundevent:Notification.Reminder\"/>",
            _ => "<audio src=\"ms-winsoundevent:Notification.Default\"/>"
        };
        var local = Net.LocalUrl;
        var xml =
            $"<toast{(scenario is null ? "" : $" scenario=\"{scenario}\"")} launch=\"{local}\" activationType=\"protocol\">" +
              "<visual><binding template=\"ToastGeneric\">" +
                $"<text>{X(a.Title)}</text><text>{X(a.Body)}</text>" +
                $"<image placement=\"appLogoOverride\" src=\"{X(new Uri(_iconPath).AbsoluteUri)}\"/>" +
              "</binding></visual>" + audio +
              "<actions>" +
                $"<action content=\"Open dashboard\" activationType=\"protocol\" arguments=\"{local}\"/>" +
                "<action content=\"Dismiss\" activationType=\"system\" arguments=\"dismiss\"/>" +
              "</actions>" +
            "</toast>";
        var doc = new Windows.Data.Xml.Dom.XmlDocument();
        doc.LoadXml(xml);
        // Same tag per sensor: a newer alert replaces the older one instead of stacking.
        var toast = new ToastNotification(doc) { Tag = a.SensorId, Group = "pctemps" };
        ToastNotificationManager.CreateToastNotifier(Aumid).Show(toast);

        if (a.Kind is AlertKind.Crit or AlertKind.TestAlarm && o.Windows.Beep)
            _ = Task.Run(() => { for (var i = 0; i < 3; i++) { Console.Beep(1400, 250); Thread.Sleep(120); } });
        return Task.CompletedTask;
    }
}

/// <summary>Phone push through ntfy (https://ntfy.sh). Subscribe to the topic in the ntfy app.</summary>
public sealed class NtfyNotifier : INotifier
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public string Name => "ntfy";
    public bool IsEnabled(AlertOptions o) => o.Ntfy.Enabled && !string.IsNullOrWhiteSpace(o.Ntfy.Topic);

    public async Task SendAsync(Alert a, AlertOptions o, CancellationToken ct)
    {
        var (priority, tags) = a.Kind switch
        {
            AlertKind.Crit => (5, new[] { "fire" }),
            AlertKind.NoReading => (5, new[] { "question" }),
            AlertKind.Warn => (4, new[] { "warning" }),
            AlertKind.Test => (3, new[] { "bell" }),
            _ => (3, new[] { "white_check_mark" })
        };
        // The emoji in Title is for Windows; ntfy shows the tags as emoji instead.
        var title = a.Title[(a.Title.IndexOf(' ') + 1)..];
        using var req = new HttpRequestMessage(HttpMethod.Post, o.Ntfy.Server.TrimEnd('/'))
        {
            Content = JsonContent.Create(new
            {
                topic = o.Ntfy.Topic.Trim(),
                title,
                message = a.Body,
                priority,
                tags,
                click = Net.DashboardUrl(o)
            })
        };
        if (!string.IsNullOrWhiteSpace(o.Ntfy.Token))
            req.Headers.Authorization = new("Bearer", o.Ntfy.Token);
        using var res = await Http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
    }
}

static class Net
{
    public static int Port { get; set; } = 8085;
    public static string LocalUrl => $"http://localhost:{Port}/";

    /// <summary>The dashboard link for other devices: the configured one, or this PC's network address.</summary>
    public static string DashboardUrl(AlertOptions o) =>
        string.IsNullOrWhiteSpace(o.DashboardUrl) ? LanUrl() : o.DashboardUrl;

    /// <summary>This PC's address on the local network. Adapters with a gateway come first, so the real
    /// network wins over virtual ones (Hyper-V, VirtualBox, WSL).</summary>
    public static string LanUrl()
    {
        var ip = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => n.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)))
            .SelectMany(p => p.UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."));
        return $"http://{ip?.ToString() ?? "localhost"}:{Port}/";
    }
}
