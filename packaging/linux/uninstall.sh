#!/usr/bin/env bash
# Tsubasa-Sharp Linux server uninstaller.
#
# Stops and disables the unit when systemd is available, removes the installed
# package files (unit, command symlink, current symlink, seeded release
# payloads and the installed uninstaller), and keeps /etc/tsubasa-sharp (it
# holds the server password) unless --purge is given. It never removes the
# rollout ledger, releases or backups under /var/lib/tsubasa-sharp/rollout,
# never prints configuration contents, and never removes unknown files.
# --root DIR works only inside a test prefix and never calls systemctl or
# touches the host.

set -euo pipefail
umask 022

SELF=${0##*/}

SERVICE_NAME=tsubasa-sharp.service
BINARY_NAME=tsubasa-sharp
HELPER_NAME=gvisor-helper
LIB_ROOT_REL=/usr/local/lib/tsubasa-sharp
RELEASES_REL=$LIB_ROOT_REL/releases
CURRENT_LINK_REL=$LIB_ROOT_REL/current
UNINSTALL_REL=$LIB_ROOT_REL/uninstall.sh
LEGACY_BIN_REL=$LIB_ROOT_REL/tsubasa-sharp
LINK_REL=/usr/local/bin/tsubasa-sharp
UNIT_REL=/etc/systemd/system/tsubasa-sharp.service
CONFIG_DIR_REL=/etc/tsubasa-sharp
ROLLOUT_ROOT_REL=/var/lib/tsubasa-sharp/rollout
ROLLOUT_RELEASES_REL=$ROLLOUT_ROOT_REL/releases

die() { printf '%s: error: %s\n' "$SELF" "$*" >&2; exit 1; }
warn() { printf '%s: warning: %s\n' "$SELF" "$*" >&2; }
say() { printf '%s: %s\n' "$SELF" "$*"; }

usage() {
  cat <<'EOF'
Usage: sudo ./uninstall.sh [--purge] [--root DIR]

Stops and disables the service when systemctl is available, then removes the
installed Tsubasa-Sharp Linux server files:
  /etc/systemd/system/tsubasa-sharp.service
  /usr/local/bin/tsubasa-sharp                 (only an installer-created symlink)
  /usr/local/lib/tsubasa-sharp/current         (only when it points into package or rollout releases)
  /usr/local/lib/tsubasa-sharp/releases/<ver>/tsubasa-sharp, gvisor-helper and VERSION
                                               (seed payloads; a version directory is removed only when empty)
  /usr/local/lib/tsubasa-sharp/uninstall.sh
  /usr/local/lib/tsubasa-sharp/                (only when empty)

It never deletes the rollout ledger, releases or backups under
/var/lib/tsubasa-sharp/rollout (or a custom rollout --root), and it leaves a
legacy pre-rollout /usr/local/lib/tsubasa-sharp/tsubasa-sharp file and any
unknown file in place. Verify and remove those manually if no longer needed.

By default /etc/tsubasa-sharp is KEPT because it holds the server configuration
and may contain the server password.
Options:
  --purge        Also delete the whole default /etc/tsubasa-sharp directory.
                 Refuses while the service is active (when systemctl is
                 available). Configuration written to a custom path with
                 'setup server --config PATH' is never removed by this script,
                 and rollout state is never removed by --purge.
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
LIB_DIR="${ROOT_PREFIX}${LIB_ROOT_REL}"
RELEASES_DIR="$LIB_DIR/releases"
CURRENT_LINK="$LIB_DIR/current"
UNINSTALL_PATH="${ROOT_PREFIX}${UNINSTALL_REL}"
CONFIG_DIR="${ROOT_PREFIX}${CONFIG_DIR_REL}"
LEGACY_BIN_PATH="$LIB_DIR/$BINARY_NAME"
ROLLOUT_ROOT_PATH="${ROOT_PREFIX}${ROLLOUT_ROOT_REL}"
ROLLOUT_RELEASES_PATH="${ROOT_PREFIX}${ROLLOUT_RELEASES_REL}"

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

# Remove the command symlink only when it is the link install.sh creates (or
# the pre-rollout link this package used to create).
remove_command_link() {
  local link_target=""
  if [[ -L "$LINK_PATH" ]]; then
    link_target=$(readlink -- "$LINK_PATH" 2>/dev/null || true)
    link_target=${link_target%$'\r'}
    case "$link_target" in
      ../lib/tsubasa-sharp/current/tsubasa-sharp|/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp|"$LIB_DIR/current/tsubasa-sharp"|/usr/local/lib/tsubasa-sharp/tsubasa-sharp|"$LEGACY_BIN_PATH")
        rm -f -- "$LINK_PATH" || die "could not remove $LINK_REL"
        say "Removed command symlink: $LINK_REL -> $link_target"
        ;;
      *)
        warn "left $LINK_REL in place: its symlink target does not match the installer-created link"
        ;;
    esac
  elif [[ -e "$LINK_PATH" ]]; then
    warn "left $LINK_REL in place: it is not a symbolic link created by install.sh"
  else
    say "Command link not present: $LINK_REL"
  fi
}
remove_command_link

# The current link is owned by the package while it points at a seeded release
# or at a rollout release. Removing the link never removes its target payload.
is_owned_current_target() {
  local target=$1 resolved
  [[ -n "$target" && "$target" != *".."* ]] || return 1
  case "$target" in
    releases/*) resolved="$LIB_DIR/$target" ;;
    /*) resolved="$target" ;;
    *) return 1 ;;
  esac
  [[ "$resolved" == "$RELEASES_DIR/"* || "$resolved" == "$ROLLOUT_RELEASES_PATH/"* ]]
}

if [[ -L "$CURRENT_LINK" ]]; then
  current_target=$(readlink -- "$CURRENT_LINK" 2>/dev/null || true)
  current_target=${current_target%$'\r'}
  if is_owned_current_target "$current_target"; then
    rm -f -- "$CURRENT_LINK" || die "could not remove $CURRENT_LINK_REL"
    say "Removed active launcher symlink: $CURRENT_LINK_REL -> $current_target (seed and rollout payloads were not deleted)"
  else
    warn "left $CURRENT_LINK_REL in place: its symlink target is not a package seed or rollout release directory"
  fi
elif [[ -e "$CURRENT_LINK" ]]; then
  warn "left $CURRENT_LINK_REL in place: it is not a symbolic link"
else
  say "Active launcher symlink not present: $CURRENT_LINK_REL"
fi

# Remove only the seed payload files install.sh placed in releases/<VERSION>/.
# Unknown entries, symlinks and legacy pre-rollout binaries are left in place.
if [[ -L "$RELEASES_DIR" ]]; then
  warn "left $RELEASES_REL in place: it is a symbolic link, not an installer-created directory"
elif [[ -d "$RELEASES_DIR" ]]; then
  shopt -s nullglob
  for version_dir in "$RELEASES_DIR"/*; do
    if [[ -L "$version_dir" || ! -d "$version_dir" ]]; then
      warn "left unexpected entry in $RELEASES_REL: ${version_dir##*/}"
      continue
    fi
    for owned_name in "$BINARY_NAME" "$HELPER_NAME" VERSION; do
      if [[ -f "$version_dir/$owned_name" || -L "$version_dir/$owned_name" ]]; then
        rm -f -- "$version_dir/$owned_name" || die "could not remove seed payload file: $RELEASES_REL/${version_dir##*/}/$owned_name"
      fi
    done
    if rmdir -- "$version_dir" 2>/dev/null; then
      say "Removed seed payload: $RELEASES_REL/${version_dir##*/}"
    else
      warn "left $RELEASES_REL/${version_dir##*/}: it contains files not installed by this package"
    fi
  done
  shopt -u nullglob
  if rmdir -- "$RELEASES_DIR" 2>/dev/null; then
    say "Removed seed releases directory: $RELEASES_REL"
  else
    warn "left $RELEASES_REL in place: it contains entries not removed by this uninstaller"
  fi
elif [[ -e "$RELEASES_DIR" ]]; then
  warn "left $RELEASES_REL in place: it is not a directory"
else
  say "Seed releases directory not present: $RELEASES_REL"
fi

if [[ -f "$UNINSTALL_PATH" || -L "$UNINSTALL_PATH" ]]; then
  rm -f -- "$UNINSTALL_PATH" || die "could not remove $UNINSTALL_REL"
  say "Removed installed uninstaller: $UNINSTALL_REL"
fi

if [[ -e "$LEGACY_BIN_PATH" || -L "$LEGACY_BIN_PATH" ]]; then
  warn "left $LEGACY_BIN_REL in place (pre-rollout layout file or unknown object; the current unit does not use it); remove it manually after verifying it is no longer needed"
fi

if [[ -L "$LIB_DIR" ]]; then
  warn "left $LIB_ROOT_REL in place: it is a symbolic link"
elif [[ -d "$LIB_DIR" ]]; then
  if rmdir -- "$LIB_DIR" 2>/dev/null; then
    say "Removed install directory: $LIB_ROOT_REL"
  else
    warn "install directory not empty; left remaining files in $LIB_ROOT_REL"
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

# Rollout state is intentionally never deleted, including with --purge.
if [[ -e "$ROLLOUT_ROOT_PATH" || -L "$ROLLOUT_ROOT_PATH" ]]; then
  say "Rollout state preserved: $ROLLOUT_ROOT_REL (ledger, releases and backups were not removed, including by --purge)"
  say "Remove that directory manually only after deciding you no longer need the ledger or backups; custom rollout --root directories are not known to this script"
else
  say "No rollout state present at $ROLLOUT_ROOT_REL"
fi
