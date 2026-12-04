#!/usr/bin/env bash
# The Linux guided setup from a release's own files, on a throwaway machine: a changed package is refused before
# anything is unpacked, an unattended install succeeds, and the first start (with no network at all, so nothing can
# reach Colony Nexus Global) leaves everything public off, listens on both ports and shuts down cleanly. Needs sudo.
#
#   linux-setup.sh <folder with the release files> <package file name> <RimWorld Together Server-linux-x64.zip> <work folder>
set -euo pipefail
shopt -s inherit_errexit

dist="$(cd "$1" && pwd)" pkg="$2" rwt="$3" work="$4"
mkdir -p "$work"
work="$(cd "$work" && pwd)"

cp "$dist/$pkg" "$work/changed.zip"
printf 'x' >> "$work/changed.zip"
if bash "$dist/colony-nexus-setup.sh" --dir "$work/refused" --package "$work/changed.zip" --yes; then
    echo "::error::setup accepted a package that does not match its checksum"; exit 1
fi
[ -z "$(ls -A "$work/refused" 2>/dev/null)" ] || { echo "::error::setup unpacked a refused package"; exit 1; }
echo "PASS a changed package is refused before anything is unpacked"

cat > "$work/answers.json" <<'EOF'
{"rimworld": "1.7", "server": {"name": "Colony Nexus CI", "description": "", "public": false, "telemetry": false,
 "max_players": 8, "password": null, "owner": "ci", "allow_all_mods": true, "game_port": 25555, "api_port": 5099,
 "local_only": true},
 "features": {"economy": "Balanced", "global_identity": false, "discord": false}, "media": {"install": false}}
EOF
code=0
bash "$dist/colony-nexus-setup.sh" --dir "$work/server" --package "$dist/$pkg" --answers "$work/answers.json" \
    --rwt-zip "$rwt" --yes || code=$?
# 3: installed, but the final check reported warnings, which the output above lists.
[ "$code" = 0 ] || [ "$code" = 3 ] || { echo "::error::setup exited $code"; exit 1; }
echo "PASS unattended install (exit $code)"

cat > "$work/first-start.sh" <<'EOF'
set -euo pipefail
cd "$1"
mkfifo .console
exec 3<>.console
# Job control on: without it a background job ignores SIGINT, the signal systemd and Docker stop the server with.
set -m
./KMHServerAddon <&3 > first-start.log 2>&1 &
pid=$!
for _ in $(seq 1 150); do [ -f KMH-Data/status.json ] && grep -q "Listening for users" first-start.log && break; sleep 2; done
ok=1
[ -f KMH-Data/status.json ] || { echo "no status.json"; ok=0; }
grep -q "Listening for users" first-start.log || { echo "RimWorld Together never listened"; ok=0; }
jq -e '.Enabled == false and .BackendIdentity == false' KMH-Data/Config/Global.json || ok=0
jq -e '.EnableServerBrowser == false and .EnableServerTelemetry == false' Configs/ServerConfig.json || ok=0
(exec 4<>/dev/tcp/127.0.0.1/25555) || { echo "game port closed"; ok=0; }
(exec 4<>/dev/tcp/127.0.0.1/5099) || { echo "Colony Nexus port closed"; ok=0; }
kill -INT "$pid" 2>/dev/null || { echo "the server had already stopped"; ok=0; }
for _ in $(seq 1 60); do kill -0 "$pid" 2>/dev/null || break; sleep 2; done
if kill -0 "$pid" 2>/dev/null; then echo "still running 2 minutes after SIGINT"; kill -KILL "$pid"; ok=0; fi
wait "$pid" || true
grep -q "Shutdown complete" first-start.log KMH-Data/Debug/KMH-*.log || { echo "no clean shutdown"; ok=0; }
[ "$ok" = 1 ] || { tail -n 80 first-start.log; exit 1; }
EOF
sudo unshare --net bash -c "ip link set lo up && exec sudo -u '$USER' bash '$work/first-start.sh' '$work/server'"
echo "PASS first start with no network: Global, listing and telemetry off, both ports open, clean shutdown"
