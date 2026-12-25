#!/usr/bin/env bash
# Tsubasa-Sharp Linux server uninstaller.
#
# Stops and disables the unit when systemd is available, removes installed
# files, and keeps /etc/tsubasa-sharp (it holds the server password) unless
# --purge is given. Never prints configuration contents. --root DIR works only
# inside a test prefix and never calls systemctl or touches the host.

set -euo pipefail
umask 022

SELF=${0##*/}

SERVICE_NAME=tsubasa-sharp.service
BIN_DIR_REL=/usr/local/lib/tsubasa-sharp
BIN_REL=/usr/local/lib/tsubasa-sharp/tsubasa-sharp
UNINSTALL_REL=/usr/local/lib/tsubasa-sharp/uninstall.sh
LINK_REL=/usr/local/bin/tsubasa-sharp
UNIT_REL=/etc/systemd/system/tsubasa-sharp.service
CONFIG_DIR_REL=/etc/tsubasa-sharp

die() { printf '%s: error: %s\n' "$SELF" "$*" >&2; exit 1; }
warn() { printf '%s: warning: %s\n' "$SELF" "$*" >&2; }
say() { printf '%s: %s\n' "$SELF" "$*"; }

usage() {
  cat <<'EOF'
Usage: sudo ./uninstall.sh [--purge] [--root DIR]

Removes the installed Tsubasa-Sharp Linux server files:
  /etc/systemd/system/tsubasa-sharp.service
  /usr/local/bin/tsubasa-sharp                 (only the installer-created link)
  /usr/local/lib/tsubasa-sharp/tsubasa-sharp
  /usr/local/lib/tsubasa-sharp/uninstall.sh
  /usr/local/lib/tsubasa-sharp/                (only when empty)

In a live install the unit is stopped and disabled first when systemctl is
available, followed by systemctl daemon-reload. Files are left alone if the
service cannot be stopped. Nothing is enabled, started or opened in a firewall.

By default /etc/tsubasa-sharp is KEPT because it holds the server configuration
and may contain the server password.
Options:
  --purge        Also delete the whole /etc/tsubasa-sharp directory. Refuses
                 to do so while the service is active (when systemctl is
                 available). Configuration written to a custom path with
                 'setup server --config PATH' is never removed by this script.
  --root DIR     Operate under DIR as a test prefix. No root check and no
                 systemctl call; nothing outside DIR is modified. A host
                 service is not consulted, so --purge acts only inside DIR.
  -h, --help     Show this help.

Runtime state under /run/tsubasa-sharp is managed by systemd and is not removed
here. Logs live in the journal, not in files created by this package.
EOF
}

PURGE=0
ROOT_PREFIX=""
ROOT_GIVEN=0
while (($# > 0)); do
  case "$1" in
    --purge)
      PURGE=1
      shift
      ;;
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
  [[ -d "$ROOT_PREFIX" ]] || die "--root directory does not exist: $ROOT_PREFIX"
  ROOT_PREFIX=$(cd -- "$ROOT_PREFIX" && pwd -P) || die "could not resolve --root directory"
  # Compare against the resolved filesystem root, not only the literal slash:
  # emulation environments can map / to a non-root canonical path.
  SYSTEM_ROOT=$(cd -- / && pwd -P) || SYSTEM_ROOT=/
  if [[ "$ROOT_PREFIX" == "/" || "$ROOT_PREFIX" == "$SYSTEM_ROOT" ]]; then
    die "--root / is not a test prefix; use a separate directory (run without --root for the live system)"
  fi
fi

UNIT_PATH="${ROOT_PREFIX}${UNIT_REL}"
LINK_PATH="${ROOT_PREFIX}${LINK_REL}"
BIN_DIR="${ROOT_PREFIX}${BIN_DIR_REL}"
BIN_PATH="${ROOT_PREFIX}${BIN_REL}"
UNINSTALL_PATH="${ROOT_PREFIX}${UNINSTALL_REL}"
CONFIG_DIR="${ROOT_PREFIX}${CONFIG_DIR_REL}"

IS_ROOT=0
if [[ "$(id -u)" -eq 0 ]]; then
  IS_ROOT=1
fi
if ((ROOT_GIVEN)); then
  say "--root test prefix: $ROOT_PREFIX (systemctl is not called; nothing outside the prefix is modified)"
else
  [[ "$(uname -s)" == "Linux" ]] || die "live uninstall requires Linux; use --root DIR only for sandbox tests"
  ((IS_ROOT == 1)) || die "live uninstall must run as root (use sudo ./uninstall.sh); --root DIR is for tests only"
fi

SYSTEMCTL=0
if ((ROOT_GIVEN == 0)) && command -v systemctl >/dev/null 2>&1; then
  SYSTEMCTL=1
fi

# Stop first so no running process is using files that are about to disappear.
if ((SYSTEMCTL == 1)); then
  if systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
    say "Stopping $SERVICE_NAME"
    systemctl stop "$SERVICE_NAME" || die "could not stop $SERVICE_NAME; refusing to remove installed files"
  fi
  if systemctl is-enabled --quiet "$SERVICE_NAME" 2>/dev/null; then
    say "Disabling $SERVICE_NAME"
    systemctl disable "$SERVICE_NAME" || warn "could not disable $SERVICE_NAME; the unit file is still removed below"
  fi
fi

# --purge safety gates run before anything is removed.
if ((PURGE)); then
  if ((ROOT_GIVEN == 0)); then
    if ((SYSTEMCTL == 1)); then
      if systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
        die "refusing --purge: $SERVICE_NAME is still active"
      fi
    else
      warn "systemctl is not available; cannot confirm $SERVICE_NAME is stopped before --purge"
    fi
  fi
  if [[ -L "$CONFIG_DIR" ]]; then
    die "refusing --purge: $CONFIG_DIR_REL is a symbolic link"
  fi
  if [[ -e "$CONFIG_DIR" && ! -d "$CONFIG_DIR" ]]; then
    die "refusing --purge: $CONFIG_DIR_REL exists but is not a directory"
  fi
fi

if [[ -e "$UNIT_PATH" || -L "$UNIT_PATH" ]]; then
  rm -f -- "$UNIT_PATH" || die "could not remove $UNIT_REL"
  say "Removed unit: $UNIT_REL"
else
  say "Unit not present: $UNIT_REL"
fi

if ((SYSTEMCTL == 1)); then
  if systemctl daemon-reload; then
    say "systemd unit cache reloaded"
  else
    warn "systemctl daemon-reload failed; run 'sudo systemctl daemon-reload' manually"
  fi
elif ((ROOT_GIVEN == 0)); then
  warn "systemctl not found; if the unit is still cached, run 'systemctl daemon-reload' when it is available"
fi

if [[ -L "$LINK_PATH" ]]; then
  link_target=$(readlink -- "$LINK_PATH" 2>/dev/null || true)
  link_target=${link_target%$'\r'}
  if [[ "$link_target" == "$BIN_REL" ]]; then
    rm -f -- "$LINK_PATH"
    say "Removed symlink: $LINK_REL"
  else
    warn "left $LINK_REL in place: it is a symlink but does not point to $BIN_REL"
  fi
elif [[ -n "$ROOT_PREFIX" && -f "$LINK_PATH" && -f "$BIN_PATH" && "$LINK_PATH" -ef "$BIN_PATH" ]]; then
  # Test-prefix hard-link fallback created by install.sh on hosts without symlinks.
  rm -f -- "$LINK_PATH"
  say "Removed test-prefix hard link: $LINK_REL"
elif [[ -e "$LINK_PATH" ]]; then
  warn "left $LINK_REL in place: it is not the link created by install.sh"
else
  say "Command link not present: $LINK_REL"
fi

if [[ -f "$BIN_PATH" || -L "$BIN_PATH" ]]; then
  rm -f -- "$BIN_PATH" || die "could not remove $BIN_REL"
  say "Removed binary: $BIN_REL"
else
  say "Binary not present: $BIN_REL"
fi
if [[ -f "$UNINSTALL_PATH" || -L "$UNINSTALL_PATH" ]]; then
  rm -f -- "$UNINSTALL_PATH" || die "could not remove $UNINSTALL_REL"
  say "Removed installed uninstaller: $UNINSTALL_REL"
fi
if [[ -d "$BIN_DIR" && ! -L "$BIN_DIR" ]]; then
  if rmdir -- "$BIN_DIR" 2>/dev/null; then
    say "Removed install directory: $BIN_DIR_REL"
  else
    warn "install directory not empty; left remaining files in $BIN_DIR_REL"
  fi
fi

if ((PURGE)); then
  if [[ -d "$CONFIG_DIR" ]]; then
    rm -rf -- "$CONFIG_DIR" || die "could not remove $CONFIG_DIR_REL"
    say "Removed configuration directory and all its contents: $CONFIG_DIR_REL"
  else
    say "Configuration directory already absent: $CONFIG_DIR_REL"
  fi
  say "Uninstall complete (configuration removed); custom --config paths outside $CONFIG_DIR_REL are untouched"
else
  if [[ -e "$CONFIG_DIR" || -L "$CONFIG_DIR" ]]; then
    say "Kept configuration directory $CONFIG_DIR_REL (it may contain the server password; contents were not read or printed)"
    say "Re-run with --purge to delete $CONFIG_DIR_REL; custom --config paths outside it are never removed"
  else
    say "No configuration directory present at $CONFIG_DIR_REL"
  fi
  say "Uninstall complete (configuration kept)"
fi
