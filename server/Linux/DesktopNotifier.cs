using System.Diagnostics;

/// <summary>Desktop notification through notify-send (libnotify). Warnings stay on screen until dismissed;
/// critical and no-reading alerts also repeat an alarm sound until then.</summary>
public sealed class LinuxDesktopNotifier(IWebHostEnvironment env, IHostApplicationLifetime life, ILogger<LinuxDesktopNotifier> log) : INotifier
{
    const string SoundDir = "/usr/share/sounds/freedesktop/stereo/";
    static readonly TimeSpan MaxAlarm = TimeSpan.FromMinutes(2);

    sealed class Shown { public Process? Process; public string? Id; }
    readonly Dictionary<string, Shown> _shown = []; // per sensor

    public string Name => "desktop";
    public bool IsEnabled(AlertOptions o) => o.Windows.Enabled;

    public Task SendAsync(Alert a, AlertOptions o, CancellationToken ct)
    {
        if (Desktop.Find("notify-send") is not { } notifySend)
            throw new InvalidOperationException("notify-send is missing; install libnotify");

        var args = new List<string>
        {
            "--app-name=PC Temps", "--icon=" + Path.Combine(env.WebRootPath, "icon-192.png"),
            "--hint=string:desktop-entry:pc-temps", "--print-id",
            "--urgency=" + (a.Urgent ? "critical" : "normal"),
            "--action=default=Open dashboard", "--action=open=Open dashboard", "--action=dismiss=Dismiss"
        };
        if (a.Urgent || a.Kind is AlertKind.Warn or AlertKind.Test) args.Add("--expire-time=0");

        Process p;
        var now = new Shown();
        lock (_shown)
        {
            // A newer alert for the same sensor replaces the older one instead of stacking.
            if (_shown.TryGetValue(a.SensorId, out var old))
            {
                if (old.Id != null) args.Add("--replace-id=" + old.Id);
                try { old.Process?.Kill(); } catch (InvalidOperationException) { /* already closed */ }
            }
            args.AddRange(["--", a.Title, a.Body]);
            p = Process.Start(new ProcessStartInfo(notifySend, args) { RedirectStandardOutput = true, UseShellExecute = false })!;
            now.Process = p;
            _shown[a.SensorId] = now;
        }
        _ = Task.Run(() => Follow(p, now, a.SensorId));
        _ = Task.Run(() => PlaySound(a, o, p));
        return Task.CompletedTask;
    }

    /// <summary>notify-send prints the notification id, then the clicked action, and exits once the notification closes.</summary>
    async Task Follow(Process p, Shown now, string sensor)
    {
        try
        {
            while (await p.StandardOutput.ReadLineAsync() is { } line)
            {
                if (uint.TryParse(line, out _)) lock (_shown) now.Id = line;
                else if (line is "default" or "open") Setup.OpenAsUser(Net.LocalUrl);
            }
            await p.WaitForExitAsync();
        }
        catch (Exception e) { log.LogWarning(e, "Notification failed"); }
        finally
        {
            lock (_shown) { if (_shown.GetValueOrDefault(sensor) == now) _shown.Remove(sensor); now.Process = null; }
            p.Dispose();
        }
    }

    async Task PlaySound(Alert a, AlertOptions o, Process notification)
    {
        if (a.Urgent && !o.Windows.Beep) return;
        var player = Desktop.Find("pw-play") ?? Desktop.Find("paplay");
        var file = SoundDir + (a.Urgent ? "alarm-clock-elapsed.oga" : a.Kind is AlertKind.Warn ? "dialog-warning.oga" : "message.oga");
        if (player is null || !File.Exists(file)) return;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(life.ApplicationStopping);
        limit.CancelAfter(MaxAlarm);
        try
        {
            do
            {
                using var sound = Desktop.Start(player, file)!;
                try
                {
                    if (a.Urgent) await Task.WhenAny(sound.WaitForExitAsync(limit.Token), notification.WaitForExitAsync(limit.Token));
                    else await sound.WaitForExitAsync(limit.Token);
                }
                finally { if (!sound.HasExited) sound.Kill(); }
                if (a.Urgent) await Task.Delay(400, limit.Token);
            } while (a.Urgent && !notification.HasExited);
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { /* dismissed, replaced or stopping */ }
        catch (Exception e) { log.LogWarning(e, "Alert sound failed"); }
    }
}
