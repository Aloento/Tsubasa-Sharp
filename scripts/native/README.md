# Native AEAD (AWS-LC) build notes

`TsubasaSharp.Crypto` uses a pinned AWS-LC EVP AEAD backend through
`NativeLibrary` + function pointers, with the .NET `AesGcm` fallback. See
[the native AEAD matrix](../docs/dev/adr/native-aead-matrix.md) for the per-RID
status and evidence, and [the crypto libraries ADR](../docs/dev/adr/crypto-libraries.md)
for the library decision.

## Pinned source

- Project: <https://github.com/aws/aws-lc>
- Release: `v5.19.0` (tag commit `99ba05918ab9a80159d7404f8aefc2c21fb668ed`)
- Tarball: <https://github.com/aws/aws-lc/archive/refs/tags/v5.19.0.tar.gz>
- SHA-256: `c11806b5b53c781916d31e1e966ba68ee76d5c3ec30e0b11fab25702736a2929`
- Licence: new AWS-LC code Apache-2.0 OR ISC, BoringSSL-derived ISC,
  OpenSSL-derived Apache-2.0; ship `LICENSE` + `NOTICE` as `LICENSE.aws-lc` +
  `NOTICE.aws-lc` beside every library.

## Common CMake flags (all native RIDs)

```text
-G Ninja
-DCMAKE_BUILD_TYPE=Release
-DBUILD_SHARED_LIBS=1
-DBUILD_TESTING=OFF
-DBUILD_LIBSSL=OFF
-DBUILD_TOOL=OFF
-DDISABLE_GO=ON
-DDISABLE_PERL=ON
```

`DISABLE_GO`/`DISABLE_PERL` make CMake copy AWS-LC's checked-in generated
assembly from `generated-src/<platform>/` (linux-x86_64, linux-aarch64,
mac-x86_64, win-x86_64, win-aarch64, ...). No Go or Perl is needed and
cross-compiles do not run host Go code generation. Build only the crypto
target: `cmake --build build --target crypto --parallel 4`.

Stage the produced `crypto/libcrypto.{so,dylib,dll}` (the file may be versioned
as `libcrypto.so.1`) as `native/<rid>/libtsubasa_awslc.{so,dylib,dll}`, never as
`libcrypto.so` next to the app. The managed loader probes that exact filename.

## Per-RID configure flags

| RID | Extra CMake flags | Runner notes |
| --- | --- | --- |
| `linux-x64` | none | ubuntu-24.04, gcc + ninja |
| `linux-arm64` | `-DCMAKE_SYSTEM_NAME=Linux -DCMAKE_SYSTEM_PROCESSOR=aarch64 -DCMAKE_C_COMPILER=aarch64-linux-gnu-gcc -DCMAKE_CXX_COMPILER=aarch64-linux-gnu-g++ -DCMAKE_AR=aarch64-linux-gnu-ar -DCMAKE_RANLIB=aarch64-linux-gnu-ranlib` | cross-compile on ubuntu with `gcc-aarch64-linux-gnu g++-aarch64-linux-gnu ninja-build`; do not run the binary |
| `android-arm64` | `-DCMAKE_TOOLCHAIN_FILE=$ANDROID_NDK_HOME/build/cmake/android.toolchain.cmake -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-24` | ubuntu runner with the preinstalled NDK (`ANDROID_NDK_LATEST_HOME`) |
| `android-x64` | same toolchain, `-DANDROID_ABI=x86_64 -DANDROID_PLATFORM=android-24` | as above |
| `osx-arm64` | `-DCMAKE_OSX_ARCHITECTURES=arm64` | macOS runner; leave the linker's ad-hoc signature intact, do not strip |
| `win-x64` | `-A x64` (default Visual Studio generator) | windows runner, NASM for `win-x86_64` asm (`ilammy/setup-nasm@v1`); output `build/crypto/<Config>/libcrypto.dll` or `build/crypto/libcrypto.dll` with Ninja |
| `win-arm64` | `-A ARM64` with the ClangCL toolset (`-T ClangCL,host=x64`) and `CMAKE_SYSTEM_PROCESSOR=ARM64`; requires the x64_arm64 MSVC dev environment | not validated in this repo; no checked-in Windows arm64 library yet |
| `ios-arm64` | intentionally no AWS-LC build | no dynamic library packaging on iOS; managed platform `AesGcm` fallback documented in the matrix, untested on a device |

Reference workflow shape (Linux x64/arm64, bounded 20 min): checkout, install the
cross compiler, fetch the pinned tarball, verify its SHA-256, run the configure
and build commands above, copy the library + `LICENSE` + `NOTICE` into
`native/<rid>/`, upload that directory as an artifact. On the Linux x64 job also
run `dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release`
with `TSUBASA_AEAD_REQUIRE_NATIVE=1` after staging; the Crypto csproj copies
`native/<RuntimeIdentifier|NETCoreSdkRuntimeIdentifier>/libtsubasa_awslc.so` to
the test output, so the differential tests execute against the new library.

## Local script (Linux/macOS/Android)

```bash
scripts/native/build-awslc.sh linux-x64
scripts/native/build-awslc.sh linux-arm64      # needs gcc-aarch64-linux-gnu
scripts/native/build-awslc.sh android-arm64    # needs ANDROID_NDK_HOME / ANDROID_NDK_ROOT
scripts/native/build-awslc.sh android-x64
scripts/native/build-awslc.sh osx-arm64        # must run on macOS
```

The script downloads and SHA-256-verifies the tarball, builds in a temp dir,
stages `native/<rid>/` with `PROVENANCE.txt` and `SHA256SUMS`, and prints the
hash. It never commits or pushes.

## Windows x64 (validated local recipe)

The checked-in `native/win-x64/libtsubasa_awslc.dll` was built on 2026-12-24 with
Git Bash + MinGW-w64 GCC 16.2.0, NASM 3.02, CMake 4.5.2, Ninja and Git Perl:

```bash
# in an MSYS/Git Bash shell with gcc, nasm, cmake, ninja, go, perl on PATH
curl -fsSL -o aws-lc.tar.gz https://github.com/aws/aws-lc/archive/refs/tags/v5.19.0.tar.gz
echo 'c11806b5b53c781916d31e1e966ba68ee76d5c3ec30e0b11fab25702736a2929  aws-lc.tar.gz' | sha256sum -c -
tar -xzf aws-lc.tar.gz
cmake -S aws-lc-5.19.0 -B build-win-x64 -G Ninja -DCMAKE_BUILD_TYPE=Release \
  -DBUILD_SHARED_LIBS=1 -DBUILD_TESTING=OFF -DBUILD_LIBSSL=OFF -DBUILD_TOOL=OFF \
  -DCMAKE_C_COMPILER=gcc -DCMAKE_SHARED_LINKER_FLAGS=-static-libgcc
cmake --build build-win-x64 --target crypto --parallel 4
cp build-win-x64/crypto/libcrypto.dll native/win-x64/libtsubasa_awslc.dll
```

`-static-libgcc` keeps the DLL free of MinGW runtime imports (KERNEL32, UCRT API
sets and WS2_32 only). An MSVC build can instead use the default Visual Studio
generator with `-A x64` and the common flags minus `-G Ninja`, plus NASM on PATH;
always rerun the tests if replacing the checked-in binary.

## Verification

```bash
# x64 host with the native library staged in native/<rid>/:
TSUBASA_AEAD_REQUIRE_NATIVE=1 dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release
# forced fallback (fresh process; asserts the env gate and BCL results):
TSUBASA_AEAD_BACKEND=bcl dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release
```

`TSUBASA_AEAD_LIBRARY_PATH=/abs/path/libtsubasa_awslc.so` overrides library
discovery for experiments. Loader search order: explicit env path, (Android/iOS)
soname lookup, `AppContext.BaseDirectory/<file>`, `runtimes/<rid>/native/`,
then up to 8 parent directories for `native/<rid>/<file>`.
