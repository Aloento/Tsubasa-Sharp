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
staging=""
backup=""
installed=0
succeeded=0
had_current=0
previous_current=""
cleanup() {
  local status=$?
  if [ -n "${staging:-}" ] && [ -d "$staging" ]; then rm -rf -- "$staging" || true; fi
  if [ "$installed" -eq 1 ] && [ "$succeeded" -ne 1 ]; then
    # The payload swap completed but a later launcher/desktop-entry step failed or was interrupted.
    # Put back the prior version (or remove the incomplete fresh install) and its current link.
    if [ -n "${backup:-}" ] && [ -e "$backup/old" ]; then
      rm -rf -- "$dest" || true
      mv -- "$backup/old" "$dest" || echo "$SELF: could not restore the previous payload; kept $backup" >&2
    else
      rm -rf -- "$dest" || true
    fi
    if [ "$had_current" -eq 1 ]; then ln -sfn -- "$previous_current" "$current" || true; else rm -f -- "$current" || true; fi
  fi
  if [ -n "${backup:-}" ] && [ -d "$backup" ]; then
    if [ "$succeeded" -eq 1 ] || [ ! -e "$backup/old" ]; then
      rm -rf -- "$backup" || true
    fi
  fi
  return "$status"
}
trap cleanup EXIT

if [ -e "$current" ] && [ ! -L "$current" ]; then
  echo "$SELF: $current exists and is not a symlink; refusing to replace it" >&2
  exit 1
fi
if [ -L "$current" ]; then
  previous_current=$(readlink "$current" || true)
  if [ -n "$previous_current" ]; then had_current=1; fi
fi
if [ -L "$dest" ] || { [ -e "$dest" ] && [ ! -d "$dest" ]; }; then
  echo "$SELF: $dest exists and is not a plain directory; refusing to replace it" >&2
  exit 1
fi
# Stage the complete payload tree (nested directories, assets and dotfiles
# included), then replace any prior directory for the same version. Copying
# over an existing tree would leave files that were removed from this release.
staging=$(mktemp -d "$client_root/.install-$version.XXXXXX")
cp -Rp "$SCRIPT_DIR"/. "$staging"/
chmod 0755 "$staging/$APP_BIN"
if [ -e "$dest" ]; then
  backup=$(mktemp -d "$client_root/.previous-$version.XXXXXX")
  mv -- "$dest" "$backup/old"
fi
mv -- "$staging" "$dest"
staging=""
installed=1
cp -p "$SCRIPT_DIR/uninstall.sh" "$client_root/uninstall.sh"
chmod 0755 "$client_root/uninstall.sh"
cp -p "$SCRIPT_DIR/install.sh" "$client_root/install.sh"
chmod 0755 "$client_root/install.sh"
ln -sfn "$version" "$current"

wrapper="$BIN_DIR/$WRAPPER_NAME"
mkdir -p "$BIN_DIR"
printf '#!/usr/bin/env bash\nexec %q "$@"\n' "$current/$APP_BIN" > "$wrapper"
chmod 0755 "$wrapper"

# Escape a value for the desktop-entry string layer (general escapes).
desktop_string_escape() {
  local value=$1 out='' i ch
  for ((i = 0; i < ${#value}; i++)); do
    ch=${value:i:1}
    case "$ch" in
      $'\\') out+='\\' ;;
      $'\n') out+='\n' ;;
      $'\r') out+='\r' ;;
      $'\t') out+='\t' ;;
      *) out+=$ch ;;
    esac
  done
  printf '%s' "$out"
}

# Quote one Exec argument per the Desktop Entry Specification: double-quote
# it, escape double quote/backtick/dollar/backslash for the Exec parser, then
# apply the general string escape layer (so e.g. a literal backslash becomes
# four backslashes in the file). Literal percent signs are doubled.
desktop_exec_arg() {
  local value=$1 out='' i ch
  for ((i = 0; i < ${#value}; i++)); do
    ch=${value:i:1}
    case "$ch" in
      $'\\') out+='\\\\' ;;
      '"') out+='\\"' ;;
      '`') out+='\\`' ;;
      '$') out+='\\$' ;;
      '%') out+='%%' ;;
      $'\n') out+='\n' ;;
      $'\r') out+='\r' ;;
      $'\t') out+='\t' ;;
      *) out+=$ch ;;
    esac
  done
  printf '"%s"' "$out"
}

if [ "$desktop_entry" -eq 1 ]; then
  mkdir -p "$APPS_DIR"
  icon="$dest/Assets/logo.png"
  exec_arg=$(desktop_exec_arg "$wrapper")
  {
    printf "%s\n" "[Desktop Entry]" "Type=Application" "Name=Tsubasa-Sharp" "Comment=Tsubasa-Sharp desktop client" "Exec=$exec_arg" "Terminal=false" "Categories=Network;Utility;"
    if [ -f "$icon" ]; then printf 'Icon=%s\n' "$(desktop_string_escape "$icon")"; fi
  } > "$DESKTOP_FILE"
  chmod 0644 "$DESKTOP_FILE"
  echo "Desktop entry: $DESKTOP_FILE"
fi

echo "Installed Tsubasa-Sharp desktop client $version"
echo "  payload: $dest"
echo "  launcher: $wrapper"
echo "Next steps:"
printf '  1. Run: %q   (or start Tsubasa-Sharp from the application menu)\n' "$wrapper"
printf '  2. Ensure %q is on PATH for the command line launcher.\n' "$BIN_DIR"
printf '  3. Uninstall: bash %q --prefix %q --bin-dir %q\n' "$client_root/uninstall.sh" "$PREFIX" "$BIN_DIR"
echo "The server is installed separately from the server archive; this script never starts the app."
succeeded=1
