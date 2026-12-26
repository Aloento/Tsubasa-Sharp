#!/usr/bin/env bash
# Tsubasa-Sharp Linux server installer.
#
# Seeds a versioned payload under /usr/local/lib/tsubasa-sharp/releases, makes
# the stable `current` symlink and /usr/local/bin/tsubasa-sharp point through
# it, installs a copy of the uninstaller and the hardened systemd unit. It
# never enables/starts/restarts the service, never runs `rollout bootstrap`
# and never edits firewall rules. --root DIR installs into a test prefix and
# never touches the host (no root check, no systemctl).

set -euo pipefail
umask 022

SELF=${0##*/}
SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)

BINARY_NAME=tsubasa-sharp
HELPER_NAME=gvisor-helper
SERVICE_NAME=tsubasa-sharp.service
LIB_ROOT_REL=/usr/local/lib/tsubasa-sharp
RELEASES_REL=$LIB_ROOT_REL/releases
CURRENT_LINK_REL=$LIB_ROOT_REL/current
PAYLOAD_LINK_REL=$CURRENT_LINK_REL/tsubasa-sharp
UNINSTALL_REL=$LIB_ROOT_REL/uninstall.sh
LINK_REL=/usr/local/bin/tsubasa-sharp
LINK_TARGET_REL=../lib/tsubasa-sharp/current/tsubasa-sharp
UNIT_REL=/etc/systemd/system/tsubasa-sharp.service
CONFIG_DIR_REL=/etc/tsubasa-sharp
CONFIG_FILE_REL=/etc/tsubasa-sharp/server.json
ROLLOUT_STATE_REL=/var/lib/tsubasa-sharp/rollout/state.json
FALLBACK_VERSION=0.1.0

# Capture the environment before VERSION becomes this script's own variable.
ENV_TSUBASA_VERSION=${TSUBASA_VERSION:-}
ENV_VERSION=${VERSION:-}
VERSION_CLI=""

die() { printf '%s: error: %s\n' "$SELF" "$*" >&2; exit 1; }
warn() { printf '%s: warning: %s\n' "$SELF" "$*" >&2; }
say() { printf '%s: %s\n' "$SELF" "$*"; }

usage() {
  cat <<'EOF'
Usage: sudo ./install.sh [--version VERSION] [--root DIR] [--skip-verify]

Installs the Tsubasa-Sharp Linux server package staged next to this script:
  /usr/local/lib/tsubasa-sharp/releases/<VERSION>/tsubasa-sharp  (0755)
  /usr/local/lib/tsubasa-sharp/releases/<VERSION>/gvisor-helper (0755)
  /usr/local/lib/tsubasa-sharp/releases/<VERSION>/VERSION       (0644)
  /usr/local/lib/tsubasa-sharp/current -> releases/<VERSION>     (symlink seed)
  /usr/local/bin/tsubasa-sharp -> ../lib/tsubasa-sharp/current/tsubasa-sharp
  /usr/local/lib/tsubasa-sharp/uninstall.sh                      (0755)
  /etc/systemd/system/tsubasa-sharp.service                      (0644)
  /etc/tsubasa-sharp/                                            (0700 dir, if missing)

The unit ExecStart is /usr/local/lib/tsubasa-sharp/current/tsubasa-sharp.
After `rollout bootstrap` the current symlink points at the active rollout
release under /var/lib/tsubasa-sharp/rollout/releases; when a rollout ledger
already exists, the installer leaves a valid current symlink untouched.
Existing configuration and unknown files are preserved, including a legacy
/usr/local/lib/tsubasa-sharp/tsubasa-sharp file. The service is NOT enabled,
started or restarted, rollout bootstrap is NOT invoked, and no firewall
rules are changed. systemctl daemon-reload runs only in a live install when
systemctl is available.

Version selection: --version, then TSUBASA_VERSION, then VERSION from the
environment, then the VERSION file next to this script, else 0.1.0 with a
warning. The value must be 3-part SemVer 2.0.0 (optional -prerelease) because
rollout bootstrap rejects other forms.

Options:
  --version VERSION  Version to install as the seed payload and VERSION file.
  --root DIR         Install under DIR as a test prefix. No root check and no
                     systemctl call; nothing outside DIR is modified. The test
                     host must support symbolic links (current and the command
                     link are real symlinks).
  --skip-verify      Skip SHA-256 verification of tsubasa-sharp, gvisor-helper
                     and, when the archive VERSION file is used, that file. For local
                     development builds only; never use for a release archive.
  -h, --help         Show this help.

The package requires a SHA256SUMS file containing entries for tsubasa-sharp and
gvisor-helper; when the archive VERSION file is used, it must also have a
VERSION entry. gvisor-helper is installed beside the CLI (and therefore also
reached through the current launcher) for the default gVisor TUN netstack.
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
    --version)
      (($# >= 2)) || die "--version requires a value"
      VERSION_CLI=$2
      shift 2
      ;;
    --version=*)
      VERSION_CLI=${1#--version=}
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

# A strict three-part SemVer 2.0.0 version (optional -prerelease, no build
# metadata) is required because rollout bootstrap parses it with the strict
# SemVer parser and refuses looser forms such as 1.0 or v1.0.0.
is_strict_semver() {
  local value=$1 prerelease identifier
  local -a identifiers
  ((${#value} <= 64)) || return 1
  [[ "$value" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]] || return 1
  # The CLI parses major/minor/patch into Int32; cap each core number at 9 digits.
  (( ${#BASH_REMATCH[1]} <= 9 && ${#BASH_REMATCH[2]} <= 9 && ${#BASH_REMATCH[3]} <= 9 )) || return 1
  if [[ "$value" == *-* ]]; then
    prerelease=${value#*-}
    IFS='.' read -r -a identifiers <<< "$prerelease"
    for identifier in "${identifiers[@]}"; do
      if [[ "$identifier" =~ ^[0-9]+$ && "$identifier" =~ ^0[0-9]+$ ]]; then
        return 1
      fi
    done
  fi
  return 0
}

SRC_BIN="$SCRIPT_DIR/$BINARY_NAME"
SRC_HELPER="$SCRIPT_DIR/$HELPER_NAME"
SRC_UNIT="$SCRIPT_DIR/$SERVICE_NAME"
SRC_UNINSTALL="$SCRIPT_DIR/uninstall.sh"
SRC_SUMS="$SCRIPT_DIR/SHA256SUMS"
SRC_VERSION="$SCRIPT_DIR/VERSION"

VERSION=""
VERSION_ORIGIN=""
ARCHIVE_VERSION_FILE=0
if [[ -n "$VERSION_CLI" ]]; then
  VERSION=$VERSION_CLI
  VERSION_ORIGIN="--version"
elif [[ -n "$ENV_TSUBASA_VERSION" ]]; then
  VERSION=$ENV_TSUBASA_VERSION
  VERSION_ORIGIN="TSUBASA_VERSION environment variable"
elif [[ -n "$ENV_VERSION" ]]; then
  VERSION=$ENV_VERSION
  VERSION_ORIGIN="VERSION environment variable"
elif [[ -e "$SRC_VERSION" ]]; then
  [[ -f "$SRC_VERSION" && -r "$SRC_VERSION" ]] || die "VERSION next to install.sh is not a readable regular file: $SRC_VERSION"
  version_lines=$(LC_ALL=C awk '{ sub(/\r$/, ""); if (NF > 0) n++ } END { print n + 0 }' "$SRC_VERSION")
  ((version_lines == 1)) || die "VERSION file must contain exactly one non-empty line: $SRC_VERSION"
  VERSION=$(LC_ALL=C awk '{ sub(/\r$/, ""); if (NF > 0) { print $1; exit } }' "$SRC_VERSION")
  VERSION_ORIGIN="VERSION file"
  ARCHIVE_VERSION_FILE=1
else
  VERSION=$FALLBACK_VERSION
  VERSION_ORIGIN="built-in fallback"
  warn "VERSION file not found next to install.sh; using fallback version $FALLBACK_VERSION (pass --version or set TSUBASA_VERSION to choose another)"
fi
is_strict_semver "$VERSION" || die "VERSION must be strict 3-part SemVer 2.0.0 (for example 1.2.3 or 1.2.3-rc.1; no leading 'v', no build metadata) because rollout bootstrap requires it: '$VERSION'"
say "Version: $VERSION (from $VERSION_ORIGIN)"

BIN_DIR_REL=$LIB_ROOT_REL
LIB_DIR="${ROOT_PREFIX}${LIB_ROOT_REL}"
RELEASES_DIR="$LIB_DIR/releases"
PAYLOAD_DIR="$RELEASES_DIR/$VERSION"
PAYLOAD_DIR_REL="$RELEASES_REL/$VERSION"
CURRENT_LINK="$LIB_DIR/current"
CURRENT_TARGET_REL="releases/$VERSION"
UNINSTALL_PATH="${ROOT_PREFIX}${UNINSTALL_REL}"
LINK_PATH="${ROOT_PREFIX}${LINK_REL}"
UNIT_PATH="${ROOT_PREFIX}${UNIT_REL}"
CONFIG_DIR="${ROOT_PREFIX}${CONFIG_DIR_REL}"
CONFIG_FILE="${ROOT_PREFIX}${CONFIG_FILE_REL}"
ROLLOUT_STATE_PATH="${ROOT_PREFIX}${ROLLOUT_STATE_REL}"
LEGACY_BIN_PATH="$LIB_DIR/$BINARY_NAME"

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

[[ -f "$SRC_BIN" ]] || die "staged binary not found next to install.sh: $SRC_BIN"
[[ -s "$SRC_BIN" ]] || die "staged binary is empty: $SRC_BIN"
[[ -x "$SRC_BIN" ]] || die "staged binary is not executable: $SRC_BIN"
[[ -f "$SRC_HELPER" ]] || die "gVisor helper not found next to install.sh: $SRC_HELPER"
[[ -s "$SRC_HELPER" ]] || die "gVisor helper is empty: $SRC_HELPER"
[[ -x "$SRC_HELPER" ]] || die "gVisor helper is not executable: $SRC_HELPER"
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

CHECKSUM_VALUE=""
checksum_entry() {
  local name=$1 rc
  set +e
  CHECKSUM_VALUE=$(
    LC_ALL=C awk -v name="$name" '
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
    2) die "SHA256SUMS has no entry for '$name'; refusing to install an unverified file (local dev builds may pass --skip-verify)" ;;
    3) die "SHA256SUMS lists '$name' more than once; refusing ambiguous checksums" ;;
    *) die "could not read SHA256SUMS: $SRC_SUMS" ;;
  esac
  [[ "$CHECKSUM_VALUE" =~ ^[0-9a-f]{64}$ ]] || die "SHA256SUMS entry for '$name' is not a 64-digit hex SHA-256 value"
}

verify_file() {
  local name=$1 file=$2 actual rc
  [[ -e "$SRC_SUMS" ]] || die "SHA256SUMS not found next to install.sh; refusing to install an unverified file (local dev builds may pass --skip-verify)"
  [[ -f "$SRC_SUMS" && -r "$SRC_SUMS" ]] || die "SHA256SUMS is not a readable regular file: $SRC_SUMS"
  checksum_entry "$name"
  actual=$(sha256_of "$file") || {
    rc=$?
    if ((rc == 127)); then die "no SHA-256 tool found (need sha256sum, shasum or openssl)"; fi
    die "could not compute SHA-256 of $file"
  }
  actual=$(printf '%s' "$actual" | tr '[:upper:]' '[:lower:]')
  [[ "$actual" == "$CHECKSUM_VALUE" ]] || die "SHA-256 mismatch for '$name'; refusing to install (archive may be corrupt or modified)"
  say "SHA-256 verified: $name"
}

if ((SKIP_VERIFY)); then
  warn "--skip-verify: SHA-256 verification skipped; local development builds only, never for a release"
else
  verify_file "$BINARY_NAME" "$SRC_BIN"
  verify_file "$HELPER_NAME" "$SRC_HELPER"
  if ((ARCHIVE_VERSION_FILE)); then
    verify_file "VERSION" "$SRC_VERSION"
  fi
fi

# Refuse to replace unknown objects before anything is modified.
if [[ -L "$CONFIG_DIR" ]]; then die "$CONFIG_DIR_REL is a symbolic link; refusing to change its ownership or permissions"; fi
if [[ -e "$CONFIG_DIR" && ! -d "$CONFIG_DIR" ]]; then die "$CONFIG_DIR_REL exists but is not a directory; refusing to replace it"; fi
if [[ -L "$LIB_DIR" ]]; then die "$LIB_ROOT_REL is a symbolic link; refusing to install through it"; fi
if [[ -e "$LIB_DIR" && ! -d "$LIB_DIR" ]]; then die "$LIB_ROOT_REL exists but is not a directory; refusing to replace it"; fi
if [[ -L "$RELEASES_DIR" ]]; then die "$RELEASES_REL is a symbolic link; refusing to write through it"; fi
if [[ -e "$RELEASES_DIR" && ! -d "$RELEASES_DIR" ]]; then die "$RELEASES_REL exists but is not a directory; refusing to replace it"; fi
if [[ -L "$PAYLOAD_DIR" ]]; then die "$PAYLOAD_DIR_REL is a symbolic link; refusing to write through it"; fi
if [[ -e "$PAYLOAD_DIR" && ! -d "$PAYLOAD_DIR" ]]; then die "$PAYLOAD_DIR_REL exists but is not a directory; refusing to replace it"; fi
if [[ -L "$CURRENT_LINK" ]]; then
  :
elif [[ -e "$CURRENT_LINK" ]]; then
  die "$CURRENT_LINK_REL exists and is not a symbolic link; refusing to replace an unknown directory or file"
fi
if [[ -L "$LINK_PATH" ]]; then
  :
elif [[ -e "$LINK_PATH" ]]; then
  die "$LINK_REL exists and is not a symbolic link; refusing to replace an unknown file or directory"
fi
if [[ -L "$UNIT_PATH" || ( -e "$UNIT_PATH" && ! -f "$UNIT_PATH" ) ]]; then die "$UNIT_REL is not a regular file; refusing to replace it"; fi
if [[ -L "$UNINSTALL_PATH" || ( -e "$UNINSTALL_PATH" && ! -f "$UNINSTALL_PATH" ) ]]; then die "$UNINSTALL_REL is not a regular file; refusing to replace it"; fi

TMP_SUFFIX=".installer-tmp.$$"
cleanup() {
  rm -f -- "$PAYLOAD_DIR/${BINARY_NAME}${TMP_SUFFIX}" "$PAYLOAD_DIR/${HELPER_NAME}${TMP_SUFFIX}" "$PAYLOAD_DIR/VERSION${TMP_SUFFIX}" \
    "$CURRENT_LINK${TMP_SUFFIX}" "$LINK_PATH${TMP_SUFFIX}" "$UNIT_PATH${TMP_SUFFIX}" \
    "$UNINSTALL_PATH${TMP_SUFFIX}" 2>/dev/null || true
}
trap cleanup EXIT

INSTALL_OWNER=()
if ((IS_ROOT == 1)); then
  INSTALL_OWNER=(-o root -g root)
fi

# Parent directories only: existing system directories keep their own modes.
mkdir -p -- "${ROOT_PREFIX}/usr/local/lib" "${ROOT_PREFIX}/usr/local/bin" "${ROOT_PREFIX}/etc/systemd/system"
install -d "${INSTALL_OWNER[@]}" -m 0755 -- "$LIB_DIR"
install -d "${INSTALL_OWNER[@]}" -m 0755 -- "$RELEASES_DIR"
install -d "${INSTALL_OWNER[@]}" -m 0755 -- "$PAYLOAD_DIR"
install -d "${INSTALL_OWNER[@]}" -m 0700 -- "$CONFIG_DIR"
chmod 0700 "$CONFIG_DIR"
if ((IS_ROOT == 1)); then
  chown root:root -- "$CONFIG_DIR" || die "could not set root ownership on $CONFIG_DIR_REL"
fi
if [[ -f "$CONFIG_FILE" ]]; then
  say "Existing configuration kept: $CONFIG_FILE_REL (not modified)"
elif [[ -L "$CONFIG_FILE" || -e "$CONFIG_FILE" ]]; then
  say "Existing non-regular object at $CONFIG_FILE_REL kept untouched"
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

link_atomic() {
  local link_path=$1 target=$2 tmp="${1}${TMP_SUFFIX}"
  rm -f -- "$tmp"
  if ! ln -s -- "$target" "$tmp"; then
    die "could not create symbolic link $link_path -> $target (this host does not permit symbolic links; live installs require Linux and --root test prefixes require symlink support)"
  fi
  mv -fT -- "$tmp" "$link_path" || die "could not move symbolic link into place: $link_path"
}

install_atomic 0755 "$SRC_BIN" "$PAYLOAD_DIR/$BINARY_NAME"
say "Installed release payload binary: $PAYLOAD_DIR_REL/$BINARY_NAME (0755)"
install_atomic 0755 "$SRC_HELPER" "$PAYLOAD_DIR/$HELPER_NAME"
say "Installed release payload gVisor helper: $PAYLOAD_DIR_REL/$HELPER_NAME (0755)"

VERSION_TMP="$PAYLOAD_DIR/VERSION${TMP_SUFFIX}"
rm -f -- "$VERSION_TMP"
printf '%s\n' "$VERSION" > "$VERSION_TMP"
chmod 0644 "$VERSION_TMP"
if ((IS_ROOT == 1)); then
  chown root:root -- "$VERSION_TMP" || die "could not set root ownership on $PAYLOAD_DIR_REL/VERSION"
fi
mv -fT -- "$VERSION_TMP" "$PAYLOAD_DIR/VERSION"
say "Installed release payload version: $PAYLOAD_DIR_REL/VERSION ($VERSION)"

ROLLOUT_INITIALIZED=0
if [[ -e "$ROLLOUT_STATE_PATH" ]]; then
  ROLLOUT_INITIALIZED=1
fi
if ((ROLLOUT_INITIALIZED == 1)); then
  if [[ -L "$CURRENT_LINK" ]]; then
    say "Existing rollout ledger found at $ROLLOUT_STATE_REL; left the current symlink unchanged (rollout owns it)"
  else
    # current was absent (preflight refuses a real file or directory).
    link_atomic "$CURRENT_LINK" "$CURRENT_TARGET_REL"
    warn "rollout ledger exists but $CURRENT_LINK_REL was missing; created a seed link; run 'rollout bootstrap' to start the recorded active release and restore the link"
  fi
else
  link_atomic "$CURRENT_LINK" "$CURRENT_TARGET_REL"
  say "Active launcher link: $CURRENT_LINK_REL -> $CURRENT_TARGET_REL (seed release; rollout bootstrap will repoint it under /var/lib/tsubasa-sharp/rollout/releases)"
fi

link_atomic "$LINK_PATH" "$LINK_TARGET_REL"
say "Linked command: $LINK_REL -> $LINK_TARGET_REL (resolves through $PAYLOAD_LINK_REL)"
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

fresh_install_steps() {
  cat <<EOF
  1. Create the config and share URI (the URI contains the server password; keep it private):
       sudo tsubasa-sharp setup server --port 443
     For clients on other hosts add --listen 0.0.0.0:443 (or --listen '[::]:443') and
     --host <public-host-or-ip> so the share URI advertises the right endpoint.
     setup server writes /etc/tsubasa-sharp/server.json (0600); it does not start
     the service, probe look-site or change firewall rules.
  2. Seed the rollout ledger and start + health-check the service (systemd required):
       sudo tsubasa-sharp rollout bootstrap --version $VERSION --release-dir $PAYLOAD_DIR_REL
     bootstrap copies that payload into /var/lib/tsubasa-sharp/rollout/releases/,
     atomically repoints $CURRENT_LINK_REL, runs 'systemctl start tsubasa-sharp.service'
     and checks both systemd is-active and the service state file. It needs no
     release public key: the installed local payload is the bootstrap trust root.
  3. Run the offline preflight and inspect rollout + service state:
       sudo tsubasa-sharp doctor
       sudo tsubasa-sharp rollout status
       sudo systemctl status tsubasa-sharp.service
  4. Optionally enable the service at boot (bootstrap already started it):
       sudo systemctl enable tsubasa-sharp.service
     Follow logs with: sudo journalctl -u tsubasa-sharp.service -f
No firewall rules were changed. If clients connect from other hosts, allow the
UDP port you chose (for example 443/udp) yourself.
EOF
}

existing_ledger_steps() {
  cat <<EOF
Existing rollout ledger detected at $ROLLOUT_STATE_REL: the installer seeded
$PAYLOAD_DIR_REL and left rollout state untouched. An existing current symlink
was not changed; if it was missing, a seed link was created and bootstrap below
restores it to the recorded active release. The newly seeded payload is NOT the
active rollout release. To deploy it, use
a signed-manifest upgrade (manifest artifact: tsubasa-sharp-$VERSION-<rid>.tar.gz
built by build-release.sh) instead of bootstrap:
       sudo tsubasa-sharp upgrade --manifest <signed-manifest.json> --artifact-dir <artifact-directory>

Manual next steps for the existing installation:
  1. Create the config if it is missing:
       sudo tsubasa-sharp setup server --port 443
  2. Start and health-check the ledger's recorded active release (with an
     initialized ledger bootstrap starts that recorded release and does not
     adopt the newly seeded payload):
       sudo tsubasa-sharp rollout bootstrap --version $VERSION --release-dir $PAYLOAD_DIR_REL
  3. Finish with:
       sudo tsubasa-sharp doctor
       sudo tsubasa-sharp rollout status
       sudo systemctl status tsubasa-sharp.service
  4. Optionally enable the service at boot:
       sudo systemctl enable tsubasa-sharp.service
     Follow logs with: sudo journalctl -u tsubasa-sharp.service -f
No firewall rules were changed. If clients connect from other hosts, allow the
UDP port you chose (for example 443/udp) yourself.
EOF
}

if ((ROOT_GIVEN)); then
  cat <<'EOF'
For a real installation, the manual next steps are (nothing was enabled, started,
bootstrapped, or opened in the firewall in this test prefix):
EOF
else
  cat <<'EOF'
Next steps (manual; the installer did not enable, start or restart the service,
did not run rollout bootstrap, and changed no firewall rules):
EOF
fi
if ((ROLLOUT_INITIALIZED == 1)); then
  existing_ledger_steps
else
  fresh_install_steps
fi
