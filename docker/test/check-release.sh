#!/usr/bin/env bash
# Checks a Colony Nexus release's own files before anything is built from them: each is listed once in SHA256SUMS and
# matches it, the Linux setup script pins the package, and the package carries its version, its documents and the
# RimWorld Together pins in fixtures.env. Prints version=, build=, package= and package_sha256= lines.
#
#   check-release.sh <folder with the release files> <version, for example 1.4.0>
set -euo pipefail
shopt -s inherit_errexit

dist="$1" version="$2"
here="$(cd "$(dirname "$0")" && pwd)"
# shellcheck source=fixtures.env
source "$here/fixtures.env"
fail() { echo "::error::$*" >&2; exit 1; }

[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?$ ]] || fail "'$version' is not a version like 1.4.0 or 1.3.1.2."
pkg="KMH-ColonyNexus-ServerAddon-v${version}-linux-x64-selfcontained.zip"
win="KMH-ColonyNexus-ServerAddon-v${version}-win-x64-selfcontained.zip"
cd "$dist"

for f in "$pkg" "$win" colony-nexus-setup.sh Colony-Nexus-Server-Setup.exe; do
    n="$(grep -cE "^[0-9a-f]{64} [ *]${f//./\\.}\$" SHA256SUMS || true)"
    [ "$n" = 1 ] || fail "SHA256SUMS lists $f $n times."
    grep -E "^[0-9a-f]{64} [ *]${f//./\\.}\$" SHA256SUMS | sha256sum -c - >&2
done

sha="$(sha256sum "$pkg" | cut -d' ' -f1)"
grep -q "^PACKAGE_SHA256='${sha}'\$" colony-nexus-setup.sh || fail "colony-nexus-setup.sh does not pin $pkg."

dll="$(mktemp)"
unzip -p "$pkg" KMHServerAddon.dll > "$dll"
full="$(strings -n 8 "$dll" | grep -m1 -oE "^${version//./\\.}\+rel-[0-9]+\$" || true)"
[ -n "$full" ] || fail "$pkg does not carry version $version."
for doc in PRIVACY.md SECURITY.md LICENSE REUSE-MANIFEST.md THIRD-PARTY-NOTICES.txt; do
    unzip -l "$pkg" "$doc" >/dev/null || fail "$pkg has no $doc."
done
# The tests download these RimWorld Together files; the package must be pinned to the same ones.
pins="$(strings -e l -n 64 "$dll")"
for pin in "$RWT_SHA256" "$RWT_WIN_SHA256" "$OLD_RWT_SHA256"; do
    grep -qF "$pin" <<<"$pins" || fail "the package does not pin the RimWorld Together file $pin named in fixtures.env."
done
rm -f "$dll"

echo "version=$version"
echo "build=${full#*+}"
echo "package=$pkg"
echo "package_sha256=$sha"
