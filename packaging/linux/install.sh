#!/usr/bin/env bash
# Tsubasa-Sharp Linux server installer.
#
# Installs the staged NativeAOT binary, its command symlink, a copy of the
# uninstaller and the hardened systemd unit. It never enables/starts the
# service and never edits firewall rules. --root DIR installs into a test prefix
# and never touches the host (no root check, no systemctl).

set -euo pipefail
umask 022

SELF=${0##*/}
SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)

BINARY_NAME=tsubasa-sharp
SERVICE_NAME=tsubasa-sharp.service
BIN_DIR_REL=/usr/local/lib/tsubasa-sharp
BIN_REL=/usr/local/lib/tsubasa-sharp/tsubasa-sharp
UNINSTALL_REL=/usr/local/lib/tsubasa-sharp/uninstall.sh
LINK_REL=/usr/local/bin/tsubasa-sharp
UNIT_REL=/etc/systemd/system/tsubasa-sharp.service
CONFIG_DIR_REL=/etc/tsubasa-sharp
CONFIG_FILE_REL=/etc/tsubasa-sharp/server.json

die() { printf '%s: error: %s\n' "$SELF" "$*" >&2; exit 1; }
warn() { printf '%s: warning: %s\n' "$SELF" "$*" >&2; }
say() { printf '%s: %s\n' "$SELF" "$*"; }

usage() {
  cat <<'EOF'
Usage: sudo ./install.sh [--root DIR] [--skip-verify]

Installs the Tsubasa-Sharp Linux server package staged next to this script:
  /usr/local/lib/tsubasa-sharp/tsubasa-sharp       (0755, installed atomically)
  /usr/local/bin/tsubasa-sharp                    (symlink to the binary)
  /usr/local/lib/tsubasa-sharp/uninstall.sh       (0755, uninstaller copy)
  /etc/systemd/system/tsubasa-sharp.service       (0644)
  /etc/tsubasa-sharp/                             (0700 directory, if missing)
Existing configuration and other files are preserved. The service is NOT
enabled or started, and no firewall rules are changed. systemctl daemon-reload
is run only in a live install when systemctl is available.

Options:
  --root DIR     Install under DIR as a test prefix. No root check and no
                 systemctl call; nothing outside DIR is modified. When the host
                 cannot create symlinks, test prefix mode uses a hard link at
                 the command-link path instead; that fallback never runs live.
  --skip-verify  Skip SHA-256 verification of tsubasa-sharp. For local
                 development builds only; never use for a release archive.
  -h, --help     Show this help.

The package requires a SHA256SUMS file containing an entry for tsubasa-sharp.
EOF
}

ROOT_PREFIX=""
ROOT_GIVEN=0
SKIP_VERIFY=0
while (($# > 0)); do
  case "$1" in
    --root)
      (($# >= 2)) || die "--root requires a directory"
      ((ROOT_GIVEN == 0)) || die "--root may be given only once"
      ROOT_PREFIX=$2
      ROOT_GIVEN=1
      shift 2
      ;;
    --root=*)
      ((ROOT_GIVEN == 0)) || die "--root may be given only once"
      ROOT_PREFIX=${1#--root=}
      ROOT_GIVEN=1
      shift
      ;;
    --skip-verify)
      SKIP_VERIFY=1
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    --)
      shift
      (($# == 0)) || die "unexpected argument: $1"
      ;;
    -*) die "unknown option: $1 (try --help)" ;;
    *) die "unexpected argument: $1 (try --help)" ;;
  esac
done

if ((ROOT_GIVEN)); then
  [[ -n "$ROOT_PREFIX" ]] || die "--root requires a non-empty directory"
  mkdir -p -- "$ROOT_PREFIX" || die "could not create --root directory: $ROOT_PREFIX"
  [[ -d "$ROOT_PREFIX" ]] || die "--root is not a directory: $ROOT_PREFIX"
  ROOT_PREFIX=$(cd -- "$ROOT_PREFIX" && pwd -P) || die "could not resolve --root directory"
  # Compare against the resolved filesystem root, not only the literal slash:
  # emulation environments can map / to a non-root canonical path.
  SYSTEM_ROOT=$(cd -- / && pwd -P) || SYSTEM_ROOT=/
  if [[ "$ROOT_PREFIX" == "/" || "$ROOT_PREFIX" == "$SYSTEM_ROOT" ]]; then
    die "--root / is not a test prefix; use a separate directory (run without --root for the live system)"
  fi
fi

BIN_DIR="${ROOT_PREFIX}${BIN_DIR_REL}"
BIN_PATH="${ROOT_PREFIX}${BIN_REL}"
UNINSTALL_PATH="${ROOT_PREFIX}${UNINSTALL_REL}"
LINK_PATH="${ROOT_PREFIX}${LINK_REL}"
UNIT_PATH="${ROOT_PREFIX}${UNIT_REL}"
CONFIG_DIR="${ROOT_PREFIX}${CONFIG_DIR_REL}"
CONFIG_FILE="${ROOT_PREFIX}${CONFIG_FILE_REL}"

IS_ROOT=0
if [[ "$(id -u)" -eq 0 ]]; then
  IS_ROOT=1
fi
if ((ROOT_GIVEN)); then
  say "--root test prefix: $ROOT_PREFIX (host root/Linux checks, systemctl and firewall are not touched)"
else
  [[ "$(uname -s)" == "Linux" ]] || die "live installs require Linux; use --root DIR only for sandboxed layout tests"
  ((IS_ROOT == 1)) || die "live installs must run as root (use sudo ./install.sh); --root DIR is for tests only"
fi

HOST_ARCH=$(uname -m)
case "$HOST_ARCH" in
  x86_64|amd64) TARGET_RID=linux-x64 ;;
  aarch64|arm64) TARGET_RID=linux-arm64 ;;
  *) die "unsupported architecture '$HOST_ARCH': Linux x64 (x86_64) or arm64 (aarch64) is required" ;;
esac
say "Target architecture: $TARGET_RID (host $HOST_ARCH)"

SRC_BIN="$SCRIPT_DIR/$BINARY_NAME"
SRC_UNIT="$SCRIPT_DIR/$SERVICE_NAME"
SRC_UNINSTALL="$SCRIPT_DIR/uninstall.sh"
SRC_SUMS="$SCRIPT_DIR/SHA256SUMS"
[[ -f "$SRC_BIN" ]] || die "staged binary not found next to install.sh: $SRC_BIN"
[[ -s "$SRC_BIN" ]] || die "staged binary is empty: $SRC_BIN"
[[ -x "$SRC_BIN" ]] || die "staged binary is not executable: $SRC_BIN"
[[ -f "$SRC_UNIT" ]] || die "systemd unit not found next to install.sh: $SRC_UNIT"
[[ -f "$SRC_UNINSTALL" ]] || die "uninstall.sh not found next to install.sh: $SRC_UNINSTALL"

sha256_of() {
  local file=$1
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum -- "$file" | awk '{print $1}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 -- "$file" | awk '{print $1}'
  elif command -v openssl >/dev/null 2>&1; then
    openssl dgst -sha256 < "$file" | awk '{print $NF}'
  else
    return 127
  fi
}

verify_binary() {
  local expected actual rc
  if ((SKIP_VERIFY)); then
    warn "--skip-verify: SHA-256 verification skipped; local development builds only, never for a release"
    return 0
  fi
  [[ -e "$SRC_SUMS" ]] || die "SHA256SUMS not found next to install.sh; refusing to install an unverified binary (local dev builds may pass --skip-verify)"
  [[ -f "$SRC_SUMS" && -r "$SRC_SUMS" ]] || die "SHA256SUMS is not a readable regular file: $SRC_SUMS"
  set +e
  expected=$(
    LC_ALL=C awk -v name="$BINARY_NAME" '
      { sub(/\r$/, "") }
      /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
      {
        hash = tolower($1)
        path = $2
        sub(/^\*/, "", path)
        sub(/^\.\//, "", path)
        if (path == name) { count++; value = hash }
      }
      END {
        if (count == 0) exit 2
        if (count > 1) exit 3
        print value
      }
    ' "$SRC_SUMS"
  )
  rc=$?
  set -e
  case "$rc" in
    0) ;;
    2) die "SHA256SUMS has no entry for '$BINARY_NAME'; refusing to install an unverified binary" ;;
    3) die "SHA256SUMS lists '$BINARY_NAME' more than once; refusing ambiguous checksums" ;;
    *) die "could not read SHA256SUMS: $SRC_SUMS" ;;
  esac
  [[ "$expected" =~ ^[0-9a-f]{64}$ ]] || die "SHA256SUMS entry for '$BINARY_NAME' is not a 64-digit hex SHA-256 value"
  actual=$(sha256_of "$SRC_BIN") || {
    rc=$?
    if ((rc == 127)); then die "no SHA-256 tool found (need sha256sum, shasum or openssl)"; fi
    die "could not compute SHA-256 of $SRC_BIN"
  }
  actual=$(printf '%s' "$actual" | tr '[:upper:]' '[:lower:]')
  [[ "$actual" == "$expected" ]] || die "SHA-256 mismatch for '$BINARY_NAME'; refusing to install (archive may be corrupt or modified)"
  say "SHA-256 verified: $BINARY_NAME"
}

verify_binary

TMP_SUFFIX=".installer-tmp.$$"
cleanup() {
  rm -f -- "${BIN_PATH}${TMP_SUFFIX}" "${UNINSTALL_PATH}${TMP_SUFFIX}" "${UNIT_PATH}${TMP_SUFFIX}" "${LINK_PATH}${TMP_SUFFIX}" 2>/dev/null || true
}
trap cleanup EXIT

INSTALL_OWNER=()
if ((IS_ROOT == 1)); then
  INSTALL_OWNER=(-o root -g root)
fi

# Parent directories only: existing system directories keep their own modes.
mkdir -p -- "${ROOT_PREFIX}/usr/local/lib" "${ROOT_PREFIX}/usr/local/bin" "${ROOT_PREFIX}/etc/systemd/system"
install -d "${INSTALL_OWNER[@]}" -m 0755 -- "$BIN_DIR"
install -d "${INSTALL_OWNER[@]}" -m 0700 -- "$CONFIG_DIR"
chmod 0700 "$CONFIG_DIR"
if ((IS_ROOT == 1)); then
  chown root:root -- "$CONFIG_DIR" || die "could not set root ownership on $CONFIG_DIR_REL"
fi
if [[ -f "$CONFIG_FILE" ]]; then
  say "Existing configuration kept: $CONFIG_FILE_REL (not modified)"
else
  say "Configuration directory ready: $CONFIG_DIR_REL (0700); create the config later with setup server"
fi

install_atomic() {
  local mode=$1 src=$2 dest=$3 tmp
  tmp="${dest}${TMP_SUFFIX}"
  rm -f -- "$tmp"
  install "${INSTALL_OWNER[@]}" -m "$mode" -- "$src" "$tmp"
  mv -fT -- "$tmp" "$dest"
}

install_symlink() {
  local tmp="${LINK_PATH}${TMP_SUFFIX}"
  [[ ! -d "$LINK_PATH" || -L "$LINK_PATH" ]] || die "$LINK_REL is a directory; refusing to replace it"
  rm -f -- "$tmp"
  if ln -s -- "$BIN_REL" "$tmp" 2>/dev/null; then
    mv -fT -- "$tmp" "$LINK_PATH"
    say "Linked command: $LINK_REL -> $BIN_REL"
    return 0
  fi
  # Test-prefix only: unprivileged Windows hosts may refuse symlinks. A hard
  # link keeps the sandbox usable; a live install must have a real symlink.
  if ((ROOT_GIVEN)) && ln -- "$BIN_PATH" "$tmp" 2>/dev/null; then
    warn "test prefix: this host cannot create symbolic links; used a hard link at $LINK_REL instead"
    mv -fT -- "$tmp" "$LINK_PATH"
    return 0
  fi
  die "could not create symlink $LINK_REL -> $BIN_REL"
}

install_atomic 0755 "$SRC_BIN" "$BIN_PATH"
say "Installed binary: $BIN_REL (0755)"
install_symlink
install_atomic 0644 "$SRC_UNIT" "$UNIT_PATH"
say "Installed unit: $UNIT_REL (0644)"
install_atomic 0755 "$SRC_UNINSTALL" "$UNINSTALL_PATH"
say "Installed uninstaller: $UNINSTALL_REL (0755)"

if ((ROOT_GIVEN)); then
  say "Test prefix install complete; no host systemctl was called and no host service, firewall or configuration was touched"
else
  if command -v systemctl >/dev/null 2>&1; then
    if systemctl daemon-reload; then
      say "systemd unit cache reloaded"
    else
      warn "systemctl daemon-reload failed; run 'sudo systemctl daemon-reload' manually"
    fi
  else
    warn "systemctl not found; run 'systemctl daemon-reload' after systemd is available"
  fi
fi

if ((ROOT_GIVEN)); then
  cat <<'EOF'
For a real installation, the manual next steps are:
  sudo tsubasa-sharp setup server --port 443
  sudo systemctl enable --now tsubasa-sharp.service
  sudo journalctl -u tsubasa-sharp.service -f
(Nothing was enabled, started, or opened in the firewall.)
EOF
else
  cat <<'EOF'
Next steps (manual; the installer did not enable or start anything and changed no firewall rules):
  1. Create the config and share URI:
       sudo tsubasa-sharp setup server --port 443
     For remote clients add --listen 0.0.0.0:443 (or --listen '[::]:443') and
     --host <public-host-or-ip> so the share URI advertises the right endpoint.
     setup server writes /etc/tsubasa-sharp/server.json (0600) and prints a
     share URI containing the server password; keep it private.
  2. Enable and start the relay service when ready:
       sudo systemctl enable --now tsubasa-sharp.service
  3. Check it and follow logs:
       sudo systemctl status tsubasa-sharp.service
       sudo journalctl -u tsubasa-sharp.service -f
       sudo tsubasa-sharp status --json
No firewall rules were changed. If clients connect from other hosts, allow the
UDP port you chose (for example 443/udp) yourself.
EOF
fi
