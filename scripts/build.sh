#!/usr/bin/env bash
# Release build of the whole solution (.NET 10 SDK required).
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

echo "== dotnet --version =="
dotnet --version

echo
echo "== restore =="
dotnet restore PixelWorldsServer2.sln

echo
echo "== build (Release) =="
dotnet build PixelWorldsServer2.sln -c Release --no-restore -warnaserror

echo
echo "Release build finished without warnings."
