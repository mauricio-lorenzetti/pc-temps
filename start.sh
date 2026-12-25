#!/usr/bin/env bash
# Usage:  ./start.sh         normal run
#         ./start.sh --dev   rebuilds/restarts on C# changes (dotnet watch); open pages reload themselves
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
. ./linux-common.sh
dotnet=$(find_dotnet)
print_urls

if [ "${1:-}" = "--dev" ]; then
    exec "$dotnet" watch --project server --non-interactive --launch-profile http
fi
cd server
exec "$dotnet" run -c Release --no-launch-profile
