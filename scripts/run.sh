#!/usr/bin/env bash
# Starts the server from the repository root (config.txt with the port lives there).
# The server moves into its build output folder on start, because that is where the Data
# folder is copied to; SaveData and log.txt are written next to the executable.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

exec dotnet run --project "$ROOT/PixelWorldsServer2/PixelWorldsServer2.csproj" -c Release -- "$@"
