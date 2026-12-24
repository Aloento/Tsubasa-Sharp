#!/usr/bin/env bash
# Build the pinned AWS-LC crypto shared library for one TsubasaSharp.Crypto RID.
#
#   scripts/native/build-awslc.sh <rid> [repo-root]
#
# Supported RIDs: linux-x64, linux-arm64 (cross), android-arm64, android-x64,
#                 osx-arm64. Windows libraries are built with MSVC in an
#                 Actions runner (see scripts/native/README.md for flags); iOS
#                 intentionally has no AWS-LC build (managed fallback only).
#
# Requirements: bash, curl, tar, sha256sum, cmake, ninja, a C compiler.
#   linux-arm64  additionally: gcc-aarch64-linux-gnu g++-aarch64-linux-gnu
#   android-*    additionally: Android NDK in ANDROID_NDK_HOME/ANDROID_NDK_ROOT
#                (falls back to the newest /usr/local/lib/android/sdk/ndk/*)
#   osx-arm64    must run on macOS with the Xcode command line tools.
#
# The script verifies the release tarball SHA-256, builds only target `crypto`
# with AWS-LC's checked-in generated assembly (DISABLE_GO/DISABLE_PERL: no Go or
# Perl needed), stages native/<rid>/{libtsubasa_awslc.*, LICENSE.aws-lc,
# NOTICE.aws-lc, PROVENANCE.txt, SHA256SUMS} and prints the resulting SHA-256.
# It never commits or pushes anything.
set -euo pipefail

AWSLC_VERSION="v5.19.0"
AWSLC_TAG_COMMIT="99ba05918ab9a80159d7404f8aefc2c21fb668ed"
AWSLC_TARBALL_SHA256="c11806b5b53c781916d31e1e966ba68ee76d5c3ec30e0b11fab25702736a2929"

RID="${1:?usage: build-awslc.sh <rid> [repo-root]}"
ROOT="$(cd "${2:-$(dirname "$0")/../..}" && pwd)"

WORK="$(mktemp -d "${TMPDIR:-/tmp}/awslc-build.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

cd "$WORK"
curl -fsSL --retry 3 -o aws-lc.tar.gz "https://github.com/aws/aws-lc/archive/refs/tags/${AWSLC_VERSION}.tar.gz"
echo "${AWSLC_TARBALL_SHA256}  aws-lc.tar.gz" | sha256sum -c -
tar -xzf aws-lc.tar.gz
SRC="$WORK/aws-lc-${AWSLC_VERSION#v}"

CMAKE_ARGS=(
  -S "$SRC" -B "$WORK/build" -G Ninja
  -DCMAKE_BUILD_TYPE=Release
  -DBUILD_SHARED_LIBS=1
  -DBUILD_TESTING=OFF
  -DBUILD_LIBSSL=OFF
  -DBUILD_TOOL=OFF
  -DDISABLE_GO=ON
  -DDISABLE_PERL=ON
)
SUFFIX=so
STRIP=""
BUILD_NOTE=""
case "$RID" in
  linux-x64)
    STRIP="strip"
    BUILD_NOTE="native linux-x64"
    ;;
  linux-arm64)
    CMAKE_ARGS+=(
      -DCMAKE_SYSTEM_NAME=Linux
      -DCMAKE_SYSTEM_PROCESSOR=aarch64
      -DCMAKE_C_COMPILER=aarch64-linux-gnu-gcc
      -DCMAKE_CXX_COMPILER=aarch64-linux-gnu-g++
      -DCMAKE_AR=aarch64-linux-gnu-ar
      -DCMAKE_RANLIB=aarch64-linux-gnu-ranlib
    )
    STRIP="aarch64-linux-gnu-strip"
    BUILD_NOTE="cross-compiled linux-arm64 on $(uname -s) $(uname -m) with aarch64-linux-gnu-gcc"
    ;;
  android-arm64|android-x64)
    if [ "$RID" = "android-arm64" ]; then ABI="arm64-v8a"; else ABI="x86_64"; fi
    NDK="${ANDROID_NDK_HOME:-${ANDROID_NDK_ROOT:-}}"
    if [ -z "$NDK" ] && [ -d /usr/local/lib/android/sdk/ndk ]; then
      NDK="$(ls -d /usr/local/lib/android/sdk/ndk/* | sort -V | tail -n 1)"
    fi
    if [ -z "$NDK" ] || [ ! -f "$NDK/build/cmake/android.toolchain.cmake" ]; then
      echo "Android NDK not found; set ANDROID_NDK_HOME or ANDROID_NDK_ROOT" >&2
      exit 1
    fi
    CMAKE_ARGS+=(
      "-DCMAKE_TOOLCHAIN_FILE=$NDK/build/cmake/android.toolchain.cmake"
      -DANDROID_ABI="$ABI"
      -DANDROID_PLATFORM=android-24
    )
    STRIP="$NDK/toolchains/llvm/prebuilt/linux-x86_64/bin/llvm-strip"
    BUILD_NOTE="cross-compiled $RID with Android NDK at $NDK (API 24)"
    ;;
  osx-arm64)
    if [ "$(uname -s)" != "Darwin" ]; then
      echo "osx-arm64 must be built on macOS" >&2
      exit 1
    fi
    CMAKE_ARGS+=(-DCMAKE_OSX_ARCHITECTURES=arm64)
    SUFFIX=dylib
    BUILD_NOTE="built macOS universal toolchain with CMAKE_OSX_ARCHITECTURES=arm64 on $(uname -m)"
    ;;
  *)
    echo "unsupported RID: $RID (linux-x64, linux-arm64, android-arm64, android-x64, osx-arm64)" >&2
    exit 1
    ;;
esac

cmake "${CMAKE_ARGS[@]}"
cmake --build "$WORK/build" --target crypto --parallel "${JOBS:-4}"

if [ "$SUFFIX" = dylib ]; then
  LIB="$(find "$WORK/build" -name 'libcrypto*.dylib' \( -type f -o -type l \) | head -n 1)"
else
  LIB="$(find "$WORK/build" -name 'libcrypto.so*' \( -type f -o -type l \) | head -n 1)"
fi
[ -n "$LIB" ] || { echo "built libcrypto was not found under $WORK/build" >&2; exit 1; }

DEST="$ROOT/native/$RID"
mkdir -p "$DEST"
cp -L "$LIB" "$DEST/libtsubasa_awslc.$SUFFIX"
cp "$SRC/LICENSE" "$DEST/LICENSE.aws-lc"
cp "$SRC/NOTICE" "$DEST/NOTICE.aws-lc"
if [ "$SUFFIX" = so ] && [ -n "$STRIP" ] && command -v "$STRIP" >/dev/null 2>&1; then
  "$STRIP" --strip-unneeded "$DEST/libtsubasa_awslc.$SUFFIX" || true
fi

# Do not strip the macOS dylib: ld signs it ad-hoc for arm64 and stripping would
# invalidate that signature.
{
  echo "AWS-LC shared crypto library for $RID"
  echo "=========================================="
  echo "Project: https://github.com/aws/aws-lc"
  echo "Release: $AWSLC_VERSION (tag commit $AWSLC_TAG_COMMIT)"
  echo "Source archive: https://github.com/aws/aws-lc/archive/refs/tags/$AWSLC_VERSION.tar.gz"
  echo "Source archive SHA-256: $AWSLC_TARBALL_SHA256"
  echo "License: Apache-2.0 OR ISC (new AWS-LC code); BoringSSL-derived ISC; OpenSSL-derived Apache-2.0."
  echo "         See LICENSE.aws-lc and NOTICE.aws-lc (copied verbatim from the release source tree)."
  echo "File: libtsubasa_awslc.$SUFFIX (renamed from the AWS-LC shared crypto library)"
  echo "Build host: $(uname -s) $(uname -m); $BUILD_NOTE"
  echo "Build config: cmake -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=1 -DBUILD_TESTING=OFF -DBUILD_LIBSSL=OFF -DBUILD_TOOL=OFF -DDISABLE_GO=ON -DDISABLE_PERL=ON"
  echo "Build date (UTC): $(date -u +%Y-%m-%d)"
  echo "Exports used by TsubasaSharp.Crypto: EVP_aead_aes_256_gcm, EVP_AEAD_key_length, EVP_AEAD_nonce_length,"
  echo "  EVP_AEAD_CTX_new, EVP_AEAD_CTX_free, EVP_AEAD_CTX_seal_scatter, EVP_AEAD_CTX_open_gather,"
  echo "  EVP_has_aes_hardware, OpenSSL_version."
  echo "Runtime proof: the managed loader requires version text 'AWS-LC ...', EVP_has_aes_hardware()==1 and a"
  echo "  NIST/AAD/tamper self-test before use. Run the Crypto tests on this RID for evidence."
} > "$DEST/PROVENANCE.txt"

(cd "$ROOT" && sha256sum "native/$RID/libtsubasa_awslc.$SUFFIX" "native/$RID/LICENSE.aws-lc" "native/$RID/NOTICE.aws-lc" > "native/$RID/SHA256SUMS")
cat "$DEST/SHA256SUMS"
echo "staged $DEST"
