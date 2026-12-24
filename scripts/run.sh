#!/usr/bin/env bash
# Starts the server from the repository root (config.txt/items.txt/player.dat live there).
# Extra arguments are forwarded, e.g.:  scripts/run.sh --port 10002
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

exec dotnet run --project "$ROOT/PixelWorldsServer2/PixelWorldsServer2.csproj" -c Release -- --root "$ROOT" "$@"
