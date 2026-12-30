<p align="center"><img src="server/wwwroot/icon-192.png" width="96" alt="PC Temps icon"></p>

<h1 align="center">PC Temps</h1>

Live CPU and GPU hotspot temperatures in a web page for your phone or any device on your local network, with RAM and VRAM use, and desktop and phone alerts. Windows 10/11 (64-bit) and [Linux](#linux).

<p align="center">
  <img src="docs/classic.png" width="49%" alt="Classic view: large CPU and GPU hotspot temperatures with history and minimum, average and maximum, and bars for RAM and VRAM">
  <img src="docs/gauge.png" width="49%" alt="Gauge view: a dial for CPU with RAM use below it, and one for GPU hotspot with VRAM use">
</p>
<p align="center"><img src="docs/phone.png" width="260" alt="Gauge view on a phone, with the cards stacked"></p>

## What it shows

- **CPU and GPU hotspot temperature**, with the last two minutes and the minimum, average and maximum. The server keeps those from the moment it starts, so every device shows the same ones. **Reset** starts them over for all devices.
- **RAM** as one bar split into used and free, plus committed memory on Windows. On Linux it also shows cached files (freed when programs need the space), swap and paging. The white line marks the highest use.
- **RAM by app**: open the list in the CPU card. Processes of the same app are added together. App names are shown only on the PC itself unless you set `ShowProcessesOnNetwork` to `true` in `appsettings.json`, because the page has no password.
- **VRAM**, plus the system RAM the GPU borrows (shared). On Linux this needs an AMD card.

## Download

Both are on this repository's [Releases](https://github.com/mauricio-lorenzetti/pc-temps/releases) page. .NET and all libraries are included.

| System | Latest | File |
|---|---|---|
| Windows 10/11, 64-bit | [1.1.1](https://github.com/mauricio-lorenzetti/pc-temps/releases/tag/v1.1.1) | `PCTemps-1.1.1-win-x64.zip` |
| Linux, 64-bit Intel/AMD | [1.2.0](https://github.com/mauricio-lorenzetti/pc-temps/releases/tag/v1.2.0) | `PCTemps-1.2.0-linux-x64.tar.gz` |

Memory use, shared statistics and the app list are newer than these downloads. Until the next release, build from source to get them.

**Linux:** extract it and run `./PCTemps/PCTemps`. See [Linux](#linux) for supported hardware and autostart.

**Windows:** extract the zip and run `PCTemps.exe`. CPU temperatures also need the [PawnIO](https://pawnio.eu/) driver. If it's missing, the app offers to download the official installer from GitHub, checks its SHA-256 and installs it.

The app isn't signed, so Windows SmartScreen may warn you. Compare the zip with the published `.sha256` file first, or build it yourself. Details are in [PORTABLE.txt](PORTABLE.txt).

The page has no password: anyone on your local network can open it. Don't expose port 8085 to the internet.

## Build it yourself

The same code builds for both systems: the project picks the right version for the system you build on. Shared code is in `server/`, and the parts that differ (sensors, notifications, tray icon) are in `server/Windows` and `server/Linux`.

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), plus [PowerShell 7](https://aka.ms/powershell) on Windows. NuGet downloads the libraries during the build.

```powershell
.\package.ps1 -Version 1.2.0   # Windows: portable zip
```
```bash
./package.sh 1.2.0             # Linux: portable tar.gz
```

The package and its checksum are created in `dist`. On Linux, `dotnet build server -p:ForWindows=true` checks that the Windows code still compiles.

## Run from source (Windows)

For Linux, see [below](#linux).

```powershell
.\start.ps1
```

It self-elevates, opens a firewall rule for TCP 8085 (local subnet, Private/Domain profiles), prints the LAN URLs and starts the server. Then open `http://<pc-ip>:8085` from your phone.

Administrator rights are required for CPU temperatures.

**Autostart (silent):** `.\autostart.ps1` installs the app to `C:\Program Files\PC Temps` and registers the scheduled task "PC Temps Monitor", which runs `RemoteMonitor.exe` as admin 30 s after you log in — no window, no UAC prompt, retried 3× if it fails. Settings and the page are still read from `server\`, so editing `appsettings.json` / `wwwroot` applies live. **After changing C# code, re-run `.\autostart.ps1`** to rebuild and restart it. `.\autostart.ps1 -Remove` stops the server and removes the task.

**Tray icon:** the server shows a PC Temps icon in the notification area (it may start in the hidden-icons `^` overflow — drag it onto the taskbar to keep it visible). Hover for live temps, left-click to open the dashboard, right-click for *Open dashboard*, *Copy phone link*, *Settings and phone alerts*, test alerts and *Exit PC Temps*. It gets a red dot while an alert is active. After *Exit*, start it again from the Start menu shortcut **PC Temps** (runs the task, no UAC prompt). Warnings, errors and alerts are also logged to Event Viewer (Windows Logs → Application, source ".NET Runtime").

`.\start.ps1 -Dev` runs under `dotnet watch` (restarts on C# changes). Open pages reload themselves when files in `wwwroot` change or the server restarts.

## Linux

Download `PCTemps-<version>-linux-x64.tar.gz` from **Releases**, extract it and run `./PCTemps/PCTemps`. .NET is included; details are in [PORTABLE-LINUX.txt](PORTABLE-LINUX.txt). No root and no extra driver: temperatures come from the kernel's own sensors (`/sys/class/hwmon`).

To run or build from source you need the .NET 10 SDK:

```bash
./start.sh              # run from source (--dev restarts on C# changes)
./autostart.sh          # install as a systemd user service that starts when you log in
./autostart.sh --remove # stop it and remove what was installed
./firewall.sh           # ufw/firewalld: allow TCP 8085 from your local network (asks for your password)
```

- **CPU**: Intel (`coretemp`) and AMD (`k10temp`, `zenpower`). **GPU**: AMD (`amdgpu`, including hotspot), and Intel or nouveau cards that report a temperature. NVIDIA's own driver doesn't publish temperatures there, so those cards aren't supported yet.
- **Tray icon**: works in KDE Plasma. GNOME needs the AppIndicator extension.
- **Notifications** use `notify-send` (libnotify); sounds need `pw-play` or `paplay` and the freedesktop sound theme. The `Alerts:Windows` settings apply to them: `Enabled` turns them on or off, `Beep` the critical alarm sound (repeats until dismissed, 2 minutes at most).
- **Logs**: `journalctl --user -u pc-temps`. After *Exit PC Temps*, start it again from the application menu.
- After changing C# code, run `./autostart.sh` again. Settings and the page are read from `server/`, so don't move the folder without re-running it.

## Alerts

Set the limits and phone alerts on the settings page: tray icon → *Settings and phone alerts*, the gear button on the dashboard (shown only on the PC), or `http://localhost:8085/setup`. It opens by itself on the first run and only works on the PC itself. The QR code opens a temporary page (10 minutes) that helps a phone on the same network subscribe.

<p align="center"><img src="docs/settings.png" width="520" alt="Settings page with alert limits and a QR code for phone alerts"></p>

Everything is stored in `server/appsettings.json` → `Alerts` (changes apply live). The file is created from `appsettings.example.json` on first run, with a random ntfy topic, and is ignored by git. The default limits are for an i5-12400F and RX 6700 XT, so **set them for your own hardware**:

- Levels: CPU warn 90 / critical 95 °C (i5-12400F limit 100 °C), GPU hotspot warn 105 / critical 109 °C (RX 6700 XT limit 110 °C).
- A level must hold for `SustainSeconds` (5 s) to fire; "back to normal" once it drops `Hysteresis` (5 °C) below the warning level; reminders every `RepeatMinutes` (10) while it stays hot.
- **No reading**: a sensor returning null or 0 °C for `NoReadingSeconds` (15 s) raises an alert too. GPUs without a hotspot sensor are skipped unless `RequireHotspot` is true.
- Channels:
  - **Desktop notification** ("PC Temps"; on Linux see [above](#linux)). On Windows, warnings stay on screen until dismissed; critical and no-reading alerts use the alarm style with a looping sound, plus a few beeps.
  - **ntfy** phone push (off by default): turn it on from the settings page and scan the QR code. Treat the topic name like a password.
- Test from the page (thermometer button → *Send test alert*) or `POST /api/alerts/test`.

## Endpoints

- `GET /api/temps` - `{timestamp, cpu:{name,temp}, gpu:{name,hotspot,core}, ram:{used,total,swap,paging,committed,cached}, vram:{used,total,shared}, stats, thresholds, alerts, assetVersion}`. Memory is in GB, `paging` in MB/s; `swap`, `paging` and `cached` are Linux only, `committed` Windows only. `stats` has the min, average and max of each since the server started or the last reset
- `GET /api/processes` - RAM used by each app. Answers only on the PC itself, unless `ShowProcessesOnNetwork` is `true` in `appsettings.json` (the page has no password, so this shows your running apps to everyone on the network)
- `POST /api/stats/reset` - start those over (the page's Reset button), for every device
- `GET /api/stream` - Server-Sent Events, same JSON every second
- `GET /api/sensors` - debug list of all sensors
- `GET /api/alerts` - active alerts and the last 30 sent
- `POST /api/alerts/test` - send a test alert through every channel
- `/api/settings/*` - used by the settings page; only answers on `localhost`

## License

[MIT](LICENSE). Bundled libraries keep their own licences, listed in `THIRD-PARTY-NOTICES.txt` inside the zip.
