#!/usr/bin/env bash
# Build a Linux server release archive for Tsubasa-Sharp.
#
# Publishes the CLI as a self-contained NativeAOT binary for one Linux RID and
# writes a versioned tar.gz plus its .sha256 checksum under artifacts/linux.
# The tar.gz is a FLAT payload: tsubasa-sharp, gvisor-helper, VERSION,
# tsubasa-sharp.service, install.sh, uninstall.sh and INSTALL.txt are at the
# archive root (no directory wrapper), together with SHA256SUMS. That lets the same archive act
# as the install bundle (unpack into an empty directory, run ./install.sh) and
# as the artifact referenced by a signed rollout upgrade manifest (the rollout
# extractor requires the payload files at the archive root).
# The publish output goes to a fresh private workspace so a failed build can
# never package a stale binary. SHA256SUMS inside the archive is written in a
# fixed file order. No signing happens unless SIGN_COMMAND is provided; this
# script never creates a release manifest or a signing key.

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
The archive is FLAT (no top-level directory): tsubasa-sharp, gvisor-helper,
VERSION, tsubasa-sharp.service, install.sh, uninstall.sh, INSTALL.txt and
SHA256SUMS are at the archive root. Unpack it into an empty directory before running
./install.sh. The same tar.gz is the payload layout expected at the root of a
signed rollout upgrade manifest artifact; this script does not create signed
manifests. SHA256SUMS lists the seven payload files in this fixed order:
tsubasa-sharp, gvisor-helper, VERSION, tsubasa-sharp.service, install.sh,
uninstall.sh, INSTALL.txt. The archive also contains SHA256SUMS itself
(unhashed) so a
freshly unpacked release can be verified by install.sh without extra files.

The gvisor-helper is built separately by scripts/native/build-gvisor-helper.sh.
The script accepts it from the dotnet publish output directory or from
native/<rid>/gvisor-helper in this checkout and verifies it is a Linux ELF for
the selected RID before packaging.

Options (the uppercase environment variables are defaults):
  --rid RID           linux-x64 (default) or linux-arm64
  --version VERSION   strict three-part SemVer 2.0.0 (optional -prerelease, no
                      build metadata) used in the archive name, written to the
                      archive's VERSION file and passed to the build as Version;
                      default: latest git tag without a leading 'v', else
                      0.0.0-dev. Rollout bootstrap rejects 1.0 or v1.0.0.
  --commit COMMIT     source revision passed as SourceRevisionId; default:
                      git rev-parse --short=12 HEAD, else unknown
  --output-dir DIR    output directory (default: <repo>/artifacts/linux)
  -h, --help          show this help

Environment only:
  PUBLISH_AOT=1       NativeAOT publish. Any other value is refused:
                      this pipeline does not produce dev/non-AOT packages, and
                      the hardened unit's MemoryDenyWriteExecute=yes would
                      break a CoreCLR/JIT build.
  DOTNET=dotnet       dotnet executable name or path
  SIGN_COMMAND=       optional executable invoked as
                      "$SIGN_COMMAND" <tarball> <tarball.sha256> after the two
                      files are written. This script creates no signature and
                      never marks output as signed on the hook's behalf. The
                      hook is not a manifest generator; signed release
                      manifests and their keys are operator-provided.

Build host: Linux with the .NET SDK required by global.json, clang and zlib
development files (for example zlib1g-dev on Debian/Ubuntu). Publishing fails
without them. A failed build writes no new package and reuses no old binary.
EOF
}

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
    die "PUBLISH_AOT=$PUBLISH_AOT is refused: release packages are NativeAOT-only and the hardened unit's MemoryDenyWriteExecute=yes breaks CoreCLR/JIT builds; use 'dotnet run' or a local build for CoreCLR development"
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
is_strict_semver "$VERSION" || die "VERSION must be strict 3-part SemVer 2.0.0 (for example 1.2.3 or 1.2.3-rc.1; no leading 'v', no build metadata, no leading zeros) because rollout bootstrap requires it: '$VERSION'"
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
STAGE_DIR="$WORK_DIR/package"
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

# The default gVisor netstack needs its helper next to the installed CLI.
# Accept it from the publish output or a locally built native/<rid> copy.
HELPER_SRC=""
for candidate in "$PUBLISH_DIR/gvisor-helper" "$REPO_ROOT/native/$RID/gvisor-helper"; do
  if [[ -f "$candidate" ]]; then
    HELPER_SRC="$candidate"
    break
  fi
done
[[ -n "$HELPER_SRC" ]] || die "gvisor-helper was not found for $RID; build it with scripts/native/build-gvisor-helper.sh $RID (or place it in the publish output directory) before packaging"
[[ -s "$HELPER_SRC" ]] || die "gvisor-helper is empty: $HELPER_SRC"

check_linux_elf_machine() {
  local label=$1 file=$2 magic machine
  magic=$(LC_ALL=C od -An -tx1 -N4 "$file" | tr -d ' \n\r')
  [[ "$magic" == "7f454c46" ]] || die "$label is not a Linux ELF executable (magic '$magic'); refusing to package"
  machine=$(LC_ALL=C od -An -tx1 -j18 -N2 "$file" | tr -d ' \n\r')
  [[ "$machine" == "$expected_machine" ]] || die "$label ELF machine '$machine' does not match $RID (expected '$expected_machine'); refusing to package"
}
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
check_linux_elf_machine "gvisor-helper" "$HELPER_SRC"

say "Staging flat payload for $PACKAGE_NAME"
mkdir -p -- "$STAGE_DIR"
install -m 0755 -- "$BIN_SRC" "$STAGE_DIR/tsubasa-sharp"
install -m 0755 -- "$HELPER_SRC" "$STAGE_DIR/gvisor-helper"
printf '%s\n' "$VERSION" > "$STAGE_DIR/VERSION"
chmod 0644 "$STAGE_DIR/VERSION"
install -m 0755 -- "$PACKAGE_SRC/install.sh" "$STAGE_DIR/install.sh"
install -m 0755 -- "$PACKAGE_SRC/uninstall.sh" "$STAGE_DIR/uninstall.sh"
install -m 0644 -- "$PACKAGE_SRC/tsubasa-sharp.service" "$STAGE_DIR/tsubasa-sharp.service"
install -m 0644 -- "$PACKAGE_SRC/INSTALL.txt" "$STAGE_DIR/INSTALL.txt"

# Fixed order makes SHA256SUMS byte-for-byte stable for the same staged files.
PACKAGE_FILES=(tsubasa-sharp gvisor-helper VERSION tsubasa-sharp.service install.sh uninstall.sh INSTALL.txt)
# SHA256SUMS cannot contain its own hash; every other staged file is listed in
# it. The archive must ship SHA256SUMS itself as the eighth root entry so a
# stock unpacked release can run install.sh's verification without a workaround.
ARCHIVE_FILES=("${PACKAGE_FILES[@]}" SHA256SUMS)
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

say "Creating $TAR_NAME (flat payload at the archive root)"
tar -czf "$TMP_TAR" -C "$STAGE_DIR" "${ARCHIVE_FILES[@]}" || die "tar failed; no new package was produced"
# Refuse to publish anything but the declared flat payload. The rollout upgrade
# extractor resolves required payload files directly at the archive root; a
# directory wrapper or './' prefix would make the archive unusable for upgrade.
expected_listing=$(printf '%s\n' "${ARCHIVE_FILES[@]}" | LC_ALL=C sort)
actual_listing=$(tar -tzf "$TMP_TAR" | LC_ALL=C sort) || die "could not list $TAR_NAME"
if [[ "$actual_listing" != "$expected_listing" ]]; then
  printf 'archive entries were:\n%s\n' "$actual_listing" >&2
  die "release archive layout mismatch: expected exactly the flat files in PACKAGE_FILES plus SHA256SUMS"
fi
tar_hash=$(sha256_of "$TMP_TAR") || die "could not compute SHA-256 of $TAR_NAME"
printf '%s  %s\n' "$tar_hash" "$TAR_NAME" > "$TMP_SUM"

mv -fT -- "$TMP_TAR" "$OUTPUT_DIR/$TAR_NAME"
mv -fT -- "$TMP_SUM" "$OUTPUT_DIR/$SUM_NAME"

if [[ -n "$SIGN_COMMAND" ]]; then
  command -v "$SIGN_COMMAND" >/dev/null 2>&1 || die "SIGN_COMMAND is not an executable command: $SIGN_COMMAND (artifacts exist, but no signing hook ran)"
  say "Running signature hook: $SIGN_COMMAND"
  "$SIGN_COMMAND" "$OUTPUT_DIR/$TAR_NAME" "$OUTPUT_DIR/$SUM_NAME" || die "SIGN_COMMAND failed (artifacts exist, but the signing hook did not complete)"
  say "Signature hook completed; this script itself neither creates nor verifies signatures or release manifests"
else
  say "No signature or release manifest was created (set SIGN_COMMAND to run an external signing hook; SHA-256 alone is not a signature)"
fi

say "Built $OUTPUT_DIR/$TAR_NAME"
say "Built $OUTPUT_DIR/$SUM_NAME"
say "Flavor: NativeAOT Release, self-contained, RID $RID, version $VERSION, commit $COMMIT"
say "Layout: flat payload at archive root (tsubasa-sharp, gvisor-helper, VERSION, tsubasa-sharp.service, install.sh, uninstall.sh, INSTALL.txt, SHA256SUMS)"
