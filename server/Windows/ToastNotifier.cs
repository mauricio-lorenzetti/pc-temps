using System.Security;
using Microsoft.Win32;
using Windows.UI.Notifications;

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
