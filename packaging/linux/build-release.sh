#!/usr/bin/env bash
# Build a Linux server release archive for Tsubasa-Sharp.
#
# Publishes the CLI as a self-contained NativeAOT binary for one Linux RID and
# writes a versioned tar.gz plus its .sha256 checksum under artifacts/linux.
# The publish output goes to a fresh private workspace so a failed build can
# never package a stale binary. SHA256SUMS inside the archive is written in a
# fixed file order. No signing happens unless SIGN_COMMAND is provided.

set -euo pipefail
umask 022

SELF=${0##*/}
SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
REPO_ROOT=$(cd -- "$SCRIPT_DIR/../.." && pwd -P)
PACKAGE_SRC="$REPO_ROOT/packaging/linux"
PROJECT_REL=src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj

die() { printf '%s: error: %s\n' "$SELF" "$*" >&2; exit 1; }
say() { printf '%s: %s\n' "$SELF" "$*"; }

usage() {
  cat <<'EOF'
Usage: packaging/linux/build-release.sh [OPTIONS]

Publishes src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj as a self-contained
NativeAOT binary for one Linux RID and writes:
  artifacts/linux/tsubasa-sharp-<version>-<rid>.tar.gz
  artifacts/linux/tsubasa-sharp-<version>-<rid>.tar.gz.sha256
The archive expands to tsubasa-sharp-<version>-<rid>/ containing tsubasa-sharp,
tsubasa-sharp.service, install.sh, uninstall.sh, INSTALL.txt and SHA256SUMS
(fixed order: tsubasa-sharp, tsubasa-sharp.service, install.sh, uninstall.sh,
INSTALL.txt).

Options (the uppercase environment variables are defaults):
  --rid RID           linux-x64 (default) or linux-arm64
  --version VERSION   semantic version used in the archive name and passed to
                      the build as Version; default: latest git tag without a
                      leading 'v', else 0.0.0-dev
  --commit COMMIT     source revision passed as SourceRevisionId; default:
                      git rev-parse --short=12 HEAD, else unknown
  --output-dir DIR    output directory (default: <repo>/artifacts/linux)
  -h, --help          show this help

Environment only:
  PUBLISH_AOT=1       NativeAOT publish (PLAN 5.3). Any other value is refused:
                      this pipeline does not produce dev/non-AOT packages, and
                      the hardened unit's MemoryDenyWriteExecute=yes would
                      break a CoreCLR/JIT build.
  DOTNET=dotnet       dotnet executable name or path
  SIGN_COMMAND=       optional executable invoked as
                      "$SIGN_COMMAND" <tarball> <tarball.sha256> after the two
                      files are written. This script creates no signature and
                      never marks output as signed on the hook's behalf.

Build host: Linux with the .NET SDK required by global.json, clang and zlib
development files (for example zlib1g-dev on Debian/Ubuntu). Publishing fails
without them. A failed build writes no new package and reuses no old binary.
EOF
}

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

RID=${RID:-linux-x64}
VERSION=${VERSION:-}
COMMIT=${COMMIT:-}
OUTPUT_DIR=${OUTPUT_DIR:-}
PUBLISH_AOT=${PUBLISH_AOT:-1}
DOTNET=${DOTNET:-dotnet}
SIGN_COMMAND=${SIGN_COMMAND:-}

while (($# > 0)); do
  case "$1" in
    --rid) (($# >= 2)) || die "--rid requires a value"; RID=$2; shift 2 ;;
    --rid=*) RID=${1#*=}; shift ;;
    --version) (($# >= 2)) || die "--version requires a value"; VERSION=$2; shift 2 ;;
    --version=*) VERSION=${1#*=}; shift ;;
    --commit) (($# >= 2)) || die "--commit requires a value"; COMMIT=$2; shift 2 ;;
    --commit=*) COMMIT=${1#*=}; shift ;;
    --output-dir) (($# >= 2)) || die "--output-dir requires a value"; OUTPUT_DIR=$2; shift 2 ;;
    --output-dir=*) OUTPUT_DIR=${1#*=}; shift ;;
    -h|--help) usage; exit 0 ;;
    --) shift; (($# == 0)) || die "unexpected argument: $1" ;;
    -*) die "unknown option: $1 (try --help)" ;;
    *) die "unexpected argument: $1 (try --help)" ;;
  esac
done

case "$RID" in
  linux-x64|linux-arm64) ;;
  *) die "unsupported --rid '$RID' (supported: linux-x64, linux-arm64)" ;;
esac

case "$PUBLISH_AOT" in
  1|true|TRUE|yes|YES|on|ON) ;;
  0|false|FALSE|no|NO|off|OFF)
    die "PUBLISH_AOT=$PUBLISH_AOT is refused: release packages are NativeAOT-only (PLAN 5.3) and the hardened unit's MemoryDenyWriteExecute=yes breaks CoreCLR/JIT builds; use 'dotnet run' or a local build for CoreCLR development"
    ;;
  *) die "PUBLISH_AOT must be 1 (NativeAOT); got '$PUBLISH_AOT'" ;;
esac

if [[ -z "$VERSION" ]]; then
  if command -v git >/dev/null 2>&1; then
    VERSION=$(git -C "$REPO_ROOT" describe --tags --abbrev=0 2>/dev/null || true)
  fi
  VERSION=${VERSION#v}
  [[ -n "$VERSION" ]] || VERSION=0.0.0-dev
fi
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+(\.[0-9]+)?(-[0-9A-Za-z][0-9A-Za-z.-]*)?$ ]] || die "VERSION must look like 1.0, 1.0.0 or 1.0.0-preview.1 (no leading 'v', no build metadata): '$VERSION'"
((${#VERSION} <= 64)) || die "VERSION is too long (> 64 characters)"

if [[ -z "$COMMIT" ]]; then
  if command -v git >/dev/null 2>&1; then
    COMMIT=$(git -C "$REPO_ROOT" rev-parse --short=12 HEAD 2>/dev/null || true)
  fi
  [[ -n "$COMMIT" ]] || COMMIT=unknown
fi
[[ "$COMMIT" =~ ^[0-9A-Za-z][0-9A-Za-z._-]*$ ]] || die "COMMIT may contain only letters, digits, '.', '_' and '-' and must start with a letter or digit: '$COMMIT'"
((${#COMMIT} <= 128)) || die "COMMIT is too long (> 128 characters)"

for required in install.sh uninstall.sh tsubasa-sharp.service INSTALL.txt; do
  [[ -f "$PACKAGE_SRC/$required" ]] || die "missing packaging source: $PACKAGE_SRC/$required"
done

# NativeAOT for Linux needs a Linux linker and headers; do not let a later
# opaque failure or a stale output slip through.
[[ "$(uname -s)" == "Linux" ]] || die "NativeAOT Linux packages must be built on Linux with clang and zlib development files; host is $(uname -s)"
[[ -n "$DOTNET" ]] || die "DOTNET must name the dotnet executable"
command -v "$DOTNET" >/dev/null 2>&1 || die "dotnet SDK not found ('$DOTNET'); install the .NET SDK required by global.json"
command -v clang >/dev/null 2>&1 || die "clang not found; install clang (NativeAOT needs a C toolchain and linker)"
if command -v pkg-config >/dev/null 2>&1 && pkg-config --exists zlib 2>/dev/null; then
  :
elif [[ -f /usr/include/zlib.h || -f /usr/local/include/zlib.h ]]; then
  :
else
  die "zlib development files not found; install zlib1g-dev (Debian/Ubuntu) or zlib-devel (Fedora)"
fi

if [[ -z "$OUTPUT_DIR" ]]; then
  OUTPUT_DIR="$REPO_ROOT/artifacts/linux"
fi
mkdir -p -- "$OUTPUT_DIR" || die "could not create output directory: $OUTPUT_DIR"
OUTPUT_DIR=$(cd -- "$OUTPUT_DIR" && pwd -P) || die "could not resolve output directory"

PACKAGE_NAME="tsubasa-sharp-${VERSION}-${RID}"
TAR_NAME="${PACKAGE_NAME}.tar.gz"
SUM_NAME="${TAR_NAME}.sha256"

# Everything temporary lives in one fresh private directory under the output
# directory, so packaging never picks up a binary from an earlier run and the
# final rename stays on the same filesystem.
WORK_DIR=$(mktemp -d "$OUTPUT_DIR/.build.${RID}.XXXXXX") || die "could not create build workspace under $OUTPUT_DIR"
cleanup() { rm -rf -- "$WORK_DIR" 2>/dev/null || true; }
trap cleanup EXIT

PUBLISH_DIR="$WORK_DIR/publish"
STAGE_ROOT="$WORK_DIR/stage"
STAGE_DIR="$STAGE_ROOT/$PACKAGE_NAME"
TMP_TAR="$WORK_DIR/package.tar.gz"
TMP_SUM="$WORK_DIR/package.tar.gz.sha256"

say "Publishing NativeAOT (Release, self-contained, $RID, version $VERSION, commit $COMMIT)"
(
  cd "$REPO_ROOT"
  "$DOTNET" publish "$PROJECT_REL" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:PublishAot=true \
    -p:Version="$VERSION" \
    -p:SourceRevisionId="$COMMIT" \
    -o "$PUBLISH_DIR" \
    --nologo
) || die "dotnet publish failed; no new package was produced (existing files in $OUTPUT_DIR were not touched)"

# The project's AssemblyName is TsubasaSharp.Cli today; accept either publish
# name and always stage the installed command name tsubasa-sharp.
BIN_SRC=""
for candidate in tsubasa-sharp TsubasaSharp.Cli; do
  if [[ -f "$PUBLISH_DIR/$candidate" ]]; then
    BIN_SRC="$PUBLISH_DIR/$candidate"
    break
  fi
done
[[ -n "$BIN_SRC" ]] || die "dotnet publish succeeded but neither 'tsubasa-sharp' nor 'TsubasaSharp.Cli' was found in $PUBLISH_DIR"
[[ -s "$BIN_SRC" ]] || die "published binary is empty: $BIN_SRC"

# Refuse a wrong-host or wrong-architecture file: ELF magic 7f 45 4c 46, then
# e_machine 3e 00 for x86-64 or b7 00 for AArch64 (little-endian, both RIDs).
magic=$(LC_ALL=C od -An -tx1 -N4 "$BIN_SRC" | tr -d ' \n\r')
[[ "$magic" == "7f454c46" ]] || die "published file is not a Linux ELF executable (magic '$magic'); refusing to package"
machine=$(LC_ALL=C od -An -tx1 -j18 -N2 "$BIN_SRC" | tr -d ' \n\r')
case "$RID" in
  linux-x64) expected_machine=3e00 ;;
  linux-arm64) expected_machine=b700 ;;
esac
[[ "$machine" == "$expected_machine" ]] || die "published ELF machine '$machine' does not match $RID (expected '$expected_machine'); refusing to package"

say "Staging $PACKAGE_NAME"
mkdir -p -- "$STAGE_DIR"
install -m 0755 -- "$BIN_SRC" "$STAGE_DIR/tsubasa-sharp"
install -m 0755 -- "$PACKAGE_SRC/install.sh" "$STAGE_DIR/install.sh"
install -m 0755 -- "$PACKAGE_SRC/uninstall.sh" "$STAGE_DIR/uninstall.sh"
install -m 0644 -- "$PACKAGE_SRC/tsubasa-sharp.service" "$STAGE_DIR/tsubasa-sharp.service"
install -m 0644 -- "$PACKAGE_SRC/INSTALL.txt" "$STAGE_DIR/INSTALL.txt"

# Fixed order makes SHA256SUMS byte-for-byte stable for the same staged files.
PACKAGE_FILES=(tsubasa-sharp tsubasa-sharp.service install.sh uninstall.sh INSTALL.txt)
: > "$STAGE_DIR/SHA256SUMS"
for name in "${PACKAGE_FILES[@]}"; do
  hash=$(sha256_of "$STAGE_DIR/$name") || {
    rc=$?
    if ((rc == 127)); then die "no SHA-256 tool found (need sha256sum, shasum or openssl)"; fi
    die "could not compute SHA-256 for $name"
  }
  printf '%s  %s\n' "$hash" "$name" >> "$STAGE_DIR/SHA256SUMS"
done
chmod 0644 "$STAGE_DIR/SHA256SUMS"

say "Creating $TAR_NAME"
tar -czf "$TMP_TAR" -C "$STAGE_ROOT" "$PACKAGE_NAME" || die "tar failed; no new package was produced"
tar_hash=$(sha256_of "$TMP_TAR") || die "could not compute SHA-256 of $TAR_NAME"
printf '%s  %s\n' "$tar_hash" "$TAR_NAME" > "$TMP_SUM"

mv -fT -- "$TMP_TAR" "$OUTPUT_DIR/$TAR_NAME"
mv -fT -- "$TMP_SUM" "$OUTPUT_DIR/$SUM_NAME"

if [[ -n "$SIGN_COMMAND" ]]; then
  command -v "$SIGN_COMMAND" >/dev/null 2>&1 || die "SIGN_COMMAND is not an executable command: $SIGN_COMMAND (artifacts exist, but no signing hook ran)"
  say "Running signature hook: $SIGN_COMMAND"
  "$SIGN_COMMAND" "$OUTPUT_DIR/$TAR_NAME" "$OUTPUT_DIR/$SUM_NAME" || die "SIGN_COMMAND failed (artifacts exist, but the signing hook did not complete)"
  say "Signature hook completed; this script itself neither creates nor verifies signatures"
else
  say "No signature was created (set SIGN_COMMAND to run an external signing hook; SHA-256 alone is not a signature)"
fi

say "Built $OUTPUT_DIR/$TAR_NAME"
say "Built $OUTPUT_DIR/$SUM_NAME"
say "Flavor: NativeAOT Release, self-contained, RID $RID, version $VERSION, commit $COMMIT"
