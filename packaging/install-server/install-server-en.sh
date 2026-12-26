#!/usr/bin/env bash
# Tsubasa-Sharp one-click Linux server installer (English).
#
# Works online (downloads the matching NativeAOT server archive and SHA256SUMS
# from GitHub Releases) or offline (place SHA256SUMS and the archive next to
# this script, or pass --archive). After verifying the checksum it runs the
# bundled install.sh, creates /etc/tsubasa-sharp/server.json if missing, runs
# `rollout bootstrap` to start and health-check the systemd unit, enables the
# unit at boot and prints next steps. Requires curl, tar, sha256sum and sudo.
set -euo pipefail
umask 022

SELF=${0##*/}
SCRIPT_PATH=${BASH_SOURCE[0]:-}
if [ -n "$SCRIPT_PATH" ] && [ -f "$SCRIPT_PATH" ]; then
  SCRIPT_DIR=$(cd -- "$(dirname -- "$SCRIPT_PATH")" && pwd -P)
  HAVE_SCRIPT_FILE=1
else
  # Piped execution (curl ... | bash) has no script directory; never guess local archives from $PWD.
  SCRIPT_DIR=$PWD
  HAVE_SCRIPT_FILE=0
fi
REPO=Aloento/Tsubasa-Sharp
ROLLOUT_STATE=/var/lib/tsubasa-sharp/rollout/state.json
SEMVER_RE='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
REQUESTED_VERSION=${TSUBASA_VERSION:-latest}
RELEASE_BASE=${TSUBASA_RELEASE_BASE_URL:-https://github.com/$REPO/releases/download}
LATEST_URL=${TSUBASA_LATEST_URL:-https://github.com/$REPO/releases/latest}
RID=""
ARCHIVE=""
PORT=443
LISTEN=""
ADVERT_HOST=""
NO_SERVICE=0
SKIP_VERIFY=0

say() { printf "%s: %s\n" "$SELF" "$*"; }
die() { printf "%s: error: %s\n" "$SELF" "$*" >&2; exit 1; }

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



usage() {
  cat <<EOF
Usage: sudo bash install-server-en.sh [options]
       curl -fsSL <release>/install-server-en.sh | sudo bash

Downloads and installs the Tsubasa-Sharp Linux server for this machine, then
starts it as the systemd unit tsubasa-sharp.service and enables it at boot.

Options:
  --version VERSION   Release version without the leading v (default: latest release).
  --rid RID           linux-x64 or linux-arm64 (default: detected from uname -m).
  --archive PATH      Use this server archive instead of downloading.
  --port PORT         UDP listen port for a new server config (default: 443).
  --listen ADDR       Listen address for a new config, e.g. 0.0.0.0:443.
  --host HOST         Advertised host in the share URI for a new config.
  --no-service        Install files only; skip config creation, bootstrap and enable.
  --skip-verify       Skip SHA-256 verification (local development only).
  -h, --help          Show this help.

Environment:
  TSUBASA_VERSION            Default release version when --version is absent.
  TSUBASA_RELEASE_BASE_URL   Release download base (default: GitHub releases).
  TSUBASA_LATEST_URL         URL whose redirect resolves the latest version.
Plain http is accepted only for loopback test servers; https is required otherwise.

Offline use: put install-server-en.sh, SHA256SUMS and
tsubasa-sharp-<version>-linux-<arch>.tar.gz in one directory and run the script.
Existing /etc/tsubasa-sharp/server.json is never overwritten.
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version) [ "$#" -ge 2 ] || die "--version needs a value"; REQUESTED_VERSION="$2"; shift 2 ;;
    --version=*) REQUESTED_VERSION="${1#--version=}"; shift ;;
    --rid) [ "$#" -ge 2 ] || die "--rid needs a value"; RID="$2"; shift 2 ;;
    --rid=*) RID="${1#--rid=}"; shift ;;
    --archive) [ "$#" -ge 2 ] || die "--archive needs a path"; ARCHIVE="$2"; shift 2 ;;
    --archive=*) ARCHIVE="${1#--archive=}"; shift ;;
    --port) [ "$#" -ge 2 ] || die "--port needs a value"; PORT="$2"; shift 2 ;;
    --port=*) PORT="${1#--port=}"; shift ;;
    --listen) [ "$#" -ge 2 ] || die "--listen needs a value"; LISTEN="$2"; shift 2 ;;
    --listen=*) LISTEN="${1#--listen=}"; shift ;;
    --host) [ "$#" -ge 2 ] || die "--host needs a value"; ADVERT_HOST="$2"; shift 2 ;;
    --host=*) ADVERT_HOST="${1#--host=}"; shift ;;
    --no-service) NO_SERVICE=1; shift ;;
    --skip-verify) SKIP_VERIFY=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "$SELF: unknown option: $1 (try --help)" >&2; exit 2 ;;
  esac
done

REQUESTED_VERSION=${REQUESTED_VERSION#v}
case "$PORT" in ""|*[!0-9]*) die "--port must be a number" ;; esac
if [ "$REQUESTED_VERSION" != latest ]; then
  printf "%s" "$REQUESTED_VERSION" | grep -Eq "$SEMVER_RE" || die "invalid release version: $REQUESTED_VERSION"
fi
RELEASE_BASE=$(trim_slashes "$RELEASE_BASE")
LATEST_URL=$(trim_slashes "$LATEST_URL")
validate_url "$RELEASE_BASE" "TSUBASA_RELEASE_BASE_URL"
validate_url "$LATEST_URL" "TSUBASA_LATEST_URL"

if [ "$(uname -s)" != "Linux" ]; then
  die "this installer is for Linux; use install-server-en.ps1 on Windows"
fi
if [ -z "$RID" ]; then
  machine=$(uname -m)
  case "$machine" in
    x86_64|amd64) RID=linux-x64 ;;
    aarch64|arm64) RID=linux-arm64 ;;
    *) die "unsupported CPU architecture: $machine (use --rid linux-x64 or linux-arm64)" ;;
  esac
fi
case "$RID" in linux-x64|linux-arm64) ;; *) die "--rid must be linux-x64 or linux-arm64" ;; esac
ARCH_SUFFIX=${RID#linux-}

WORK=""
cleanup() { if [ -n "$WORK" ] && [ -d "$WORK" ]; then rm -rf -- "$WORK"; fi; }
trap cleanup EXIT

VERSION=""
if [ -z "$ARCHIVE" ] && [ "$HAVE_SCRIPT_FILE" -eq 1 ]; then
  # Look for a matching archive next to this script (offline use only).
  if [ "$REQUESTED_VERSION" = latest ]; then
    shopt -s nullglob
    candidates=("$SCRIPT_DIR"/tsubasa-sharp-[0-9]*-linux-"$ARCH_SUFFIX".tar.gz)
    shopt -u nullglob
  else
    candidates=("$SCRIPT_DIR/tsubasa-sharp-$REQUESTED_VERSION-$RID.tar.gz")
  fi
  if [ "${#candidates[@]}" -gt 1 ]; then
    die "multiple local server archives found in $SCRIPT_DIR; pass --archive or --version"
  elif [ "${#candidates[@]}" -eq 1 ]; then
    ARCHIVE=${candidates[0]}
    base=${ARCHIVE##*/}
    base=${base#tsubasa-sharp-}
    VERSION=${base%-$RID.tar.gz}
    say "Using local archive: $ARCHIVE"
  fi
fi

if [ -n "$ARCHIVE" ]; then
  [ -f "$ARCHIVE" ] || die "archive not found: $ARCHIVE"
  if [ -z "$VERSION" ]; then
    base=${ARCHIVE##*/}
    if [ "$REQUESTED_VERSION" != latest ]; then
      VERSION=$REQUESTED_VERSION
    else
      VERSION=${base#tsubasa-sharp-}
      VERSION=${VERSION%-$RID.tar.gz}
      [ "$VERSION" != "$base" ] || die "cannot infer the version from $base; pass --version"
      printf "%s" "$VERSION" | grep -Eq "$SEMVER_RE" || die "cannot infer a valid version from $base; pass --version"
    fi
  fi
else
  command -v curl >/dev/null 2>&1 || die "curl is required to download the release"
  if [ "$REQUESTED_VERSION" = latest ]; then
    latest_url=$(curl_fetch "$LATEST_URL" -fsSIL -o /dev/null -w "%{url_effective}" || true)
    case "$latest_url" in */v?*) ;; *) die "cannot resolve the latest release version from $LATEST_URL (got: $latest_url); pass --version" ;; esac
    VERSION=${latest_url##*/}
    VERSION=${VERSION#v}
    printf "%s" "$VERSION" | grep -Eq "$SEMVER_RE" || die "invalid release version from latest redirect: $latest_url; pass --version"
  else
    VERSION=$REQUESTED_VERSION
  fi
  asset="tsubasa-sharp-$VERSION-$RID.tar.gz"
  WORK=$(mktemp -d "${TMPDIR:-/tmp}/tsubasa-server-install.XXXXXX")
  say "Downloading $asset from release v$VERSION..."
  curl_fetch "$RELEASE_BASE/v$VERSION/$asset" -fsSL --retry 3 -o "$WORK/$asset" || die "download failed: $asset"
  curl_fetch "$RELEASE_BASE/v$VERSION/SHA256SUMS" -fsSL --retry 3 -o "$WORK/SHA256SUMS" || die "download failed: SHA256SUMS"
  ARCHIVE=$WORK/$asset
fi

base=${ARCHIVE##*/}
if [ "$SKIP_VERIFY" -eq 1 ]; then
  say "Warning: skipping SHA-256 verification (--skip-verify)"
else
  command -v sha256sum >/dev/null 2>&1 || die "sha256sum is required (or pass --skip-verify)"
  sums="$(dirname "$ARCHIVE")/SHA256SUMS"
  [ -f "$sums" ] || sums="$SCRIPT_DIR/SHA256SUMS"
  expected=""
  if [ -f "$sums" ]; then
    expected=$(awk -v n="$base" '
      NF >= 2 && $2 == n { count++; value = $1 }
      END { if (count != 1) exit 1; print tolower(value) }
    ' "$sums") || die "SHA256SUMS must contain exactly one entry for $base"
  elif [ -f "$ARCHIVE.sha256" ]; then
    expected=$(awk 'NR == 1 { print $1 }' "$ARCHIVE.sha256")
    [ -n "$expected" ] || die "no SHA-256 entry found for $base (looked for SHA256SUMS and $base.sha256); pass --skip-verify only for local development builds"
  else
    die "no SHA-256 entry found for $base (looked for SHA256SUMS and $base.sha256); pass --skip-verify only for local development builds"
  fi
  printf "%s" "$expected" | grep -Eq '^[0-9a-f]{64}$' || die "SHA256SUMS has an invalid SHA-256 for $base"
  actual=$(sha256sum "$ARCHIVE" | awk '{ print $1 }')
  [ "$actual" = "$expected" ] || die "SHA-256 mismatch for $base"
  say "SHA-256 verified: $base"
fi

[ -n "$WORK" ] || WORK=$(mktemp -d "${TMPDIR:-/tmp}/tsubasa-server-install.XXXXXX")
mkdir -p "$WORK/payload"
tar -xzf "$ARCHIVE" -C "$WORK/payload"
[ -f "$WORK/payload/install.sh" ] || die "the archive does not contain install.sh: $base"
[ -f "$WORK/payload/VERSION" ] || die "the archive does not contain VERSION: $base"
archive_version=$(tr -d "\r\n" < "$WORK/payload/VERSION")
printf "%s" "$archive_version" | grep -Eq "$SEMVER_RE" || die "the archive VERSION is not valid semantic versioning: $base"
[ "$archive_version" = "$VERSION" ] || die "archive VERSION ($archive_version) does not match requested version $VERSION"

if [ "$(id -u)" -eq 0 ]; then SUDO=""; elif command -v sudo >/dev/null 2>&1; then SUDO=sudo; else die "root privileges are required and sudo was not found"; fi

# install.sh seeds a new payload without taking over an existing rollout ledger, and bootstrap would
# only restart the recorded release. Refuse before touching anything rather than report the new
# version as installed while the old release stays active.
if $SUDO test -e "$ROLLOUT_STATE"; then
  die "an existing rollout ledger was found at $ROLLOUT_STATE. This installer only starts a fresh installation; no files or services were changed. Update an installed server with the signed rollout workflow (sudo tsubasa-sharp upgrade --manifest PATH --artifact-dir DIR) instead of re-running this installer."
fi

say "Installing files for version $VERSION (install.sh does not start the service)... "
if [ "$SKIP_VERIFY" -eq 1 ]; then
  ( cd "$WORK/payload" && $SUDO bash ./install.sh --skip-verify )
else
  ( cd "$WORK/payload" && $SUDO bash ./install.sh )
fi

if [ "$NO_SERVICE" -eq 1 ]; then
  cat <<EOF
Files installed only (--no-service). Next steps:
  1. sudo tsubasa-sharp setup server --port $PORT
  2. sudo tsubasa-sharp rollout bootstrap --version $VERSION --release-dir /usr/local/lib/tsubasa-sharp/releases/$VERSION
  3. sudo systemctl enable tsubasa-sharp.service
No config was created, the service was not started and no firewall rules were changed.
EOF
  exit 0
fi

CONFIG=/etc/tsubasa-sharp/server.json
if [ ! -f "$CONFIG" ]; then
  say "Creating $CONFIG (the share URI printed below contains the server password; keep it private)"
  setup_args=(setup server --port "$PORT" --config "$CONFIG")
  [ -n "$LISTEN" ] && setup_args+=(--listen "$LISTEN")
  [ -n "$ADVERT_HOST" ] && setup_args+=(--host "$ADVERT_HOST")
  $SUDO tsubasa-sharp "${setup_args[@]}"
else
  say "Existing config kept: $CONFIG"
fi

say "Starting and health-checking tsubasa-sharp.service via rollout bootstrap..."
$SUDO tsubasa-sharp rollout bootstrap --version "$VERSION" --release-dir "/usr/local/lib/tsubasa-sharp/releases/$VERSION"
$SUDO systemctl enable tsubasa-sharp.service
$SUDO systemctl --no-pager --lines=0 status tsubasa-sharp.service || true

cat <<EOF
Installed Tsubasa-Sharp server $VERSION.
Next steps:
  1. Share the server URI printed by setup server only with people who should connect.
  2. Check the service: sudo tsubasa-sharp doctor && sudo tsubasa-sharp rollout status
  3. Follow logs: sudo journalctl -u tsubasa-sharp.service -f
  4. If clients connect from other hosts, allow UDP port $PORT in your firewall yourself.
  5. Uninstall files: sudo bash /usr/local/lib/tsubasa-sharp/uninstall.sh
No firewall rules were changed by this script.
EOF
