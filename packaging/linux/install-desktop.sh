#!/usr/bin/env bash
# Tsubasa-Sharp Linux desktop client installer (per-user, no sudo).
# Installs the versioned desktop payload under the XDG data directory, creates
# a launcher wrapper plus a desktop entry, verifies SHA256SUMS by default, and
# never starts the app. Uninstall with the bundled uninstall.sh or --uninstall.
set -euo pipefail
umask 022

SELF=${0##*/}
SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
APP_BIN=TsubasaSharp.App.Avalonia
DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}
PREFIX=$DATA_HOME/tsubasa-sharp
BIN_DIR=$HOME/.local/bin
APPS_DIR=$DATA_HOME/applications
DESKTOP_FILE=$APPS_DIR/tsubasa-sharp.desktop
WRAPPER_NAME=tsubasa-sharp-client
verify=1
desktop_entry=1

usage() {
  cat <<EOF
Usage: ./install.sh [--prefix DIR] [--bin-dir DIR] [--no-desktop-entry] [--skip-verify]

Installs the Tsubasa-Sharp desktop client staged next to this script:
  PREFIX/client/<version>/     desktop payload (self-contained)
  PREFIX/client/current        symlink to the installed version
  BIN_DIR/tsubasa-sharp-client launcher wrapper
  APPS_DIR/tsubasa-sharp.desktop  desktop menu entry

Defaults: PREFIX=\${XDG_DATA_HOME:-\$HOME/.local/share}/tsubasa-sharp,
          BIN_DIR=\$HOME/.local/bin, APPS_DIR=\${XDG_DATA_HOME:-\$HOME/.local/share}/applications.
--skip-verify is for local development builds only; never use it for a release archive.
The script does not start the app and needs no root privileges. The server
installer is a different script inside the server archive (tsubasa-sharp-<v>-linux-<arch>.tar.gz).
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --prefix) [ "$#" -ge 2 ] || { echo "$SELF: --prefix needs a directory" >&2; exit 2; }; PREFIX="$2"; shift 2 ;;
    --prefix=*) PREFIX="${1#--prefix=}"; shift ;;
    --bin-dir) [ "$#" -ge 2 ] || { echo "$SELF: --bin-dir needs a directory" >&2; exit 2; }; BIN_DIR="$2"; shift 2 ;;
    --bin-dir=*) BIN_DIR="${1#--bin-dir=}"; shift ;;
    --no-desktop-entry) desktop_entry=0; shift ;;
    --skip-verify) verify=0; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "$SELF: unknown option: $1 (try --help)" >&2; exit 2 ;;
  esac
done

case "$PREFIX" in /*) ;; *) echo "$SELF: --prefix must be an absolute path" >&2; exit 2 ;; esac
[ "$PREFIX" != "/" ] || { echo "$SELF: refusing to use / as prefix" >&2; exit 2; }

for required in VERSION SHA256SUMS "$APP_BIN" install.sh uninstall.sh; do
  if [ ! -f "$SCRIPT_DIR/$required" ]; then
    echo "$SELF: bundle is missing $required (extract the complete Linux client archive)" >&2
    exit 1
  fi
done

if [ "$verify" -eq 1 ]; then
  command -v sha256sum >/dev/null 2>&1 || { echo "$SELF: sha256sum is required (or pass --skip-verify)" >&2; exit 1; }
  echo "Verifying SHA256SUMS..."
  (cd "$SCRIPT_DIR" && sha256sum -c SHA256SUMS)
else
  echo "Warning: skipping SHA256SUMS verification (--skip-verify)" >&2
fi

version=$(tr -d "\r\n" < "$SCRIPT_DIR/VERSION")
[ -n "$version" ] || { echo "$SELF: VERSION is empty" >&2; exit 1; }
case "$version" in *[!0-9A-Za-z.+-]*) echo "$SELF: VERSION contains unsafe characters" >&2; exit 1 ;; esac

client_root="$PREFIX/client"
dest="$client_root/$version"
current="$client_root/current"
mkdir -p "$client_root" "$BIN_DIR"

if [ -e "$current" ] && [ ! -L "$current" ]; then
  echo "$SELF: $current exists and is not a symlink; refusing to replace it" >&2
  exit 1
fi
if [ -e "$dest" ] && [ ! -d "$dest" ]; then
  echo "$SELF: $dest exists and is not a directory" >&2
  exit 1
fi
mkdir -p "$dest"
for item in "$SCRIPT_DIR"/*; do
  [ -f "$item" ] || continue
  base=${item##*/}
  case "$base" in install.sh|uninstall.sh) ;; *) cp -p "$item" "$dest/$base" ;; esac
done
chmod 0755 "$dest/$APP_BIN"
cp -p "$SCRIPT_DIR/uninstall.sh" "$client_root/uninstall.sh"
chmod 0755 "$client_root/uninstall.sh"
cp -p "$SCRIPT_DIR/install.sh" "$client_root/install.sh"
chmod 0755 "$client_root/install.sh"
ln -sfn "$version" "$current"

wrapper="$BIN_DIR/$WRAPPER_NAME"
mkdir -p "$BIN_DIR"
cat > "$wrapper" <<EOF
#!/usr/bin/env bash
exec "$current/$APP_BIN" "\$@"
EOF
chmod 0755 "$wrapper"

if [ "$desktop_entry" -eq 1 ]; then
  mkdir -p "$APPS_DIR"
  icon="$current/Assets/logo.png"
  {
    printf "%s\n" "[Desktop Entry]" "Type=Application" "Name=Tsubasa-Sharp" "Comment=Tsubasa-Sharp desktop client" "Exec=$wrapper" "Terminal=false" "Categories=Network;Utility;"
    if [ -f "$icon" ]; then printf "%s\n" "Icon=$icon"; fi
  } > "$DESKTOP_FILE"
  chmod 0644 "$DESKTOP_FILE"
  echo "Desktop entry: $DESKTOP_FILE"
fi

echo "Installed Tsubasa-Sharp desktop client $version"
echo "  payload: $dest"
echo "  launcher: $wrapper"
echo "Next steps:"
echo "  1. Run: $wrapper   (or start Tsubasa-Sharp from the application menu)"
echo "  2. Ensure $BIN_DIR is on PATH for the command line launcher."
echo "  3. Uninstall: bash $client_root/uninstall.sh"
echo "The server is installed separately from the server archive; this script never starts the app."
