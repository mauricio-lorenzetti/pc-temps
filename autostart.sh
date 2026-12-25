#!/usr/bin/env bash
# Starts the PC Temps server in the background when you log in, as a systemd user service (no root).
# Re-run after changing C# code: it rebuilds the app and restarts it.
#
#   ./autostart.sh            build, install/update the service, (re)start the server
#   ./autostart.sh --remove   stop the server and remove everything this script installed
#
# Settings (server/appsettings.json) and the page (server/wwwroot) are still read from server/,
# so editing them works live. Keep this folder where it is, or re-run the script after moving it.
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
. ./linux-common.sh

data="${XDG_DATA_HOME:-$HOME/.local/share}"
app="$data/pc-temps"
unit="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user/pc-temps.service"
desktop="$data/applications/pc-temps.desktop"
icon="$data/icons/hicolor/scalable/apps/pc-temps.svg"
server="$PWD/server"

if [ "${1:-}" = "--remove" ]; then
    systemctl --user disable --now pc-temps.service 2>/dev/null || true
    rm -f "$unit" "$desktop" "$icon"
    rm -rf "$app"
    systemctl --user daemon-reload
    echo "Stopped the server and removed the service and the menu entry. Your settings in server/ were kept."
    exit
fi

dotnet=$(find_dotnet)
case "$(uname -m)" in
    x86_64) rid=linux-x64 ;;
    aarch64) rid=linux-arm64 ;;
    *) echo "Unsupported processor: $(uname -m)" >&2; exit 1 ;;
esac

# Build first, so a failed build leaves the running server alone. .NET is included in the copy.
build=$(mktemp -d)
trap 'rm -rf "$build"' EXIT
"$dotnet" publish server -c Release -r "$rid" --self-contained true -o "$build/app" -v quiet

systemctl --user stop pc-temps.service 2>/dev/null || true
rm -rf "$app"
mkdir -p "$data" "$(dirname "$unit")" "$(dirname "$desktop")" "$(dirname "$icon")"
mv "$build/app" "$app"
cp server/Linux/icons/hicolor/scalable/apps/pc-temps.svg "$icon"

# KillMode=process: a browser opened from the tray must survive a server restart.
cat > "$unit" <<EOF
[Unit]
Description=PC Temps temperature server (http://localhost:8085)
PartOf=graphical-session.target
After=graphical-session.target

[Service]
WorkingDirectory=${server//%/%%}
ExecStart="${app//%/%%}/RemoteMonitor" --contentRoot "${server//%/%%}"
Restart=on-failure
RestartSec=10
KillMode=process

[Install]
WantedBy=graphical-session.target
EOF

# Menu entry: starts the server again after "Exit" in the tray menu.
cat > "$desktop" <<EOF
[Desktop Entry]
Type=Application
Name=PC Temps
Comment=Start the PC Temps temperature server
Exec=systemctl --user start pc-temps.service
Icon=pc-temps
Categories=System;Monitor;
EOF

systemctl --user daemon-reload
systemctl --user enable --quiet pc-temps.service
systemctl --user start pc-temps.service
echo "Installed and started PC Temps (tray icon). Logs: journalctl --user -u pc-temps"
print_urls
