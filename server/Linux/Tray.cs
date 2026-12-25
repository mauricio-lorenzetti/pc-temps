using Microsoft.Extensions.Options;
using Tmds.DBus.Protocol;

/// <summary>
/// Tray icon: hover for live temps, left-click to open the dashboard, right-click for the menu.
/// Uses the StatusNotifierItem and DBusMenu D-Bus interfaces, which KDE Plasma supports directly
/// (GNOME needs the AppIndicator extension). Without a tray, the server simply runs without an icon.
/// </summary>
sealed class TrayService(SensorService sensors, AlertService alerts, IOptionsMonitor<AlertOptions> opts,
                         IHostApplicationLifetime life, IWebHostEnvironment env, ILogger<TrayService> log) : BackgroundService
{
    const string Watcher = "org.kde.StatusNotifierWatcher";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (DBusAddress.Session is not { } address) return;
        try
        {
            using var bus = new DBusConnection(address);
            await bus.ConnectAsync();
            var icon = new TrayIcon(Path.Combine(env.ContentRootPath, "Linux", "icons"));
            var menu = new TrayMenu(
            [
                new("Open dashboard", OpenDashboard),
                new("Copy phone link", () => Background(CopyPhoneLink)),
                new("Send test alert (PC + phone)", () => Background(() => alerts.SendTest(CancellationToken.None))),
                new("Test alarm", () => Background(() => alerts.SendTestAlarm(CancellationToken.None))),
                new("Settings and phone alerts", () => Setup.OpenAsUser(Net.LocalUrl + "setup")),
                new(null, null),
                new("Exit PC Temps", life.StopApplication)
            ]);
            icon.Activated = OpenDashboard;
            Update(bus, icon);
            bus.AddMethodHandlers([icon, menu]);

            // Register now, and again whenever the panel restarts.
            using var watch = await bus.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Interface = "org.freedesktop.DBus",
                    Member = "NameOwnerChanged", Arg0 = Watcher
                },
                static (Message m, object? _) => { var r = m.GetBodyReader(); r.ReadString(); r.ReadString(); return r.ReadString(); },
                (Notification<string> n) => { if (n.HasValue && n.Value.Length > 0) Background(() => Register(bus)); },
                emitOnCapturedContext: false);
            await Register(bus);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(ct)) Update(bus, icon);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { log.LogError(e, "Tray icon failed"); }
    }

    async Task Register(DBusConnection bus)
    {
        try
        {
            MessageBuffer Call()
            {
                using var w = bus.GetMessageWriter();
                w.WriteMethodCallHeader(Watcher, "/StatusNotifierWatcher", Watcher, "RegisterStatusNotifierItem", "s", MessageFlags.None);
                w.WriteString(bus.UniqueName!);
                return w.CreateMessage();
            }
            await bus.CallMethodAsync(Call());
        }
        catch (DBusErrorReplyException e) { log.LogInformation("No tray available: {Message}", e.Message); }
    }

    void Update(DBusConnection bus, TrayIcon icon)
    {
        var s = sensors.Snapshot;
        static string F(double? v) => v is double d ? $"{d:0}°C" : "—";
        var alerting = alerts.AnyActive;
        var gpu = s.Gpu.Hotspot is null && s.Gpu.Core is not null ? $"GPU {F(s.Gpu.Core)}" : $"GPU hotspot {F(s.Gpu.Hotspot)}";
        var text = $"CPU {F(s.Cpu.Temp)} · {gpu}" + (alerting ? "\n⚠ Alert active" : "");
        if (icon.Text != text) { icon.Text = text; Signal(bus, "NewToolTip"); }
        if (icon.Alerting != alerting) { icon.Alerting = alerting; Signal(bus, "NewIcon"); }
    }

    static void Signal(DBusConnection bus, string name)
    {
        using var w = bus.GetMessageWriter();
        w.WriteSignalHeader(null, TrayIcon.ObjectPath, TrayIcon.Interface, name, null);
        bus.TrySendMessage(w.CreateMessage());
    }

    void Background(Func<Task> work) => _ = Task.Run(async () =>
    {
        try { await work(); }
        catch (Exception e) { log.LogError(e, "Tray action failed"); }
    });

    static void OpenDashboard() => Setup.OpenAsUser(Net.LocalUrl);

    async Task CopyPhoneLink()
    {
        var url = Net.DashboardUrl(opts.CurrentValue);
        string[]? cmd =
            Desktop.Find("wl-copy") is { } wl && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") != null ? [wl, url]
            : Desktop.Find("busctl") is { } b && (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("KDE")
                ? [b, "--user", "call", "org.kde.klipper", "/klipper", "org.kde.klipper.klipper", "setClipboardContents", "s", url]
            : null;
        var copied = false;
        if (cmd != null)
        {
            using var p = Desktop.Start(cmd[0], cmd[1..])!;
            await p.WaitForExitAsync();
            copied = p.ExitCode == 0;
        }
        if (Desktop.Find("notify-send") is { } n)
            Desktop.Start(n, "--app-name=PC Temps", "--icon=" + Path.Combine(env.WebRootPath, "icon-192.png"),
                "--", "PC Temps", copied ? $"Copied {url}" : $"Phone link: {url}")?.Dispose();
    }
}

/// <summary>Answers property requests, which both tray objects need.</summary>
abstract class DBusObject(string path, string iface) : IPathMethodHandler
{
    public string Path => path;
    public bool HandlesChildPaths => false;

    protected abstract Dictionary<string, VariantValue> Properties();
    protected abstract void Call(MethodContext c, string member);

    public ValueTask HandleMethodAsync(MethodContext c)
    {
        var member = c.Request.MemberAsString ?? "";
        if (c.IsPropertiesInterfaceRequest) HandleProperties(c, member);
        else if (c.Request.InterfaceAsString is { } i && i != iface) c.ReplyUnknownMethodError();
        else Call(c, member);
        return default;
    }

    void HandleProperties(MethodContext c, string member)
    {
        var r = c.Request.GetBodyReader();
        r.ReadString(); // interface
        if (member == "GetAll")
        {
            using var w = c.CreateReplyWriter("a{sv}");
            w.WriteDictionary(Properties());
            c.Reply(w.CreateMessage());
        }
        else if (member == "Get" && r.ReadString() is var name && Properties().TryGetValue(name, out var value))
        {
            using var w = c.CreateReplyWriter("v");
            w.WriteVariant(value);
            c.Reply(w.CreateMessage());
        }
        else c.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", "Unknown property");
    }

    protected static void ReplyEmpty(MethodContext c)
    {
        if (c.NoReplyExpected) return;
        using var w = c.CreateReplyWriter(null!);
        c.Reply(w.CreateMessage());
    }
}

sealed class TrayIcon(string iconDir) : DBusObject(ObjectPath, Interface)
{
    public const string ObjectPath = "/StatusNotifierItem", Interface = "org.kde.StatusNotifierItem";

    public volatile string Text = "";
    public volatile bool Alerting;
    public Action? Activated;

    protected override Dictionary<string, VariantValue> Properties() => new()
    {
        ["Category"] = "Hardware",
        ["Id"] = "pc-temps",
        ["Title"] = "PC Temps",
        ["Status"] = "Active",
        ["WindowId"] = 0,
        ["IconThemePath"] = iconDir,
        ["IconName"] = Alerting ? "pc-temps-alert" : "pc-temps",
        ["ItemIsMenu"] = false,
        ["Menu"] = new ObjectPath(TrayMenu.ObjectPath),
        // icon name, icon pixmaps (none), title, text
        ["ToolTip"] = VariantValue.Struct("pc-temps", new Array<Struct<int, int, Array<byte>>>().AsVariantValue(), "PC Temps", Text)
    };

    protected override void Call(MethodContext c, string member)
    {
        switch (member)
        {
            case "Activate": Activated?.Invoke(); ReplyEmpty(c); break;
            case "SecondaryActivate" or "ContextMenu" or "Scroll": ReplyEmpty(c); break;
            default: c.ReplyUnknownMethodError(); break;
        }
    }
}

/// <param name="Label">null = separator.</param>
sealed record TrayMenuItem(string? Label, Action? Click);

/// <summary>A fixed one-level menu (com.canonical.dbusmenu). Item ids are the position + 1; 0 is the root.</summary>
sealed class TrayMenu(TrayMenuItem[] items) : DBusObject(ObjectPath, "com.canonical.dbusmenu")
{
    public const string ObjectPath = "/MenuBar";

    protected override Dictionary<string, VariantValue> Properties() => new()
    {
        ["Version"] = 3u, ["Status"] = "normal", ["TextDirection"] = "ltr", ["IconThemePath"] = VariantValue.Array(Array.Empty<string>())
    };

    Dictionary<string, VariantValue> ItemProperties(int id) =>
        id == 0 ? new() { ["children-display"] = "submenu" }
        : items[id - 1].Label is { } label ? new() { ["label"] = label, ["enabled"] = true, ["visible"] = true }
        : new() { ["type"] = "separator", ["visible"] = true };

    bool Exists(int id) => id >= 0 && id <= items.Length;

    void Click(int id, string type)
    {
        if (type == "clicked" && id > 0 && Exists(id)) items[id - 1].Click?.Invoke();
    }

    protected override void Call(MethodContext c, string member)
    {
        var r = c.Request.GetBodyReader();
        switch (member)
        {
            case "GetLayout":
            {
                var parent = r.ReadInt32();
                var depth = r.ReadInt32();
                if (!Exists(parent)) { c.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "Unknown menu item"); return; }
                using var w = c.CreateReplyWriter("u(ia{sv}av)");
                w.WriteUInt32(1); // revision: the menu never changes
                w.WriteStructureStart();
                w.WriteInt32(parent);
                w.WriteDictionary(ItemProperties(parent));
                var children = w.WriteArrayStart(DBusType.Variant);
                if (parent == 0 && depth != 0)
                    for (var id = 1; id <= items.Length; id++)
                        w.WriteVariant(VariantValue.Struct(id, new Dict<string, VariantValue>(ItemProperties(id)).AsVariantValue(),
                                                           VariantValue.ArrayOfVariant(Array.Empty<VariantValue>())));
                w.WriteArrayEnd(children);
                c.Reply(w.CreateMessage());
                break;
            }
            case "GetGroupProperties":
            {
                var ids = r.ReadArrayOfInt32();
                using var w = c.CreateReplyWriter("a(ia{sv})");
                var list = w.WriteArrayStart(DBusType.Struct);
                foreach (var id in ids.Length == 0 ? Enumerable.Range(0, items.Length + 1) : ids.Where(Exists))
                {
                    w.WriteStructureStart();
                    w.WriteInt32(id);
                    w.WriteDictionary(ItemProperties(id));
                }
                w.WriteArrayEnd(list);
                c.Reply(w.CreateMessage());
                break;
            }
            case "GetProperty":
            {
                var id = r.ReadInt32();
                if (!Exists(id) || !ItemProperties(id).TryGetValue(r.ReadString(), out var value))
                { c.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "Unknown menu item or property"); return; }
                using var w = c.CreateReplyWriter("v");
                w.WriteVariant(value);
                c.Reply(w.CreateMessage());
                break;
            }
            case "Event":
            {
                var id = r.ReadInt32();
                var type = r.ReadString();
                ReplyEmpty(c);
                Click(id, type);
                break;
            }
            case "EventGroup":
            {
                var events = new List<(int, string)>();
                var end = r.ReadArrayStart(DBusType.Struct);
                while (r.HasNext(end))
                {
                    r.AlignStruct();
                    events.Add((r.ReadInt32(), r.ReadString()));
                    r.ReadVariantValue(); r.ReadUInt32(); // data, timestamp
                }
                using (var w = c.CreateReplyWriter("ai"))
                {
                    w.WriteArray(Array.Empty<int>()); // ids not found
                    c.Reply(w.CreateMessage());
                }
                foreach (var (id, type) in events) Click(id, type);
                break;
            }
            case "AboutToShow":
            {
                using var w = c.CreateReplyWriter("b");
                w.WriteBool(false); // nothing to refresh
                c.Reply(w.CreateMessage());
                break;
            }
            case "AboutToShowGroup":
            {
                using var w = c.CreateReplyWriter("aiai");
                w.WriteArray(Array.Empty<int>());
                w.WriteArray(Array.Empty<int>());
                c.Reply(w.CreateMessage());
                break;
            }
            default: c.ReplyUnknownMethodError(); break;
        }
    }
}
