#!/usr/bin/env bash
# Runs the unit + protocol integration test suite (no external test framework needed).
#   scripts/test.sh            run everything
#   scripts/test.sh /pay       only tests whose name contains "/pay"
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

exec dotnet run --project "$ROOT/tests/PixelWorldsServer2.Tests/PixelWorldsServer2.Tests.csproj" -c Release -- "$@"
