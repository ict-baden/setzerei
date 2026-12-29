#!/bin/bash
# SPDX-License-Identifier: MIT
# Stückliste (SBOM, CycloneDX) aller Pakete: sbom.sh <ausgabedatei>
# Läuft nur unter Windows, weil der Agent für Windows dabei ist; baut die Programme dafür als Ordner in Temp.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
deps=()
add() { # add <projekt> <framework> <rid> <datei>
    dotnet publish "src/$1" -c Release -f "$2" -r "$3" --self-contained -p:PublishSingleFile=false -o "$work/$1-$3" >"$work/log" || { cat "$work/log" >&2; exit 1; }
    deps+=("$work/$1-$3/$4.deps.json")
}
for rid in win-x64 linux-x64 linux-arm64; do add Setzerei net10.0 "$rid" setzerei; done
add Setzerei.Agent net10.0-windows10.0.19041.0 win-x64 setzerei-agent
for rid in linux-x64 linux-arm64; do add Setzerei.Agent net10.0 "$rid" setzerei-agent; done
python packaging/sbom.py "$version" "${deps[@]}" >"$1"
