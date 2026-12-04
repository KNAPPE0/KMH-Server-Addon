#!/usr/bin/env bash
# Colony Nexus server setup for Linux: downloads the server package, checks it against the checksum pinned below,
# and hands it to the setup wizard, which creates a new server or backs up and updates an existing one.
#
#   bash colony-nexus-setup.sh [--dir <folder>] [--package <zip>] [--answers <file>] [--rwt-zip <zip>] [--yes]
set -euo pipefail

VERSION='__VERSION__'
PACKAGE_NAME="KMH-ColonyNexus-ServerAddon-v${VERSION}-linux-x64-selfcontained.zip"
PACKAGE_URL="__BASE_URL__/v${VERSION}/${PACKAGE_NAME}"
PACKAGE_SHA256='__SHA256_LINUX__'

target="${HOME}/colony-nexus-server"
package=""
wizard=()

say()  { echo "[setup] $*"; }
stop() { echo; echo "[setup] $*" >&2; echo "[setup] Nothing in your server folder was deleted." >&2; exit 1; }
full() { echo "$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"; }

while [ $# -gt 0 ]; do
    case "$1" in
        --dir)     [ $# -ge 2 ] || stop "--dir needs a folder"; target="$2"; shift 2 ;;
        --package) [ $# -ge 2 ] || stop "--package needs a zip"; package="$2"; shift 2 ;;
        --answers) [ -f "${2:-}" ] || stop "--answers needs an existing file"; wizard+=(--answers "$(full "$2")"); shift 2 ;;
        --rwt-zip) [ -f "${2:-}" ] || stop "--rwt-zip needs an existing file"; wizard+=(--rwt-zip "$(full "$2")"); shift 2 ;;
        --yes)     wizard+=(--yes); shift ;;
        -h|--help)
            echo "Usage: bash colony-nexus-setup.sh [--dir <server folder>] [--package <zip>] [--answers <file>] [--rwt-zip <zip>] [--yes]"
            echo "  --dir      where the server lives (default: ${HOME}/colony-nexus-server)"
            echo "  --package  use a ${PACKAGE_NAME} you already downloaded (it must match the pinned checksum)"
            echo "  --answers  a JSON file with the wizard's answers (setup-answers.example.json in the package)"
            echo "  --rwt-zip  a RimWorld Together server zip you already downloaded (the wizard checks it)"
            echo "  --yes      take the default for every question the answers file leaves out"
            exit 0 ;;
        *) stop "unknown option '$1' (try --help)" ;;
    esac
done

echo
echo "Colony Nexus ${VERSION} server setup"
echo

[ "$(uname -s)" = "Linux" ] || stop "This script is for Linux. On Windows use colony-nexus-setup.ps1."
case "$(uname -m)" in
    x86_64|amd64) ;;
    *) stop "This computer is $(uname -m). This setup supports 64-bit Intel/AMD (x86_64) computers, the only ones it is tested on. On other hardware, set up by hand: see 'Manual setup' in SETUP.txt." ;;
esac

command -v sha256sum >/dev/null 2>&1 || stop "This needs 'sha256sum'. Install it (for example: sudo apt install coreutils), then run this again."
# Minimal Debian images have no unzip, but python3's standard zipfile module unpacks the same archive.
if command -v unzip >/dev/null 2>&1; then
    extract() { unzip -q -o "$1" -d "$2"; }
elif command -v python3 >/dev/null 2>&1; then
    extract() { python3 -I -c 'import sys, zipfile; zipfile.ZipFile(sys.argv[1]).extractall(sys.argv[2])' "$1" "$2"; }
else
    stop "This needs 'unzip' (or python3) to unpack the package. Install it (for example: sudo apt install unzip), then run this again."
fi
if ! ls /usr/lib/x86_64-linux-gnu/libicuuc.so.* /usr/lib64/libicuuc.so.* /usr/lib/libicuuc.so.* >/dev/null 2>&1; then
    say "warning: no ICU library found (libicuuc). The server needs it; on Debian/Ubuntu: sudo apt install libicu-dev"
fi
[ "$(id -u)" -ne 0 ] || say "note: running as root - the server files will belong to root. A normal user account is safer."

# The wizard decides between a new server and an update; this only refuses a folder that is clearly something else.
mkdir -p "$target"
target="$(cd "$target" && pwd)"
if [ -n "$(ls -A "$target")" ]; then
    known=0
    for n in KMHServerAddon RTServer Configs KMH-Data KMH-Data-Backups .colony-nexus-setup.json; do [ -e "$target/$n" ] && known=1; done
    [ "$known" -eq 1 ] || stop "$target is not empty and holds no server. Choose an empty or new folder with --dir, or the folder of an existing server to update it."
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# Checked and unpacked from a copy in this run's own private folder, so nothing can swap it in between.
zip="$work/$PACKAGE_NAME"
if [ -n "$package" ]; then
    [ -f "$package" ] || stop "No file at $package."
    say "using $(full "$package")"
    cp "$package" "$zip" || stop "Could not copy $package."
else
    say "downloading $PACKAGE_NAME (about 45 MB) from $PACKAGE_URL"
    if command -v curl >/dev/null 2>&1; then
        curl -fL --retry 3 --proto '=https' -o "$zip.part" "$PACKAGE_URL" || stop "The download failed. Check the internet connection and run this again."
    elif command -v wget >/dev/null 2>&1; then
        wget -q --https-only -O "$zip.part" "$PACKAGE_URL" || stop "The download failed. Check the internet connection and run this again."
    else
        stop "This needs curl or wget to download. Install one (for example: sudo apt install curl), or pass --package."
    fi
    mv "$zip.part" "$zip"
fi

got="$(sha256sum "$zip" | cut -d' ' -f1)"
if [ "$got" != "$PACKAGE_SHA256" ]; then
    rm -f "$zip"
    stop "The package does not match the checksum published with Colony Nexus ${VERSION} (got $got). It was not unpacked."
fi
say "checksum verified ($got)"

# The wizard runs from a staging copy inside the server folder (not /tmp, which may be mounted noexec), so it can
# replace the server's own files.
staging="$target/KMH-Data-Backups/.setup/staging-v${VERSION}"
rm -rf "$staging"
mkdir -p "$staging"
extract "$zip" "$staging" || stop "Unpacking failed (disk full, or no permission to write in $target)."
chmod +x "$staging/KMHServerAddon"
set +e
# The wizard checks the package against the same pinned checksum itself before it changes anything.
"$staging/KMHServerAddon" setup install --dir "$target" --package "$zip" --sha256 "$PACKAGE_SHA256" ${wizard[@]+"${wizard[@]}"}
code=$?
rm -rf "$staging"
exit $code
