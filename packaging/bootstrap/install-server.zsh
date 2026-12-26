#!/bin/zsh
# Tsubasa-Sharp one-click macOS arm64 server (CLI) installer.
#
# Downloads the matching NativeAOT CLI archive and SHA256SUMS from GitHub
# Releases, verifies both the release archive and its bundled SHA256SUMS, then
# installs per-user files and creates a server config when none exists. No
# launchd service is installed and no sudo is used; the final lines print the
# foreground `serve` command to run under a supervisor of your choice.
set -euo pipefail
umask 022

SELF=${0##*/}
REPO=Aloento/Tsubasa-Sharp
SEMVER_RE='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
REQUESTED_VERSION=${TSUBASA_VERSION:-latest}
RELEASE_BASE=${TSUBASA_RELEASE_BASE_URL:-https://github.com/$REPO/releases/download}
LATEST_URL=${TSUBASA_LATEST_URL:-https://github.com/$REPO/releases/latest}
PREFIX="${HOME}/.local"
CONFIG="${HOME}/Library/Application Support/TsubasaSharp/server.json"
STATE_FILE="${HOME}/Library/Application Support/TsubasaSharp/status.json"
PORT=8443
LISTEN=""
ADVERT_HOST=""
SKIP_VERIFY=0
WORK=""
INCOMING=""
BACKUP=""
ROLLBACK_ARMED=0
OLD_CURRENT=""
CURRENT_PATH=""
BIN_LINK=""
RELEASE_DEST=""

say() { printf "%s: %s\n" "$SELF" "$*"; }
die() { printf "%s: error: %s\n" "$SELF" "$*" >&2; exit 1; }

usage() {
  cat <<EOF
Usage: zsh install-server.zsh [options]
       curl -fsSL <release>/install-server.zsh | zsh

Downloads, verifies, and installs the Tsubasa-Sharp server CLI for this macOS
arm64 machine into the current user's home directory. It creates a server
config only when the target config is absent (the config holds the share
secret). No launchd service is installed; start the printed `serve` command
yourself, preferably under a process supervisor.

Options:
  --version VERSION   Release version without the leading v (default: latest).
  --prefix DIR        Per-user prefix (default: ~/.local).
  --port PORT         UDP listen port for a new server config (default: 8443).
  --listen ADDR       Listen address for a new config, for example 0.0.0.0:8443.
  --host HOST         Advertised host in the share URI for a new config.
  --config PATH       Config path (default: ~/Library/Application Support/TsubasaSharp/server.json).
  --state-file PATH   State file passed to serve (default: alongside the default config).
  --skip-verify       Skip SHA-256 verification (local development only).
  -h, --help          Show this help.

Environment:
  TSUBASA_VERSION            Default release version when --version is absent.
  TSUBASA_RELEASE_BASE_URL   Release download base (default: GitHub releases).
  TSUBASA_LATEST_URL         URL whose redirect resolves the latest version.
Plain http is accepted only for loopback test servers; https is required otherwise.
EOF
}

trim_slashes() {
  local value=$1
  while [ "${#value}" -gt 0 ] && [ "${value%/}" != "$value" ]; do value=${value%/}; done
  printf "%s" "$value"
}

validate_url() {
  local url=$1 label=$2
  case "$url" in
    https://?*) return 0 ;;
    http://127.0.0.1|http://127.0.0.1[:/]*|http://localhost|http://localhost[:/]*|http://\[::1\]|http://\[::1\][:/]*) return 0 ;;
  esac
die "$label must use https (plain http is allowed only for loopback test servers): $url"
}

curl_fetch() {
  local url=$1
  shift
  case "$url" in
    http://*) curl --proto '=http,https' --proto-redir '=http,https' "$@" "$url" ;;
    *) curl --proto '=https' --proto-redir '=https' "$@" "$url" ;;
  esac
}



normalize_version() {
  local raw=$1 value=${1#v}
  printf "%s" "$value" | grep -Eq "$SEMVER_RE" || die "invalid release version: $raw"
  printf "%s" "$value"
}

sha256_file() {
  local file=$1
  if command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$file" | awk '{ print $1 }'
  elif command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$file" | awk '{ print $1 }'
  else
    die "shasum (or sha256sum) is required (or pass --skip-verify)"
  fi
}

verify_release_archive() {
  local archive=$1 sums=$2 base expected actual
  base=${archive##*/}
  if [ "$SKIP_VERIFY" -eq 1 ]; then
    say "Warning: skipping SHA-256 verification (--skip-verify)"
    return 0
  fi
  [ -f "$sums" ] || die "SHA256SUMS was not found: $sums"
  expected=$(awk -v n="$base" '
    NF >= 2 && $2 == n { count++; value = $1 }
    END { if (count != 1) exit 1; print tolower(value) }
  ' "$sums") || die "SHA256SUMS must contain exactly one entry for $base"
  printf "%s" "$expected" | grep -Eq '^[0-9a-f]{64}$' || die "SHA256SUMS has an invalid SHA-256 for $base"
  actual=$(sha256_file "$archive")
  [ "$actual" = "$expected" ] || die "SHA-256 mismatch for $base"
  say "SHA-256 verified: $base"
}

verify_payload() {
  local payload=$1 sums="$1/SHA256SUMS" line expected rel actual
  [ -f "$sums" ] || die "the server archive does not contain SHA256SUMS"
  while IFS= read -r line || [ -n "$line" ]; do
    [ -n "$line" ] || continue
    expected=${line%%  *}
    rel=${line#*  }
    [ "$rel" != "$line" ] || die "the archive SHA256SUMS has an invalid line: $line"
    case "$rel" in
      /*|*..*) die "the archive SHA256SUMS contains an unsafe path: $rel" ;;
    esac
    printf "%s" "$expected" | grep -Eq '^[0-9a-fA-F]{64}$' || die "the archive SHA256SUMS has an invalid SHA-256 for $rel"
    [ -f "$payload/$rel" ] || die "a file listed in the archive SHA256SUMS is missing: $rel"
    actual=$(sha256_file "$payload/$rel")
    expected=$(printf "%s" "$expected" | tr 'A-F' 'a-f')
    [ "$actual" = "$expected" ] || die "archive payload checksum mismatch: $rel"
  done < "$sums"
  say "Archive payload verified with its bundled SHA256SUMS."
}

restore_links_and_release() {
  if [ "$ROLLBACK_ARMED" -eq 1 ]; then
    if [ -n "$CURRENT_PATH" ]; then
      if [ -n "$OLD_CURRENT" ]; then
        local tmp="$CURRENT_PATH.rollback.$$"
        rm -f -- "$tmp"
        if ln -s "$OLD_CURRENT" "$tmp" 2>/dev/null; then mv -f -h -- "$tmp" "$CURRENT_PATH" 2>/dev/null || true; fi
      else
        rm -f -- "$CURRENT_PATH" 2>/dev/null || true
      fi
    fi
    if [ -n "$RELEASE_DEST" ] && [ -d "$RELEASE_DEST" ]; then rm -rf -- "$RELEASE_DEST" 2>/dev/null || true; fi
    if [ -n "$BACKUP" ] && [ -d "$BACKUP/release" ] && [ -n "$RELEASE_DEST" ]; then mv "$BACKUP/release" "$RELEASE_DEST" 2>/dev/null || true; fi
    say "Previous files were restored after a failed switch."
    ROLLBACK_ARMED=0
  fi
}

cleanup() {
  if [ -n "$INCOMING" ] && [ -d "$INCOMING" ]; then rm -rf -- "$INCOMING" 2>/dev/null || true; fi
  if [ -n "$BACKUP" ] && [ -d "$BACKUP" ]; then rm -rf -- "$BACKUP" 2>/dev/null || true; fi
  if [ -n "$WORK" ] && [ -d "$WORK" ]; then rm -rf -- "$WORK" 2>/dev/null || true; fi
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version) [ "$#" -ge 2 ] || die "--version needs a value"; REQUESTED_VERSION="$2"; shift 2 ;;
    --version=*) REQUESTED_VERSION="${1#--version=}"; shift ;;
    --prefix) [ "$#" -ge 2 ] || die "--prefix needs a directory"; PREFIX="$2"; shift 2 ;;
    --prefix=*) PREFIX="${1#--prefix=}"; shift ;;
    --port) [ "$#" -ge 2 ] || die "--port needs a value"; PORT="$2"; shift 2 ;;
    --port=*) PORT="${1#--port=}"; shift ;;
    --listen) [ "$#" -ge 2 ] || die "--listen needs a value"; LISTEN="$2"; shift 2 ;;
    --listen=*) LISTEN="${1#--listen=}"; shift ;;
    --host) [ "$#" -ge 2 ] || die "--host needs a value"; ADVERT_HOST="$2"; shift 2 ;;
    --host=*) ADVERT_HOST="${1#--host=}"; shift ;;
    --config) [ "$#" -ge 2 ] || die "--config needs a path"; CONFIG="$2"; shift 2 ;;
    --config=*) CONFIG="${1#--config=}"; shift ;;
    --state-file) [ "$#" -ge 2 ] || die "--state-file needs a path"; STATE_FILE="$2"; shift 2 ;;
    --state-file=*) STATE_FILE="${1#--state-file=}"; shift ;;
    --skip-verify) SKIP_VERIFY=1; shift ;;
    -h|--help) usage; exit 0 ;;
    --) shift; break ;;
    *) printf "%s: unknown option: %s (try --help)\n" "$SELF" "$1" >&2; exit 2 ;;
  esac
done
[ "$#" -eq 0 ] || { printf "%s: unexpected arguments: %s (try --help)\n" "$SELF" "$*" >&2; exit 2; }

[ -n "$PREFIX" ] || die "--prefix must not be empty"
[ -n "$CONFIG" ] || die "--config must not be empty"
[ -n "$STATE_FILE" ] || die "--state-file must not be empty"
case "$PORT" in ""|*[!0-9]*) die "--port must be a number" ;; esac
[ "$PORT" -ge 1 ] && [ "$PORT" -le 65535 ] || die "--port must be between 1 and 65535"
[ "$(uname -s)" = "Darwin" ] || die "this installer is for macOS; use install-server-en.ps1 on Windows or install-server-en.sh on Linux"
[ "$(uname -m)" = "arm64" ] || die "this bundle supports macOS arm64 (Apple silicon) only"

RELEASE_BASE=$(trim_slashes "$RELEASE_BASE")
LATEST_URL=$(trim_slashes "$LATEST_URL")
validate_url "$RELEASE_BASE" "TSUBASA_RELEASE_BASE_URL"
validate_url "$LATEST_URL" "TSUBASA_LATEST_URL"
command -v curl >/dev/null 2>&1 || die "curl is required to download the release"
command -v tar >/dev/null 2>&1 || die "tar is required to unpack the release"
if [ "$SKIP_VERIFY" -ne 1 ] && ! command -v shasum >/dev/null 2>&1 && ! command -v sha256sum >/dev/null 2>&1; then
  die "shasum (or sha256sum) is required (or pass --skip-verify)"
fi

on_exit() {
  if [ "$ROLLBACK_ARMED" -eq 1 ]; then restore_links_and_release; fi
  cleanup
}
trap on_exit EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

if [ -z "$REQUESTED_VERSION" ]; then die "--version must not be empty"; fi
if [ "$REQUESTED_VERSION" = "latest" ]; then
  latest_url=$(curl_fetch "$LATEST_URL" -fsSIL -o /dev/null -w "%{url_effective}" || true)
  case "$latest_url" in */v?*) ;; *) die "cannot resolve the latest release version from $LATEST_URL (got: $latest_url); pass --version" ;; esac
  VERSION=$(normalize_version "${latest_url##*/}") || exit 1
else
  VERSION=$(normalize_version "$REQUESTED_VERSION") || exit 1
fi

RID=osx-arm64
asset="tsubasa-sharp-$VERSION-$RID.tar.gz"
release_url="$RELEASE_BASE/v$VERSION"
WORK=$(mktemp -d "${TMPDIR:-/tmp}/tsubasa-server-install.XXXXXX")

say "Downloading $asset from release v$VERSION..."
curl_fetch "$release_url/$asset" -fsSL --retry 3 -o "$WORK/$asset" || die "download failed: $asset"
curl_fetch "$release_url/SHA256SUMS" -fsSL --retry 3 -o "$WORK/SHA256SUMS" || die "download failed: SHA256SUMS"
verify_release_archive "$WORK/$asset" "$WORK/SHA256SUMS"

payload="$WORK/payload"
mkdir -p "$payload"
tar -xzf "$WORK/$asset" -C "$payload" || die "could not unpack $asset"
if [ "$SKIP_VERIFY" -ne 1 ]; then verify_payload "$payload"; fi
for required in tsubasa-sharp gvisor-helper VERSION; do
  [ -f "$payload/$required" ] || die "the archive does not contain $required: $asset"
done
[ -x "$payload/tsubasa-sharp" ] || die "the archive tsubasa-sharp is not executable: $asset"
archive_version=$(tr -d "\r\n" < "$payload/VERSION")
[ "$archive_version" = "$VERSION" ] || die "archive VERSION ($archive_version) does not match requested version $VERSION"

share_root="$PREFIX/share/tsubasa-sharp"
server_root="$share_root/server"
releases_root="$server_root/releases"
marker="$server_root/.tsubasa-server-marker"
marker_text="tsubasa-sharp-macos-server-install v1"
CURRENT_PATH="$server_root/current"
BIN_LINK="$PREFIX/bin/tsubasa-sharp-server"
BIN_TARGET="../share/tsubasa-sharp/server/current/tsubasa-sharp"
RELEASE_DEST="$releases_root/$VERSION"

if [ -e "$server_root" ] || [ -L "$server_root" ]; then
  [ -d "$server_root" ] && [ ! -L "$server_root" ] || die "$server_root exists and is not a directory; refusing to modify it"
  if [ -e "$marker" ]; then
    [ -f "$marker" ] && [ "$(cat "$marker")" = "$marker_text" ] || die "$marker does not identify a Tsubasa-Sharp macOS server installation; refusing to modify $server_root"
  elif [ -n "$(ls -A "$server_root" 2>/dev/null)" ]; then
    die "$server_root is not empty and is not owned by this installer; move or remove it manually, then rerun"
  fi
fi
if [ -e "$CURRENT_PATH" ] || [ -L "$CURRENT_PATH" ]; then
  [ -L "$CURRENT_PATH" ] || die "$CURRENT_PATH exists and is not a symlink; refusing to replace it"
  old_target=$(readlink "$CURRENT_PATH")
  case "$old_target" in releases/*) ;; *) die "$CURRENT_PATH points outside this server installation ($old_target); refusing to replace it" ;; esac
  OLD_CURRENT="$old_target"
fi
if [ -e "$BIN_LINK" ] || [ -L "$BIN_LINK" ]; then
  [ -L "$BIN_LINK" ] || die "$BIN_LINK exists and is not a symlink; refusing to replace it"
  [ "$(readlink "$BIN_LINK")" = "$BIN_TARGET" ] || die "$BIN_LINK is a symlink to another program ($(readlink "$BIN_LINK")); refusing to replace it"
fi
if [ -e "$RELEASE_DEST" ] && [ ! -d "$RELEASE_DEST" ]; then die "$RELEASE_DEST exists and is not a directory; refusing to modify it"; fi

mkdir -p "$releases_root"
if [ ! -d "$server_root" ]; then mkdir -p "$server_root"; chmod 755 "$server_root"; fi
if [ ! -f "$marker" ]; then printf "%s\n" "$marker_text" > "$marker"; fi

INCOMING=$(mktemp -d "$server_root/.incoming.XXXXXX")
cp -Rp "$payload/." "$INCOMING/"
chmod 755 "$INCOMING"
[ -x "$INCOMING/tsubasa-sharp" ] || die "staged tsubasa-sharp is not executable"

config_created=0
if [ -e "$CONFIG" ]; then
  [ -f "$CONFIG" ] || die "$CONFIG exists and is not a file; refusing to modify it"
  say "Existing config kept: $CONFIG"
else
  mkdir -p "$(dirname "$CONFIG")"
  mkdir -p "$(dirname "$STATE_FILE")"
  say "Creating $CONFIG (the share URI printed below contains the server password; keep it private)"
  setup_args=(setup server --port "$PORT" --config "$CONFIG")
  if [ -n "$LISTEN" ]; then setup_args+=(--listen "$LISTEN"); fi
  if [ -n "$ADVERT_HOST" ]; then setup_args+=(--host "$ADVERT_HOST"); fi
  "$INCOMING/tsubasa-sharp" "${setup_args[@]}" || die "setup server failed; no installed files were changed"
  config_created=1
fi
mkdir -p "$(dirname "$STATE_FILE")"

if [ -d "$RELEASE_DEST" ]; then
  BACKUP=$(mktemp -d "$server_root/.backup.XXXXXX")
  mv "$RELEASE_DEST" "$BACKUP/release" || die "could not move the previous release aside; no installed links were changed"
fi
if ! mv "$INCOMING" "$RELEASE_DEST"; then
  if [ -n "$BACKUP" ] && [ -d "$BACKUP/release" ]; then mv "$BACKUP/release" "$RELEASE_DEST" || true; fi
  die "could not place the new release under $RELEASE_DEST"
fi
INCOMING=""
ROLLBACK_ARMED=1

current_tmp="$server_root/.current.$$"
rm -f -- "$current_tmp"
ln -s "releases/$VERSION" "$current_tmp"
if ! mv -f -h -- "$current_tmp" "$CURRENT_PATH"; then
  say "Could not update $CURRENT_PATH; restoring previous files."
  restore_links_and_release
  die "could not activate $CURRENT_PATH"
fi
[ -x "$CURRENT_PATH/tsubasa-sharp" ] || { say "Activated binary is missing; restoring previous files."; restore_links_and_release; die "activated payload is missing tsubasa-sharp"; }

if [ ! -e "$BIN_LINK" ]; then
  mkdir -p "$PREFIX/bin"
  cmd_tmp="$PREFIX/bin/.tsubasa-sharp-server.$$"
  rm -f -- "$cmd_tmp"
  ln -s "$BIN_TARGET" "$cmd_tmp"
  if ! mv -f -h -- "$cmd_tmp" "$BIN_LINK"; then
    say "Could not create $BIN_LINK; restoring previous files."
    restore_links_and_release
    die "could not create the command link $BIN_LINK"
  fi
fi
ROLLBACK_ARMED=0

if [ -n "$BACKUP" ] && [ -d "$BACKUP" ]; then rm -rf -- "$BACKUP"; fi
BACKUP=""

say "Installed Tsubasa-Sharp server CLI $VERSION (per-user, no launchd service)."
if [ "$config_created" -eq 1 ]; then say "New server config created: $CONFIG"; else say "Server config: $CONFIG (existing config kept)"; fi
say "State file: $STATE_FILE"
say "Start the relay in the foreground with:"
printf '  "%s" serve --config "%s" --state-file "%s"\n' "$BIN_LINK" "$CONFIG" "$STATE_FILE"
say "For background service operation, wrap that command with a supervisor of your choice."
