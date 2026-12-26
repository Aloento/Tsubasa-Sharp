#!/usr/bin/env bash
# Tsubasa-Sharp one-click Linux desktop client installer.
#
# Downloads the matching desktop client archive and SHA256SUMS from GitHub
# Releases, verifies the archive, and runs its bundled install.sh. The bundled
# installer owns the per-user layout and refuses to replace unrelated files.
set -euo pipefail
umask 022

SELF=${0##*/}
REPO=Aloento/Tsubasa-Sharp
SEMVER_RE='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
REQUESTED_VERSION=${TSUBASA_VERSION:-latest}
RELEASE_BASE=${TSUBASA_RELEASE_BASE_URL:-https://github.com/$REPO/releases/download}
LATEST_URL=${TSUBASA_LATEST_URL:-https://github.com/$REPO/releases/latest}
RID=""
PREFIX=""
BIN_DIR=""
NO_DESKTOP_ENTRY=0
SKIP_VERIFY=0
WORK=""

say() { printf "%s: %s\n" "$SELF" "$*"; }
die() { printf "%s: error: %s\n" "$SELF" "$*" >&2; exit 1; }

usage() {
  cat <<EOF
Usage: bash install.sh [options]
       curl -fsSL <release>/install.sh | bash

Downloads, verifies, and installs the Tsubasa-Sharp desktop client for this
Linux machine into the current user's home directory. No root access is used.

Options:
  --version VERSION    Release version without the leading v (default: latest).
  --rid RID            linux-x64 or linux-arm64 (default: detected from uname -m).
  --prefix DIR         Passed to the bundled installer (its CLI prefix).
  --bin-dir DIR        Passed to the bundled installer (command link directory).
  --no-desktop-entry   Do not create a desktop menu entry.
  --skip-verify        Skip SHA-256 verification (local development only).
  -h, --help           Show this help.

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
  actual=$(sha256sum "$archive" | awk '{ print $1 }')
  [ "$actual" = "$expected" ] || die "SHA-256 mismatch for $base"
  say "SHA-256 verified: $base"
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version) [ "$#" -ge 2 ] || die "--version needs a value"; REQUESTED_VERSION="$2"; shift 2 ;;
    --version=*) REQUESTED_VERSION="${1#--version=}"; shift ;;
    --rid) [ "$#" -ge 2 ] || die "--rid needs a value"; RID="$2"; shift 2 ;;
    --rid=*) RID="${1#--rid=}"; shift ;;
    --prefix) [ "$#" -ge 2 ] || die "--prefix needs a directory"; PREFIX="$2"; shift 2 ;;
    --prefix=*) PREFIX="${1#--prefix=}"; shift ;;
    --bin-dir) [ "$#" -ge 2 ] || die "--bin-dir needs a directory"; BIN_DIR="$2"; shift 2 ;;
    --bin-dir=*) BIN_DIR="${1#--bin-dir=}"; shift ;;
    --no-desktop-entry) NO_DESKTOP_ENTRY=1; shift ;;
    --skip-verify) SKIP_VERIFY=1; shift ;;
    -h|--help) usage; exit 0 ;;
    --) shift; break ;;
    *) printf "%s: unknown option: %s (try --help)\n" "$SELF" "$1" >&2; exit 2 ;;
  esac
done
[ "$#" -eq 0 ] || { printf "%s: unexpected arguments: %s (try --help)\n" "$SELF" "$*" >&2; exit 2; }

[ "$(uname -s)" = "Linux" ] || die "this installer is for Linux; use install.ps1 on Windows or install.zsh on macOS"
if [ -z "$RID" ]; then
  case "$(uname -m)" in
    x86_64|amd64) RID=linux-x64 ;;
    aarch64|arm64) RID=linux-arm64 ;;
    *) die "unsupported CPU architecture: $(uname -m) (use --rid linux-x64 or linux-arm64)" ;;
  esac
fi
case "$RID" in linux-x64|linux-arm64) ;; *) die "--rid must be linux-x64 or linux-arm64" ;; esac

RELEASE_BASE=$(trim_slashes "$RELEASE_BASE")
LATEST_URL=$(trim_slashes "$LATEST_URL")
validate_url "$RELEASE_BASE" "TSUBASA_RELEASE_BASE_URL"
validate_url "$LATEST_URL" "TSUBASA_LATEST_URL"
command -v curl >/dev/null 2>&1 || die "curl is required to download the release"
command -v tar >/dev/null 2>&1 || die "tar is required to unpack the release"
if [ "$SKIP_VERIFY" -ne 1 ]; then command -v sha256sum >/dev/null 2>&1 || die "sha256sum is required (or pass --skip-verify)"; fi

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

asset="tsubasa-sharp-client-$VERSION-$RID.tar.gz"
release_url="$RELEASE_BASE/v$VERSION"
WORK=$(mktemp -d "${TMPDIR:-/tmp}/tsubasa-client-install.XXXXXX")

say "Downloading $asset from release v$VERSION..."
curl_fetch "$release_url/$asset" -fsSL --retry 3 -o "$WORK/$asset" || die "download failed: $asset"
curl_fetch "$release_url/SHA256SUMS" -fsSL --retry 3 -o "$WORK/SHA256SUMS" || die "download failed: SHA256SUMS"
verify_archive "$WORK/$asset" "$WORK/SHA256SUMS"

mkdir -p "$WORK/payload"
tar -xzf "$WORK/$asset" -C "$WORK/payload" || die "could not unpack $asset"
[ -f "$WORK/payload/install.sh" ] || die "the archive does not contain install.sh: $asset"

set --
[ -n "$PREFIX" ] && set -- "$@" --prefix "$PREFIX"
[ -n "$BIN_DIR" ] && set -- "$@" --bin-dir "$BIN_DIR"
[ "$NO_DESKTOP_ENTRY" -eq 1 ] && set -- "$@" --no-desktop-entry
[ "$SKIP_VERIFY" -eq 1 ] && set -- "$@" --skip-verify
say "Running the bundled desktop installer for $VERSION..."
( cd "$WORK/payload" && bash ./install.sh "$@" )
say "Tsubasa-Sharp desktop client $VERSION installation finished."
