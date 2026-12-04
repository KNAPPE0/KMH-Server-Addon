#!/bin/sh
# Zips carry no execute bits: this restores them, then starts the setup wizard (sh setup.sh or bash setup.sh).
set -eu
cd "$(dirname "$0")"
chmod +x KMHServerAddon 2>/dev/null || true
chmod +x createdump 2>/dev/null || true
exec ./KMHServerAddon setup "$@"
