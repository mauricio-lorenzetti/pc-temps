#!/usr/bin/env bash
# Lets devices on your local network open the dashboard (TCP 8085).
# Asks for your password in a desktop window (pkexec), or in the terminal (sudo) without a desktop.
#
#   ./firewall.sh           add the rule
#   ./firewall.sh --remove  remove it
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
. ./linux-common.sh
net=$(lan_subnet || true)
[ -n "$net" ] || { echo "Couldn't find your local network. Are you connected?" >&2; exit 1; }

if [ -n "${WAYLAND_DISPLAY:-}${DISPLAY:-}" ] && command -v pkexec >/dev/null; then root=pkexec; else root=sudo; fi

if systemctl is-active --quiet ufw; then
    if [ "${1:-}" = "--remove" ]; then $root ufw delete allow from "$net" to any port 8085 proto tcp
    else $root ufw allow from "$net" to any port 8085 proto tcp comment 'PC Temps'; fi
elif systemctl is-active --quiet firewalld; then
    rule="rule family=ipv4 source address=$net port port=8085 protocol=tcp accept"
    [ "${1:-}" = "--remove" ] && op=--remove-rich-rule || op=--add-rich-rule
    $root firewall-cmd --permanent "$op=$rule"
    $root firewall-cmd --reload
else
    echo "Neither ufw nor firewalld is active: nothing to change."
fi
