# AWS-LC native binaries provenance

All binaries are renamed from the shared `crypto` target output of AWS-LC v5.19.0, commit `99ba05918ab9a80159d7404f8aefc2c21fb668ed`, source archive SHA-256 `c11806b5b53c781916d31e1e966ba68ee76d5c3ec30e0b11fab25702736a2929`. License texts `LICENSE.aws-lc` and `NOTICE.aws-lc` are copied verbatim beside each library.

| RID | File | Bytes | SHA-256 | Builder |
|---|---|---:|---|---|
| win-x64 | libtsubasa_awslc.dll | 4365975 | 505434175eea318cab06ea934a1e85f483fa908c09656dcf024d1134de13899c | Local Windows x64 MinGW GCC 16.2.0 / NASM 3.02 / Ninja / CMake 4.5.2 |
| linux-x64 | libtsubasa_awslc.so | 4559704 | d605add0db8d4b1b1be5ed9e71fe72e34febf11a942023d6896e5f8c14bdcca8 | Actions run 51656560628, ubuntu-24.04 gcc/ninja |
| linux-arm64 | libtsubasa_awslc.so | 3636840 | de5764745e3471b0e019a73248481caa77f57c7dec7898b9118a7993de639558 | Actions run 51656560628, aarch64-linux-gnu cross gcc |
| osx-arm64 | libtsubasa_awslc.dylib | 2997312 | 121b95930f3ab5efa725827638beb106f65d528eb025bfe2b99a1ce01b97891c | Actions run 51656560628, macos-latest, CMAKE_OSX_ARCHITECTURES=arm64 |
| android-arm64 | libtsubasa_awslc.so | 12527328 | 44ac7b7a68bcaead8f768da2adf0b51b5235f5fb105cea4e320bb7f790329f61 | Actions run 51656560628, NDK toolchain, ABI arm64-v8a |
| android-x64 | libtsubasa_awslc.so | 12895112 | 81f6bd90fe4f69689e0ff79c96342e5cac8ad181db1d80388ba94e17dd648ee7 | Actions run 51656560628, NDK toolchain, ABI x86_64 |

Win-x64 was linked with `-static-libgcc` so the DLL imports only KERNEL32, UCRT API sets and WS2_32. Its runtime probe reported `AWS-LC 5.19.0`, `EVP_has_aes_hardware() = 1` on the build host. No win-arm64 or iOS native binary is committed; see `docs/dev/adr/native-aead-matrix.md` for the runtime selection/fallback matrix.
