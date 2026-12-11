#!/usr/bin/env bash
# Checks a Colony Nexus image on a Docker host, in throwaway containers and volumes labelled with this run's id.
# Every server here runs with no network at all, so none can reach Colony Nexus Global or RimWorld Together's public
# browser; only the compose check uses a network, bound to 127.0.0.1 with Global's host sinkholed.
#
#   run-tests.sh <image> --rwt-zip <RimWorld Together Server-linux-x64.zip, the newest 1.7 release>
#                [--old-package <older Colony Nexus linux-x64-selfcontained zip> --old-rwt-zip <its RWT zip>]
#                [--skip-compose]
set -euo pipefail
shopt -s inherit_errexit

abs() { echo "$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"; }
IMAGE="" RWT_ZIP="" OLD_PKG="" OLD_RWT="" COMPOSE=1
while [ $# -gt 0 ]; do
    case "$1" in
        --rwt-zip)      RWT_ZIP="$(abs "$2")"; shift 2 ;;
        --old-package)  OLD_PKG="$(abs "$2")"; shift 2 ;;
        --old-rwt-zip)  OLD_RWT="$(abs "$2")"; shift 2 ;;
        --skip-compose) COMPOSE=0; shift ;;
        -*) echo "unknown option $1" >&2; exit 2 ;;
        *)  IMAGE="$1"; shift ;;
    esac
done
if [ -z "$IMAGE" ] || [ ! -f "$RWT_ZIP" ]; then
    echo "usage: run-tests.sh <image> --rwt-zip <zip> [--old-package <zip> --old-rwt-zip <zip>] [--skip-compose]" >&2; exit 2
fi
if [ -n "$OLD_PKG" ] && { [ ! -f "$OLD_PKG" ] || [ ! -f "$OLD_RWT" ]; }; then
    echo "--old-package needs --old-rwt-zip, and both files must exist" >&2; exit 2
fi

HERE="$(cd "$(dirname "$0")" && pwd)"
RUN="cntest$$"
GAME=27555
API=27099
FIRST="${CN_TEST_FIRST_START:-900}"
WORK="$(mktemp -d)"
chmod 755 "$WORK"
PW="$(head -c 12 /dev/urandom | od -An -tx1 | tr -d ' \n')"
passed=0
failed=0

base=(--label "cn-test=$RUN" --cap-drop ALL --security-opt no-new-privileges:true --tmpfs "/tmp:exec,mode=1777,size=256m"
      -e "KMH_SERVER_NAME=Colony Nexus image test" -e KMH_OWNER=cntest -e KMH_GLOBAL_IDENTITY=false -e "KMH_GAME_PORT=$GAME" -e "KMH_API_PORT=$API"
      -v "$RWT_ZIP:/import/rwt.zip:ro" -e KMH_RWT_ZIP=/import/rwt.zip)

ok()    { passed=$((passed + 1)); echo "PASS $*"; }
bad()   { failed=$((failed + 1)); echo "FAIL $*"; }
check() { local name="$1"; shift; if "$@"; then ok "$name"; else bad "$name"; fi; }
note()  { echo; echo "== $*"; }
masked() { sed "s/$PW/<password>/g; s/^/   | /"; }
matches() { [[ "$1" =~ $2 ]]; }

volume() { docker volume create --label "cn-test=$RUN" "$RUN-$1" >/dev/null; echo "$RUN-$1"; }
# The image's own shell over a volume, with no server and no network.
vsh() { local vol="$1" script="$2"; shift 2; docker run --rm --label "cn-test=$RUN" --network none -v "$vol:/data" "$@" --entrypoint bash "$IMAGE" -c "$script"; }
# One run of the image that has to end by itself; prints its output.
once() { local vol="$1"; shift; docker run --rm "${base[@]}" --network none -v "$vol:/data" "$@" 2>&1; }
refused() { local vol="$1" want="$2" out code=0; shift 2; out="$(once "$vol" "$@" "$IMAGE")" || code=$?; [ "$code" -ne 0 ] && grep -qF -- "$want" <<<"$out"; }
start() {
    local name="$1" vol="$2"; shift 2
    docker run -d --name "$name" --restart unless-stopped --stop-signal SIGINT --stop-timeout 120 \
        "${base[@]}" --network none -v "$vol:/data" "$@" "$IMAGE" >/dev/null
}
healthy() {
    local name="$1" limit=$((SECONDS + $2)) s
    while [ "$SECONDS" -lt "$limit" ]; do
        s="$(docker inspect -f '{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}} {{.RestartCount}}' "$name" 2>/dev/null)" || return 1
        set -- $s
        [ "$1 $2" = "running healthy" ] && return 0
        { [ "$1" = exited ] || [ "$1" = dead ] || [ "$3" -gt 5 ]; } && return 1
        sleep 5
    done
    return 1
}
expect_healthy() {
    local name="$1" seconds="$2" what="$3" t0=$SECONDS
    if healthy "$name" "$seconds"; then ok "$what ($((SECONDS - t0)) s)"; else bad "$what"; docker logs --tail 60 "$name" 2>&1 | masked; fi
}
in_ct() { docker exec "$1" bash -c "$2"; }
# Captured first: under pipefail, grep -q leaving early makes docker logs die of SIGPIPE and the pipeline fail.
said() { local out; out="$(docker logs "$1" 2>&1)"; grep -qF -- "$2" <<<"$out"; }
times_said() { docker logs "$1" 2>&1 | grep -cF -- "$2" || true; }
stop_clean() {
    local name="$1" t0=$SECONDS
    docker stop -t 120 "$name" >/dev/null
    echo "   stopped in $((SECONDS - t0)) s, exit code $(docker inspect -f '{{.State.ExitCode}}' "$name")"
}
server_id() { in_ct "$1" 'jq -r .ServerId /data/KMH-Data/.kmh-meta.json' 2>/dev/null || true; }
nonempty() { [ -n "$1" ] && [ "$1" != null ]; }
no_password() {
    ! said "$1" "$PW" \
        && in_ct "$1" "! grep -rqF -D skip -- '$PW' /data/Logs /data/KMH-Data/Debug /tmp 2>/dev/null"
}

cleanup() {
    local ids
    ids="$(docker ps -aq --filter "label=cn-test=$RUN")"
    [ -z "$ids" ] || docker rm -f $ids >/dev/null
    if [ -f "$WORK/compose/compose.yaml" ]; then
        docker compose -p "$RUN" -f "$WORK/compose/compose.yaml" -f "$WORK/compose/compose.test.yaml" down -v >/dev/null 2>&1 || true
    fi
    ids="$(docker volume ls -q --filter "label=cn-test=$RUN")"
    [ -z "$ids" ] || docker volume rm $ids >/dev/null
    docker image rm "ghcr.io/knappe0/kmh-server-addon:$RUN" >/dev/null 2>&1 || true
    rm -rf "$WORK"
}
trap cleanup EXIT

note "image $IMAGE"
cfg() { docker image inspect -f "$1" "$IMAGE"; }
label() { cfg "{{index .Config.Labels \"org.opencontainers.image.$1\"}}"; }
check "runs as user 10001, not root" [ "$(cfg '{{.Config.User}}')" = "10001:10001" ]
check "has a health check" [ "$(cfg '{{if .Config.Healthcheck}}yes{{end}}')" = yes ]
check "stops with SIGINT, which the server saves on" [ "$(cfg '{{.Config.StopSignal}}')" = SIGINT ]
check "labels name the source repository" matches "$(label source)" '^https://github.com/KNAPPE0/KMH-Server-Addon$'
check "labels name a licence" nonempty "$(label licenses)"
version="$(docker run --rm --network none "$IMAGE" version)"
echo "   version $version, $(cfg '{{.Size}}') bytes"
check "reports a release version" matches "$version" '^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?\+rel-[0-9]+$'
check "ships the privacy policy, security policy, licence, reuse manifest, notices and Docker guide" \
    docker run --rm --network none --entrypoint bash "$IMAGE" -c \
    'cd /usr/share/doc/colony-nexus && for f in PRIVACY.md SECURITY.md LICENSE REUSE-MANIFEST.md THIRD-PARTY-NOTICES.txt DOCKER.md; do [ -s "$f" ] || exit 1; done'
check "no development paths in the image's own files" \
    docker run --rm --network none --entrypoint bash "$IMAGE" -c \
    '! grep -rIlE "[A-Za-z]:[\\\\][A-Za-z]|/home/[a-z0-9_-]+/" /usr/share/doc/colony-nexus /usr/local/bin/colony-nexus /opt/colony-nexus/colony-nexus-setup.sh /opt/colony-nexus/VERSION'

note "settings errors stop before anything is written"
v="$(volume settings)"
check "KMH_MAX_PLAYERS=lots is refused by name" refused "$v" "KMH_MAX_PLAYERS must be a whole number" -e KMH_MAX_PLAYERS=lots
check "KMH_RIMWORLD=1.5 is refused" refused "$v" "KMH_RIMWORLD must be 1.6 or 1.7" -e KMH_RIMWORLD=1.5
check "KMH_PUBLIC_LISTING=maybe is refused" refused "$v" "KMH_PUBLIC_LISTING must be true or false" -e KMH_PUBLIC_LISTING=maybe
check "the same port twice is refused" refused "$v" "must differ" -e "KMH_API_PORT=$GAME"
check "a secret file that cannot be read is refused" refused "$v" "cannot be read" -e KMH_SERVER_PASSWORD_FILE=/run/secrets/missing
noexec_tmp() { local out code=0; out="$(docker run --rm --label "cn-test=$RUN" --network none --tmpfs /tmp:noexec,mode=1777 -v "$1:/data" "$IMAGE" 2>&1)" || code=$?; [ "$code" -ne 0 ] && grep -qF "is mounted noexec" <<<"$out"; }
check "a noexec /tmp is refused, with the fix named" noexec_tmp "$v"
check "nothing was written to the volume" vsh "$v" '[ -z "$(ls -A /data)" ]'

note "a data folder the container cannot write"
mkdir "$WORK/locked"
chmod 755 "$WORK/locked"
locked() { local out code=0; out="$(docker run --rm "${base[@]}" --network none -v "$WORK/locked:/data" "$IMAGE" 2>&1)" || code=$?; [ "$code" -ne 0 ] && grep -qF "is not writable by user 10001:10001" <<<"$out"; }
check "an unwritable /data is refused, with the fix named" locked

note "first start (password from a secret file)"
data="$(volume data)"
printf '%s' "$PW" > "$WORK/password"
chmod 644 "$WORK/password"
start "$RUN-a" "$data" -v "$WORK/password:/run/secrets/kmh_password:ro" -e KMH_SERVER_PASSWORD_FILE=/run/secrets/kmh_password
expect_healthy "$RUN-a" "$FIRST" "first start sets the server up and turns healthy"
check "the server runs as user 10001" [ "$(docker exec "$RUN-a" id -u)" = 10001 ]
check "the volume records the image's package" in_ct "$RUN-a" \
    '[ "$(cat /data/.colony-nexus-image)" = "$(sha256sum /opt/colony-nexus/KMH-ColonyNexus-ServerAddon-v*-linux-x64-selfcontained.zip | cut -d" " -f1)" ]'
check "Colony Nexus Global is off (Enabled and BackendIdentity false)" in_ct "$RUN-a" \
    'jq -e ".Enabled == false and .BackendIdentity == false" /data/KMH-Data/Config/Global.json >/dev/null'
check "RimWorld Together's public listing and telemetry are off" in_ct "$RUN-a" \
    'jq -e ".EnableServerBrowser == false and .EnableServerTelemetry == false" /data/Configs/ServerConfig.json >/dev/null'
check "the game port listens" in_ct "$RUN-a" "exec 3<>/dev/tcp/127.0.0.1/$GAME"
check "the Colony Nexus port listens" in_ct "$RUN-a" "exec 3<>/dev/tcp/127.0.0.1/$API"
check "the server writes its log" in_ct "$RUN-a" 'ls /data/KMH-Data/Debug/KMH-*.log >/dev/null'
check "no setup answers file is left behind" in_ct "$RUN-a" '[ -z "$(ls -A /tmp/colony-nexus | grep -vx console)" ]'
check "the password is in no log and nowhere in /tmp" no_password "$RUN-a"
id_a="$(server_id "$RUN-a")"
check "the server has an identity" nonempty "$id_a"
reply="$(docker exec "$RUN-a" colony-nexus console kmh status 2>&1 || true)"
echo "$reply" | head -n 12 | masked
check "the console takes a command and shows its reply" [ "$(grep -cv -e '^\[colony-nexus\]' -e '^[[:space:]]*$' <<<"$reply")" -ge 1 ]

note "graceful stop, start, recreate"
stop_clean "$RUN-a"
check "a stop saves and shuts down cleanly" said "$RUN-a" "Shutdown complete"
docker start "$RUN-a" >/dev/null
expect_healthy "$RUN-a" 600 "a stopped server starts again"
check "a restart neither sets up nor updates again" [ "$(times_said "$RUN-a" "Setting up a new")$(times_said "$RUN-a" "Updating the server")" = 10 ]
docker rm -f "$RUN-a" >/dev/null
start "$RUN-b" "$data"
expect_healthy "$RUN-b" 600 "a recreated container on the same volume starts"
check "the recreated container keeps the server's identity" [ "$(server_id "$RUN-b")" = "$id_a" ]
check "the recreated container did not set up or update again" [ "$(times_said "$RUN-b" "Setting up a new")$(times_said "$RUN-b" "Updating the server")" = 00 ]

note "kmh restart under the container's restart policy"
before="$(docker inspect -f '{{.RestartCount}}' "$RUN-b")"
docker exec "$RUN-b" colony-nexus console kmh restart confirm >/dev/null 2>&1 || true
restarted() { for _ in $(seq 1 60); do [ "$(docker inspect -f '{{.RestartCount}}' "$RUN-b")" -gt "$before" ] && return 0; sleep 2; done; return 1; }
check "'kmh restart confirm' ends the server and Docker starts it again" restarted
expect_healthy "$RUN-b" 600 "it is healthy again after the restart"

note "updates are opt-out"
stop_clean "$RUN-b"
vsh "$data" 'echo another-image > /data/.colony-nexus-image'
check "KMH_AUTO_UPDATE=false refuses to touch a server another image set up" refused "$data" "Set KMH_AUTO_UPDATE=true" -e KMH_AUTO_UPDATE=false
docker start "$RUN-b" >/dev/null
expect_healthy "$RUN-b" 600 "with updates on, the server is checked against the image and starts"
check "the volume records this image again" in_ct "$RUN-b" \
    '[ "$(cat /data/.colony-nexus-image)" = "$(sha256sum /opt/colony-nexus/KMH-ColonyNexus-ServerAddon-v*-linux-x64-selfcontained.zip | cut -d" " -f1)" ]'
stop_clean "$RUN-b"
out="$(once "$data" "$IMAGE" setup backup --yes)" && code=0 || code=$?
check "a setup backup of the stopped server succeeds" [ "$code" -eq 0 ]
check "the backup is in KMH-Data-Backups/.setup" vsh "$data" 'ls /data/KMH-Data-Backups/.setup/*.zip >/dev/null 2>&1'

if [ -n "$OLD_PKG" ]; then
    note "an older Linux server moved into Docker, updated, then rolled back"
    old="$(volume old)"
    # The old server boots once with no network and with Global and RWT's listing off, so it can contact nothing.
    prepare='set -e
        cd /data
        unzip -q -o /import/old.zip
        unzip -q -j -o /import/old-rwt.zip "*RTServer"
        chmod +x KMHServerAddon RTServer
        mkdir -p Configs KMH-Data/Config
        printf "%s" "{\"Name\":\"old\",\"IP\":\"0.0.0.0\",\"Port\":'"$GAME"',\"MaxPlayers\":8,\"UseUPnP\":false,\"EnableServerBrowser\":false,\"EnableServerTelemetry\":false}" > Configs/ServerConfig.json
        printf "%s" "{\"Enabled\":false,\"BackendIdentity\":false}" > KMH-Data/Config/Global.json
        mkfifo /tmp/old-console
        exec 3<>/tmp/old-console
        # Without job control a background job ignores SIGINT, so the stop below would never reach the server.
        set -m
        ./KMHServerAddon <&3 > /tmp/old.log 2>&1 &
        pid=$!
        for i in $(seq 1 150); do [ -f KMH-Data/status.json ] && break; sleep 2; done
        kill -INT $pid 2>/dev/null || true
        for i in $(seq 1 60); do kill -0 $pid 2>/dev/null || break; sleep 2; done
        if kill -0 $pid 2>/dev/null; then kill -KILL $pid; tail -n 20 /tmp/old.log; echo "still running 2 minutes after SIGINT"; exit 1; fi
        wait $pid || true
        [ -f KMH-Data/status.json ] || { tail -n 40 /tmp/old.log; exit 1; }
        jq -r .LastBuildVersion KMH-Data/.kmh-meta.json'
    old_version="$(vsh "$old" "$prepare" -v "$OLD_PKG:/import/old.zip:ro" -v "$OLD_RWT:/import/old-rwt.zip:ro" --tmpfs "/tmp:exec,mode=1777,size=256m" 2>&1 | grep -E "^[0-9]" | tail -n 1)" || true
    echo "   old server ran as $old_version"
    check "the older server ran once and wrote its data" matches "$old_version" '^[0-9]'
    start "$RUN-c" "$old"
    expect_healthy "$RUN-c" "$FIRST" "the image updates the older server and starts it"
    check "the update was announced" said "$RUN-c" "Updating the server"
    check "the update made a backup first" in_ct "$RUN-c" 'ls /data/KMH-Data-Backups/.setup/*.zip >/dev/null 2>&1'
    check "the server now runs this image's version" matches "$(in_ct "$RUN-c" 'jq -r .LastBuildVersion /data/KMH-Data/.kmh-meta.json')" "^${version%%+*}"
    check "Colony Nexus Global is still off after the update" in_ct "$RUN-c" \
        'jq -e ".Enabled == false and .BackendIdentity == false" /data/KMH-Data/Config/Global.json >/dev/null'
    stop_clean "$RUN-c"
    out="$(once "$old" -e KMH_ROLLBACK_DATA=true "$IMAGE" rollback)" && code=0 || code=$?
    echo "$out" | tail -n 8 | masked
    check "rollback finishes" [ "$code" -eq 0 ]
    check "rollback puts the older program files back" vsh "$old" \
        '[ "$(sha256sum /data/KMHServerAddon.dll | cut -d" " -f1)" = "$(unzip -p /import/old.zip KMHServerAddon.dll | sha256sum | cut -d" " -f1)" ]' \
        -v "$OLD_PKG:/import/old.zip:ro"
    check "rollback with KMH_ROLLBACK_DATA=true puts the older data back" vsh "$old" \
        "[ \"\$(jq -r .LastBuildVersion /data/KMH-Data/.kmh-meta.json)\" = \"$old_version\" ]"
    check "rollback clears the image record, so the next start updates again" vsh "$old" '[ ! -e /data/.colony-nexus-image ]'
fi

note "a stop while first-time setup is still running"
mid="$(volume midsetup)"
start "$RUN-m" "$mid"
# Setup starts the server once to create its files, and that server writes a status file before setup is done.
setup_boot() {
    for _ in $(seq 1 600); do
        in_ct "$RUN-m" '[ -f /data/KMH-Data/status.json ] && [ ! -e /data/.colony-nexus-image ]' 2>/dev/null && return 0
        sleep 0.5
    done
    return 1
}
check "setup's own first start of the server was caught" setup_boot
check "the health check does not count setup's first start as a running server" bash -c "! docker exec $RUN-m colony-nexus health"
docker stop -t 120 "$RUN-m" >/dev/null
check "the stop interrupted setup (no image record yet)" vsh "$mid" '[ ! -e /data/.colony-nexus-image ]'
docker start "$RUN-m" >/dev/null
expect_healthy "$RUN-m" "$FIRST" "the next start finishes setup and turns healthy"
check "it said it was finishing the stopped setup" said "$RUN-m" "Finishing the setup of the new server"
check "the server name is the one set" in_ct "$RUN-m" 'jq -e ".Name == \"Colony Nexus image test\"" /data/Configs/ServerConfig.json >/dev/null'
check "the owner is the one set" in_ct "$RUN-m" 'jq -e ".Owners | index(\"cntest\")" /data/KMH-Data/Config/Staff.json >/dev/null'
check "the Colony Nexus port is the one set, and listens" in_ct "$RUN-m" \
    "jq -e '.KmhApiPort == $API' /data/KMH-Data/Config/Transport.json >/dev/null && exec 3<>/dev/tcp/127.0.0.1/$API"
check "Colony Nexus Global is off" in_ct "$RUN-m" \
    'jq -e ".Enabled == false and .BackendIdentity == false" /data/KMH-Data/Config/Global.json >/dev/null'
check "the volume records the image's package" in_ct "$RUN-m" \
    '[ "$(cat /data/.colony-nexus-image)" = "$(sha256sum /opt/colony-nexus/KMH-ColonyNexus-ServerAddon-v*-linux-x64-selfcontained.zip | cut -d" " -f1)" ]'
docker rm -f "$RUN-m" >/dev/null

if [ "$COMPOSE" = 1 ]; then
    note "docker compose"
    docker tag "$IMAGE" "ghcr.io/knappe0/kmh-server-addon:$RUN"
    mkdir "$WORK/compose"
    cp "$HERE/../compose.yaml" "$WORK/compose/compose.yaml"
    sed -e "s/^KMH_IMAGE_TAG=.*/KMH_IMAGE_TAG=$RUN/" -e "s/^KMH_GAME_PORT=.*/KMH_GAME_PORT=$GAME/" -e "s/^KMH_API_PORT=.*/KMH_API_PORT=$API/" \
        -e "s|^KMH_RWT_ZIP=.*|KMH_RWT_ZIP=/import/rwt.zip|" -e "s/^KMH_OWNER=.*/KMH_OWNER=cntest/" "$HERE/../.env.example" > "$WORK/compose/.env"
    echo "KMH_CONTAINER_NAME=$RUN-compose" >> "$WORK/compose/.env"
    cat > "$WORK/compose/compose.test.yaml" <<EOF
services:
  colony-nexus:
    ports: !override
      - "127.0.0.1:$GAME:$GAME/tcp"
      - "127.0.0.1:$API:$API/tcp"
    extra_hosts:
      - "global.knappe0.games:127.0.0.1"
    volumes:
      - "$RWT_ZIP:/import/rwt.zip:ro"
EOF
    dc() { docker compose -p "$RUN" -f "$WORK/compose/compose.yaml" -f "$WORK/compose/compose.test.yaml" "$@"; }
    check "compose.yaml and .env.example are valid" dc config -q
    dc up -d >/dev/null 2>&1
    expect_healthy "$RUN-compose" "$FIRST" "docker compose up sets the server up and it turns healthy"
    check "compose publishes the game port" bash -c "exec 3<>/dev/tcp/127.0.0.1/$GAME"
    check "compose publishes the Colony Nexus port" bash -c "exec 3<>/dev/tcp/127.0.0.1/$API"
    check "a Colony Nexus client hello through the published port gets the server's answer" python3 "$HERE/kmh-hello.py" 127.0.0.1 "$API"
    check "the compose container drops every capability" [ "$(docker inspect -f '{{.HostConfig.CapDrop}}' "$RUN-compose")" = "[ALL]" ]
    check "the compose container is not privileged" [ "$(docker inspect -f '{{.HostConfig.Privileged}}' "$RUN-compose")" = false ]
    t0=$SECONDS
    dc stop >"$WORK/compose-stop.txt" 2>&1 || true
    echo "   stopped in $((SECONDS - t0)) s, exit code $(docker inspect -f '{{.State.ExitCode}}' "$RUN-compose")"
    compose_stopped() { said "$RUN-compose" "Shutdown complete" || { masked < "$WORK/compose-stop.txt"; docker logs --tail 40 "$RUN-compose" 2>&1 | masked; return 1; }; }
    check "docker compose stop shuts the server down cleanly" compose_stopped
    dc up -d >/dev/null 2>&1
    expect_healthy "$RUN-compose" 600 "docker compose up starts it again"
fi

echo
echo "NOT COVERED HERE: a RimWorld client logging in and playing (needs the game); the hello above is the protocol's first step."
echo "passed $passed, failed $failed"
[ "$failed" -eq 0 ]
