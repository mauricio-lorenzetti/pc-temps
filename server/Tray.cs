using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Extensions.Options;

/// <summary>
/// Notification-area (tray) icon: hover for live temps, left-click to open the dashboard,
/// right-click for a menu with "Exit". The icon gets a red dot while an alert is active.
/// Runs its own STA message loop next to the web server.
/// </summary>
sealed class TrayService(SensorService sensors, AlertService alerts, IOptionsMonitor<AlertOptions> opts,
                         IHostApplicationLifetime life, IWebHostEnvironment env, ILogger<TrayService> log) : IHostedService
{
    const string LocalUrl = "http://localhost:8085/";
    SynchronizationContext? _ui;
    NotifyIcon? _icon;
    Icon? _normal, _alert;

    public Task StartAsync(CancellationToken ct)
    {
        if (!Environment.UserInteractive) return Task.CompletedTask;
        var t = new Thread(Run) { IsBackground = true, Name = "Tray" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        _ui?.Post(_ =>
        {
            if (_icon != null) { _icon.Visible = false; _icon.Dispose(); _icon = null; }
            Application.ExitThread();
        }, null);
        return Task.CompletedTask;
    }

    void Run()
    {
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            _ui = SynchronizationContext.Current;

            var png = Path.Combine(env.WebRootPath, "icon-192.png");
            var size = SystemInformation.SmallIconSize;
            _normal = MakeIcon(png, size, null);
            _alert = MakeIcon(png, size, Color.FromArgb(248, 113, 113));

            _owner = new NativeWindow();
            _owner.CreateHandle(new CreateParams());
            Native.FollowSystemTheme(_owner.Handle);

            _icon = new NotifyIcon { Icon = _normal, Text = "PC Temps", Visible = true };
            _icon.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left) OpenDashboard();
                else if (e.Button == MouseButtons.Right) ShowMenu();
            };

            var timer = new System.Windows.Forms.Timer { Interval = 2000 };
            timer.Tick += (_, _) => Refresh();
            timer.Start();
            Refresh();

            Application.Run();
        }
        catch (Exception e) { log.LogError(e, "Tray icon failed"); }
    }

    // ---- native Windows popup menu (same look as Explorer's tray menus, follows light/dark theme) ----
    NativeWindow? _owner;
    const int CmdOpen = 1, CmdCopy = 2, CmdTest = 3, CmdExit = 4, CmdTestAlarm = 5, CmdSettings = 6;

    void ShowMenu()
    {
        if (_owner == null) return;
        var menu = Native.CreatePopupMenu();
        try
        {
            Native.AppendMenu(menu, Native.MF_STRING, CmdOpen, "Open dashboard");
            Native.AppendMenu(menu, Native.MF_STRING, CmdCopy, "Copy phone link");
            Native.AppendMenu(menu, Native.MF_STRING, CmdTest, "Send test alert (PC + phone)");
            Native.AppendMenu(menu, Native.MF_STRING, CmdTestAlarm, "Test Windows alarm");
            Native.AppendMenu(menu, Native.MF_STRING, CmdSettings, "Open settings file");
            Native.AppendMenu(menu, Native.MF_SEPARATOR, 0, null);
            Native.AppendMenu(menu, Native.MF_STRING, CmdExit, "Exit PC Temps");
            Native.SetMenuDefaultItem(menu, CmdOpen, 0); // bold, like other tray menus

            Native.GetCursorPos(out var pt);
            Native.SetForegroundWindow(_owner.Handle); // so the menu closes when you click elsewhere
            var cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN,
                                              pt.X, pt.Y, _owner.Handle, IntPtr.Zero);
            Native.PostMessage(_owner.Handle, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdOpen: OpenDashboard(); break;
                case CmdCopy: CopyPhoneLink(); break;
                case CmdTest:
                    _ = Task.Run(async () =>
                    {
                        try { await alerts.SendTest(CancellationToken.None); }
                        catch (Exception e) { log.LogError(e, "Test alert from tray failed"); }
                    });
                    break;
                case CmdTestAlarm:
                    _ = Task.Run(async () =>
                    {
                        try { await alerts.SendTestWindowsAlarm(CancellationToken.None); }
                        catch (Exception e) { log.LogError(e, "Test alarm from tray failed"); }
                    });
                    break;
                case CmdSettings: Setup.OpenAsUser(Path.Combine(env.ContentRootPath, "appsettings.json")); break;
                case CmdExit: life.StopApplication(); break;
            }
        }
        finally { Native.DestroyMenu(menu); }
    }

    void Refresh()
    {
        if (_icon == null) return;
        var s = sensors.Snapshot;
        static string F(double? v) => v is double d ? $"{d:0}°C" : "—";
        var alerting = alerts.AnyActive;
        var text = $"PC Temps\nCPU {F(s.Cpu.Temp)} · GPU hotspot {F(s.Gpu.Hotspot)}" + (alerting ? "\n⚠ Alert active" : "");
        _icon.Text = text.Length > 127 ? text[..127] : text;
        _icon.Icon = alerting ? _alert : _normal;
    }

    /// <summary>The server runs as admin; going through Explorer opens the browser as the normal user instead.</summary>
    static void OpenDashboard() => Setup.OpenAsUser(LocalUrl);

    void CopyPhoneLink()
    {
        var url = Net.DashboardUrl(opts.CurrentValue);
        try
        {
            Clipboard.SetText(url);
            _icon?.ShowBalloonTip(3000, "PC Temps", $"Copied {url}", ToolTipIcon.None);
        }
        catch (Exception e) { log.LogWarning(e, "Clipboard copy failed"); }
    }

    static Icon MakeIcon(string png, Size size, Color? dot)
    {
        using var src = new Bitmap(png);
        using var bmp = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawImage(src, 0, 0, size.Width, size.Height);
            if (dot is Color c)
            {
                var d = size.Width * 0.5f;
                var r = new RectangleF(size.Width - d, size.Height - d, d, d);
                using var b = new SolidBrush(c);
                using var p = new Pen(Color.FromArgb(11, 15, 20), Math.Max(1f, size.Width / 16f));
                g.FillEllipse(b, r);
                g.DrawEllipse(p, r);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}

static class Native
{
    public const uint MF_STRING = 0x0, MF_SEPARATOR = 0x800;
    public const uint TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 0x2, TPM_BOTTOMALIGN = 0x20;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr CreatePopupMenu();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool DestroyMenu(IntPtr menu);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern bool AppendMenu(IntPtr menu, uint flags, nint id, string? text);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPos);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT pt);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    // Undocumented uxtheme exports (by ordinal) that let Win32 menus follow the system dark mode,
    // as Explorer's own tray menus do. Used by many apps (Notepad++, etc.). Missing = stays light.
    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#133")] static extern bool AllowDarkModeForWindow(IntPtr hwnd, bool allow);
    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#136")] static extern void FlushMenuThemes();

    public static void FollowSystemTheme(IntPtr hwnd)
    {
        try
        {
            SetPreferredAppMode(1); // AllowDark: dark when Windows is in dark mode, light otherwise
            AllowDarkModeForWindow(hwnd, true);
            FlushMenuThemes();
        }
        catch { /* older Windows: plain light menu */ }
    }
}
