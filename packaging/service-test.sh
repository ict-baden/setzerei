#!/bin/bash
# SPDX-License-Identifier: MIT
# Richtet Server und Agent in einem Container mit systemd als Dienst ein, auf beiden Wegen aus docs/installation.md, und wartet, bis sie laufen.
#   service-test.sh <abbild> <server.tar.gz> <agent.tar.gz>      z. B. service-test.sh debian:13 publish/setzerei-linux-x64.tar.gz publish/setzerei-agent-linux-x64.tar.gz
# Abbilder: Debian, Ubuntu, Fedora und Verwandte. Braucht podman; anderer Aufruf mit PODMAN="sudo podman".
set -euo pipefail

if [ $# -ne 3 ]; then sed -n '3,5s/^# \?//p' "$0" >&2; exit 2; fi
image=$1 server=$(realpath "$2") agent=$(realpath "$3")
read -ra podman <<<"${PODMAN:-podman}"
name=setzerei-dienst-$$
data=/var/lib/ictbaden/setzerei
unit=ictbaden-setzerei

# shellcheck disable=SC2329 # läuft über trap
finish() {
    code=$?
    if [ "$code" -ne 0 ]; then "${podman[@]}" exec "$name" journalctl -u 'ictbaden-setzerei*' -u 'setzerei*' -o cat --no-pager -n 40 >&2 || true; fi
    "${podman[@]}" stop -t 5 "$name" >/dev/null 2>&1 || true # --rm räumt ihn weg
    exit "$code"
}
trap finish EXIT

run() { "${podman[@]}" exec "$name" "$@"; }
sh() { run sh -c "$1"; }
step() { echo "== $image: $*"; }
fail() { echo "FEHLER ($image): $*" >&2; exit 1; }

ready() {
    for _ in $(seq 40); do
        if run curl -kfsS "${1:-http://127.0.0.1:9320}/health/ready" >/dev/null 2>&1; then return; fi
        sleep 1
    done
    fail "Der Server wird nicht bereit (${1:-http://127.0.0.1:9320})."
}
running() { # running <einheit>: läuft, ohne zwischendurch gestorben zu sein, und nicht als root
    [ "$(run systemctl show -P ActiveState "$1")" = active ] || fail "$1 läuft nicht."
    [ "$(run systemctl show -P NRestarts "$1")" = 0 ] || fail "$1 wurde nach einem Abbruch neu gestartet."
    [ "$(run stat -c %u "/proc/$(run systemctl show -P MainPID "$1")")" != 0 ] || fail "$1 läuft als root."
}
owned() { # owned <ordner>: root hat darin nichts hinterlassen, was der Dienst nicht lesen könnte
    [ -z "$(run find "$1/" -user 0)" ] || fail "Ein Befehl als root hinterlässt Dateien, die der Dienst nicht lesen kann: $(run find "$1/" -user 0 | head -n 3 | tr '\n' ' ')"
}
api() { # api <pfad> <json>: als Verwalter; ohne json eine Abfrage
    if [ $# -gt 1 ]; then set -- "$1" -d "$2"; fi
    local path=$1; shift
    run curl --fail-with-body -sS -b /cookies -c /cookies -H 'X-Setzerei: 1' -H 'Content-Type: application/json' "$@" "http://127.0.0.1:9320/api/v1$path"
}
value() { sed -E "s/.*\"$1\":\"([^\"]*)\".*/\1/"; }
connected() { # connected <id>
    for _ in $(seq 30); do
        if api "/computers/$1" | grep -q '"state":"connected"'; then return; fi
        sleep 1
    done
    fail "Der Agent verbindet sich nicht."
}
enroll() { # enroll <name>: legt einen Computer an und nennt seine Kennung und den Code
    local id code
    id=$(api /computers "{\"name\":\"$1\"}" | value id)
    code=$(api "/computers/$id/code" '{"hours":1}' | grep -oE '[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}' | head -n 1)
    [ -n "$code" ] || fail "Der Server gibt keinen Code für den Agenten."
    echo "$id $code"
}

step "Container mit systemd"
setup='if command -v apt-get >/dev/null; then
    apt-get update -q && apt-get install -y -q --no-install-recommends systemd systemd-sysv dbus curl ca-certificates openssl tzdata libfontconfig1 "$(apt-cache pkgnames libicu | grep -E "^libicu[0-9]+$" | sort -V | tail -n 1)"
else
    dnf install -y -q systemd curl ca-certificates openssl tzdata fontconfig libicu
fi'
"${podman[@]}" run -d --rm --name "$name" --privileged --systemd=always -v "$server":/server.tar.gz:ro,z -v "$agent":/agent.tar.gz:ro,z \
    "$image" bash -c "($setup) >/setup.log 2>&1 || { cat /setup.log; exit 1; }; exec /sbin/init" >/dev/null
state=
for _ in $(seq 300); do
    state=$(run systemctl is-system-running 2>/dev/null || true)
    case "$state" in running | degraded) break ;; esac
    sleep 1
done
case "$state" in running | degraded) ;; *) fail "systemd wird nicht fertig: $state" ;; esac
sh 'mkdir -p /opt/ictbaden && tar -xzf /server.tar.gz -C /opt/ictbaden && tar -xzf /agent.tar.gz -C /opt/ictbaden'

step "Server mit der Einheit aus dem Paket"
sh "cp /opt/ictbaden/setzerei/$unit.service /etc/systemd/system/ && systemctl daemon-reload && systemctl enable --now $unit"
ready
running $unit
[ "$(run stat -Lc %a $data)" = 700 ] || fail "Der Datenordner ist nicht geschlossen."
code=$(run cat $data/einrichtungscode.txt)

step "HTTPS mit eigenem Zertifikat"
sh "openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj /CN=localhost -keyout $data/server.key -out $data/server.pem 2>/dev/null && chown --reference=$data/ $data/server.key $data/server.pem"
sh "mkdir -p /etc/systemd/system/$unit.service.d && printf '[Service]\nEnvironment=SETZEREI_URLS=https://127.0.0.1:9443 SETZEREI_HTTPS_CERTIFICATE=server.pem SETZEREI_HTTPS_KEY=server.key\n' > /etc/systemd/system/$unit.service.d/https.conf"
sh "systemctl daemon-reload && systemctl restart $unit"
ready https://127.0.0.1:9443
running $unit
sh "systemctl disable --now $unit && mv /etc/systemd/system/$unit.service /root/ && mv /etc/systemd/system/$unit.service.d /root/ && systemctl daemon-reload"

step "Server mit service install"
run /opt/ictbaden/setzerei/setzerei service install
ready
running setzerei
[ "$(run cat $data/einrichtungscode.txt)" = "$code" ] || fail "Die vorhandenen Daten werden nicht benutzt."
password="Probe-$(head -c 18 /dev/urandom | base64 | tr -d '/+=')"
api /setup "{\"code\":\"$code\",\"instanceName\":\"Probe\",\"language\":\"de\",\"timeZone\":\"Europe/Berlin\",\"admin\":{\"userName\":\"admin\",\"displayName\":\"Probe\",\"password\":\"$password\"}}" >/dev/null

step "Agent mit connect --service"
read -r id code <<<"$(enroll PC-1)"
run /opt/ictbaden/setzerei-agent/setzerei-agent connect --server http://127.0.0.1:9320 --code "$code" --allow-http --service
connected "$id"
running setzerei-agent
run /opt/ictbaden/setzerei-agent/setzerei-agent service uninstall

step "Agent unter einem eigenen Konto"
run useradd --system drucker
read -r id code <<<"$(enroll PC-2)"
if run /opt/ictbaden/setzerei-agent/setzerei-agent connect --data /srv/agent --server http://127.0.0.1:9320 --code "$code" --allow-http --service --user niemand-da 2>/dev/null; then
    fail "Ein Konto, das es nicht gibt, wird angenommen."
fi
run /opt/ictbaden/setzerei-agent/setzerei-agent connect --data /srv/agent --server http://127.0.0.1:9320 --code "$code" --allow-http --service --user drucker # der Code gilt noch
connected "$id"
running setzerei-agent
owned /srv/agent
run /opt/ictbaden/setzerei-agent/setzerei-agent service uninstall

step "Agent mit der Einheit aus dem Paket"
read -r id code <<<"$(enroll PC-3)"
run /opt/ictbaden/setzerei-agent/setzerei-agent connect --data /var/lib/ictbaden/setzerei-agent --server http://127.0.0.1:9320 --code "$code" --allow-http
sh 'cp /opt/ictbaden/setzerei-agent/ictbaden-setzerei-agent.service /etc/systemd/system/ && systemctl daemon-reload && systemctl enable --now ictbaden-setzerei-agent'
connected "$id"
running ictbaden-setzerei-agent

step "Befehle als root"
run /opt/ictbaden/setzerei/setzerei backup
run /opt/ictbaden/setzerei/setzerei certificate create >/dev/null
owned $data
run systemctl restart setzerei
ready
run systemctl stop setzerei
sh "/opt/ictbaden/setzerei/setzerei restore \"\$(ls $data/backup/setzerei-*.zip | tail -n 1)\""
owned $data
run systemctl start setzerei
ready
running setzerei

step "Entfernen"
run /opt/ictbaden/setzerei/setzerei service uninstall
if run systemctl is-active setzerei >/dev/null 2>&1; then fail "Der Dienst läuft nach dem Entfernen weiter."; fi
run test -s $data/setzerei.db || fail "Die Daten fehlen nach dem Entfernen."

step "Server unter einem eigenen Konto mit eigenem Ordner"
sh 'mkdir /srv/fremd && touch /srv/fremd/bericht.txt'
if run /opt/ictbaden/setzerei/setzerei service install --data /srv/fremd --user drucker >/dev/null 2>&1; then fail "Ein Ordner mit fremden Dateien wird übernommen."; fi
[ "$(run stat -c %u /srv/fremd/bericht.txt)" = 0 ] || fail "Eine fremde Datei hat den Besitzer gewechselt."
run /opt/ictbaden/setzerei/setzerei service install --data /srv/setzerei --user drucker
ready
running setzerei
owned /srv/setzerei
echo "== $image: Dienst bestanden"
