#!/usr/bin/env bash
# Builds the pinned gVisor TCP helper for the requested RIDs (default: all six).
# Requires Go 1.27.5. The module pins gvisor.dev/gvisor in native/gvisor-helper/go.mod.
# Usage: scripts/native/build-gvisor-helper.sh [win-x64 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
GO="${GO:-go}"
export GOTOOLCHAIN=local
SOURCE="$ROOT/native/gvisor-helper"

RIDS=("$@")
if [ ${#RIDS[@]} -eq 0 ]; then
  RIDS=(win-x64 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64)
fi

go_version="$("$GO" env GOVERSION)"
case "$go_version" in
  go1.27.5*) ;;
  *) echo "build-gvisor-helper: Go 1.27.5 is required, found $go_version" >&2; exit 1 ;;
esac

for rid in "${RIDS[@]}"; do
  case "$rid" in
    win-x64) goos=windows; goarch=amd64; name=gvisor-helper.exe ;;
    win-arm64) goos=windows; goarch=arm64; name=gvisor-helper.exe ;;
    linux-x64) goos=linux; goarch=amd64; name=gvisor-helper ;;
    linux-arm64) goos=linux; goarch=arm64; name=gvisor-helper ;;
    osx-x64) goos=darwin; goarch=amd64; name=gvisor-helper ;;
    osx-arm64) goos=darwin; goarch=arm64; name=gvisor-helper ;;
    *) echo "build-gvisor-helper: unknown RID $rid (expected win-x64, win-arm64, linux-x64, linux-arm64, osx-x64 or osx-arm64)" >&2; exit 2 ;;
  esac
  dest="$ROOT/native/$rid"
  mkdir -p "$dest"
  (cd "$SOURCE" && CGO_ENABLED=0 GOOS="$goos" GOARCH="$goarch" "$GO" build -trimpath -buildvcs=false -ldflags="-s -w -buildid=" -o "$dest/$name" .)
  echo "built native/$rid/$name"
done
