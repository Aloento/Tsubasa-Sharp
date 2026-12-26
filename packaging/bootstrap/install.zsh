#!/bin/zsh
# Tsubasa-Sharp one-click macOS desktop client installer (Apple silicon).
#
# Downloads the matching desktop client archive and SHA256SUMS from GitHub
# Releases, verifies the archive, and runs its bundled install.zsh. The bundled
# installer owns the per-user layout and refuses to replace unrelated files.
set -euo pipefail
umask 022

SELF=${0##*/}
REPO=Aloento/Tsubasa-Sharp
SEMVER_RE='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
REQUESTED_VERSION=${TSUBASA_VERSION:-latest}
RELEASE_BASE=${TSUBASA_RELEASE_BASE_URL:-https://github.com/$REPO/releases/download}
LATEST_URL=${TSUBASA_LATEST_URL:-https://github.com/$REPO/releases/latest}
PREFIX=""
APP_DIR=""
NO_APP=0
SKIP_VERIFY=0
WORK=""

say() { printf "%s: %s\n" "$SELF" "$*"; }
die() { printf "%s: error: %s\n" "$SELF" "$*" >&2; exit 1; }

usage() {
  cat <<EOF
Usage: zsh install.zsh [options]
       curl -fsSL <release>/install.zsh | zsh

Downloads, verifies, and installs the Tsubasa-Sharp desktop client for this
macOS arm64 machine into the current user's home directory. No sudo is used.

Options:
  --version VERSION   Release version without the leading v (default: latest).
  --prefix DIR        CLI prefix passed to the bundled installer (default: ~/.local).
  --app-dir DIR       Application directory passed to the bundled installer.
  --no-app            Install the CLI only (--cli-only is also accepted).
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
  local archive=$1
  if command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$archive" | awk '{ print $1 }'
  elif command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$archive" | awk '{ print $1 }'
  else
    die "shasum (or sha256sum) is required (or pass --skip-verify)"
  fi
}

verify_archive() {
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

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version) [ "$#" -ge 2 ] || die "--version needs a value"; REQUESTED_VERSION="$2"; shift 2 ;;
    --version=*) REQUESTED_VERSION="${1#--version=}"; shift ;;
    --prefix) [ "$#" -ge 2 ] || die "--prefix needs a directory"; PREFIX="$2"; shift 2 ;;
    --prefix=*) PREFIX="${1#--prefix=}"; shift ;;
    --app-dir) [ "$#" -ge 2 ] || die "--app-dir needs a directory"; APP_DIR="$2"; shift 2 ;;
    --app-dir=*) APP_DIR="${1#--app-dir=}"; shift ;;
    --no-app|--cli-only) NO_APP=1; shift ;;
    --skip-verify) SKIP_VERIFY=1; shift ;;
    -h|--help) usage; exit 0 ;;
    --) shift; break ;;
    *) printf "%s: unknown option: %s (try --help)\n" "$SELF" "$1" >&2; exit 2 ;;
  esac
done
[ "$#" -eq 0 ] || { printf "%s: unexpected arguments: %s (try --help)\n" "$SELF" "$*" >&2; exit 2; }

[ "$(uname -s)" = "Darwin" ] || die "this installer is for macOS; use install.ps1 on Windows or install.sh on Linux"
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

cleanup() { if [ -n "$WORK" ] && [ -d "$WORK" ]; then rm -rf -- "$WORK"; fi; }
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

REQUESTED_VERSION=${REQUESTED_VERSION#v}
if [ "$REQUESTED_VERSION" = "latest" ]; then
  latest_url=$(curl_fetch "$LATEST_URL" -fsSIL -o /dev/null -w "%{url_effective}" || true)
  case "$latest_url" in */v?*) ;; *) die "cannot resolve the latest release version from $LATEST_URL (got: $latest_url); pass --version" ;; esac
  VERSION=$(normalize_version "${latest_url##*/}") || exit 1
else
  VERSION=$(normalize_version "$REQUESTED_VERSION") || exit 1
fi

RID=osx-arm64
asset="tsubasa-sharp-client-$VERSION-$RID.tar.gz"
release_url="$RELEASE_BASE/v$VERSION"
WORK=$(mktemp -d "${TMPDIR:-/tmp}/tsubasa-client-install.XXXXXX")

say "Downloading $asset from release v$VERSION..."
curl_fetch "$release_url/$asset" -fsSL --retry 3 -o "$WORK/$asset" || die "download failed: $asset"
curl_fetch "$release_url/SHA256SUMS" -fsSL --retry 3 -o "$WORK/SHA256SUMS" || die "download failed: SHA256SUMS"
verify_archive "$WORK/$asset" "$WORK/SHA256SUMS"

mkdir -p "$WORK/payload"
tar -xzf "$WORK/$asset" -C "$WORK/payload" || die "could not unpack $asset"
[ -f "$WORK/payload/install.zsh" ] || die "the archive does not contain install.zsh: $asset"

set --
if [ -n "$PREFIX" ]; then set -- "$@" --prefix "$PREFIX"; fi
if [ -n "$APP_DIR" ]; then set -- "$@" --app-dir "$APP_DIR"; fi
if [ "$NO_APP" -eq 1 ]; then set -- "$@" --no-app; fi
if [ "$SKIP_VERIFY" -eq 1 ]; then set -- "$@" --skip-verify; fi
say "Running the bundled desktop installer for $VERSION..."
( cd "$WORK/payload" && zsh ./install.zsh "$@" )
say "Tsubasa-Sharp desktop client $VERSION installation finished."
