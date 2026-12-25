# Shared by start.sh and autostart.sh.
export DOTNET_NOLOGO=1

find_dotnet() {
    local d
    for d in "$(command -v dotnet || true)" "$HOME/.dotnet/dotnet"; do
        if [ -x "$d" ] && "$d" --list-sdks | grep -qE '^1[0-9]\.'; then echo "$d"; return; fi
    done
    echo "The .NET 10 SDK is missing. Install it from your distribution (Arch/CachyOS: dotnet-sdk and" >&2
    echo "aspnet-runtime) or without root: https://dotnet.microsoft.com/download/dotnet/scripts" >&2
    return 1
}

# Prints the local network of the default route, e.g. 192.168.0.0/24
lan_subnet() {
    local dev
    dev=$(ip -4 route show default | awk '{for (i = 1; i < NF; i++) if ($i == "dev") {print $(i + 1); exit}}')
    [ -n "$dev" ] && ip -4 route show dev "$dev" scope link | awk '$1 ~ /\// && $1 !~ /^169\.254\./ {print $1; exit}'
}

print_urls() {
    echo "Open from your phone:"
    ip -4 -o addr show scope global | awk '{split($4, a, "/"); print "  http://" a[1] ":8085   (" $2 ")"}'
    if systemctl is-active --quiet ufw || systemctl is-active --quiet firewalld; then
        echo "A firewall is active. If the phone can't connect, run once: ./firewall.sh"
    fi
}
