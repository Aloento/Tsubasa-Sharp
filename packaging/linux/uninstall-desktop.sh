#!/usr/bin/env bash
# Tsubasa-Sharp Linux desktop client uninstaller (per-user).
set -euo pipefail

SELF=${0##*/}
DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}
PREFIX=$DATA_HOME/tsubasa-sharp
BIN_DIR=$HOME/.local/bin
APPS_DIR=$DATA_HOME/applications

usage() {
  cat <<EOF
Usage: ./uninstall.sh [--prefix DIR] [--bin-dir DIR]

Removes the per-user desktop client installed by install.sh:
  PREFIX/client (all installed versions), BIN_DIR/tsubasa-sharp-client and
  APPS_DIR/tsubasa-sharp.desktop. Configuration, profiles and server files are not touched.
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --prefix) [ "$#" -ge 2 ] || { echo "$SELF: --prefix needs a directory" >&2; exit 2; }; PREFIX="$2"; shift 2 ;;
    --prefix=*) PREFIX="${1#--prefix=}"; shift ;;
    --bin-dir) [ "$#" -ge 2 ] || { echo "$SELF: --bin-dir needs a directory" >&2; exit 2; }; BIN_DIR="$2"; shift 2 ;;
    --bin-dir=*) BIN_DIR="${1#--bin-dir=}"; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "$SELF: unknown option: $1 (try --help)" >&2; exit 2 ;;
  esac
done

case "$PREFIX" in /*) ;; *) echo "$SELF: --prefix must be an absolute path" >&2; exit 2 ;; esac
if [ "$PREFIX" = "/" ] || [ "$PREFIX" = "$HOME" ] || [ "$PREFIX" = "$DATA_HOME" ]; then
  echo "$SELF: refusing to remove $PREFIX; pass the directory that contains client/" >&2
  exit 2
fi

rm -f "$BIN_DIR/tsubasa-sharp-client" "$APPS_DIR/tsubasa-sharp.desktop"
if [ -e "$PREFIX/client" ] || [ -L "$PREFIX/client" ]; then
  rm -rf -- "$PREFIX/client"
  echo "Removed $PREFIX/client"
else
  echo "Nothing to remove at $PREFIX/client"
fi
rmdir "$PREFIX" 2>/dev/null || true
echo "Uninstalled the Tsubasa-Sharp desktop client. Profiles and server files were not changed."
