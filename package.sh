#!/usr/bin/env bash
# Builds the portable Linux release: dist/PCTemps-<version>-linux-x64.tar.gz and its SHA-256 checksum.
# .NET and all libraries are included. The Windows zip is made by package.ps1.
#
#   ./package.sh 1.2.0
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
. ./linux-common.sh
version="${1:?Usage: ./package.sh <version>}"
dotnet=$(find_dotnet)
out=dist/linux/PCTemps
name="PCTemps-$version-linux-x64.tar.gz"
rm -rf dist/linux

"$dotnet" publish server -c Release -r linux-x64 --self-contained true \
    -p:Portable=true -p:Version="$version" -p:DebugType=none -o "$out" -v quiet

# Never ship personal settings.
[ ! -e "$out/appsettings.json" ] || { echo "appsettings.json ended up in the package; aborting." >&2; exit 1; }

# List every bundled library with its licence, read from the NuGet packages themselves.
cache=$("$dotnet" nuget locals global-packages --list | sed 's/^global-packages: *//')
python3 -I - "$out" "$cache" <<'PY'
import json, pathlib, re, sys
import xml.etree.ElementTree as ET
out, cache = map(pathlib.Path, sys.argv[1:])
lines = ["Third-party software included in PC Temps", "=" * 41, "",
         ".NET runtime and ASP.NET Core - MIT - https://github.com/dotnet", ""]
for lib, info in sorted(json.loads((out / "PCTemps.deps.json").read_text())["libraries"].items()):
    if info["type"] != "package": continue
    name, ver = lib.split("/")
    folder = cache / name.lower() / ver
    meta = {e.tag.split("}")[-1]: e for e in ET.parse(next(folder.glob("*.nuspec"))).getroot()[0]}
    text = lambda k: (meta[k].text or "").strip() if k in meta else ""
    repo = meta["repository"].get("url") if "repository" in meta else None
    lines.append(f"{name} {ver} - {text('license') or text('licenseUrl')} - {repo or text('projectUrl')}")
    for f in sorted(folder.iterdir()):
        if f.is_file() and re.match(r"(licen[sc]e|notice|third-?party)", f.name, re.I):
            lines += ["", f.read_text(encoding="utf-8-sig").strip(), ""]
            break
(out / "THIRD-PARTY-NOTICES.txt").write_text("\n".join(lines) + "\n")
PY
cp PORTABLE-LINUX.txt "$out/README.txt"
cp LICENSE "$out/LICENSE.txt"

tar -C dist/linux --owner=0 --group=0 --numeric-owner -czf "dist/$name" PCTemps
(cd dist && sha256sum "$name" | tee "$name.sha256")
