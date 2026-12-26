# Native binaries provenance

## AWS-LC

All binaries are renamed from the shared `crypto` target output of AWS-LC v5.19.0, commit `99ba05918ab9a80159d7404f8aefc2c21fb668ed`, source archive SHA-256 `c11806b5b53c781916d31e1e966ba68ee76d5c3ec30e0b11fab25702736a2929`. License texts `LICENSE.aws-lc` and `NOTICE.aws-lc` are copied verbatim beside each library.

| RID | File | Bytes | SHA-256 | Builder |
|---|---|---:|---|---|
| win-x64 | libtsubasa_awslc.dll | 4365975 | 505434175eea318cab06ea934a1e85f483fa908c09656dcf024d1134de13899c | Windows x64 MinGW GCC 16.2.0 / NASM 3.02 / Ninja / CMake 4.5.2 |
| linux-x64 | libtsubasa_awslc.so | 4559704 | d605add0db8d4b1b1be5ed9e71fe72e34febf11a942023d6896e5f8c14bdcca8 | Ubuntu 24.04 gcc / Ninja |
| linux-arm64 | libtsubasa_awslc.so | 3636840 | de5764745e3471b0e019a73248481caa77f57c7dec7898b9118a7993de639558 | aarch64-linux-gnu cross gcc |
| osx-arm64 | libtsubasa_awslc.dylib | 2997312 | 121b95930f3ab5efa725827638beb106f65d528eb025bfe2b99a1ce01b97891c | macOS, `CMAKE_OSX_ARCHITECTURES=arm64` |
| android-arm64 | libtsubasa_awslc.so | 12527328 | 44ac7b7a68bcaead8f768da2adf0b51b5235f5fb105cea4e320bb7f790329f61 | Android NDK toolchain, ABI arm64-v8a |
| android-x64 | libtsubasa_awslc.so | 12895112 | 81f6bd90fe4f69689e0ff79c96342e5cac8ad181db1d80388ba94e17dd648ee7 | Android NDK toolchain, ABI x86_64 |

The win-x64 library is linked with `-static-libgcc`, so the DLL imports only KERNEL32, UCRT API sets and WS2_32. No win-arm64 or iOS native binary is committed; platforms without a checked-in library use the managed fallback.

## Wintun native binaries provenance

Wintun 0.14.1 is vendored from the official prebuilt release archive at https://www.wintun.net/builds/wintun-0.14.1.zip (SHA-256 `07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51`), corresponding to upstream tag 0.14.1 at commit `bfef136abfa1665c2592be09a7e383d646cdbe6e` of https://git.zx2c4.com/wintun. Each `native/<rid>/wintun/` directory holds `wintun.dll` and `LICENSE.txt` copied verbatim from that archive, plus `PROVENANCE.txt` and `SHA256SUMS`. The Prebuilt Binaries License permits redistribution alongside software that uses only the permitted API; TsubasaSharp calls the adapter and session entry points used by its Windows TUN backend.

| RID | File | Archive member | Bytes | SHA-256 | PE machine |
|---|---|---|---:|---|---|
| win-x64 | wintun.dll | bin/amd64/wintun.dll | 427552 | e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce | 0x8664 (AMD64) |
| win-arm64 | wintun.dll | bin/arm64/wintun.dll | 222488 | f7ba89005544be9d85231a9e0d5f23b2d15b3311667e2dad0debd344918a3f80 | 0xaa64 (ARM64) |

The official archive contains no separate driver binary; the platform-specific `wintun.dll` is the complete Wintun runtime payload. Windows CLI and desktop builds copy the matching RID's DLL to the application directory. It is not used on other platforms.

## WinDivert

`native/win-x64/WinDivert.dll` and `native/win-x64/WinDivert64.sys` are copied unmodified from the x64 directory of the official WinDivert 2.2.2-A archive (https://github.com/basil00/WinDivert/releases/tag/v2.2.2), archive SHA-256 `63cb41763bb4b20f600b6de04e991a9c2be73279e317d4d82f237b150c5f3f15`. `LICENSE.WinDivert` is that archive's `LICENSE` copied verbatim; `NOTICE.WinDivert` records per-file sizes and SHA-256 values and the license choice.

| RID | File | Bytes | SHA-256 |
|---|---|---:|---|
| win-x64 | WinDivert.dll | 47616 | c1e060ee19444a259b2162f8af0f3fe8c4428a1c6f694dce20de194ac8d7d9a2 |
| win-x64 | WinDivert64.sys | 94144 | 8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2 |

WinDivert is dual-licensed under LGPLv3 or GPLv2; Tsubasa-Sharp uses the LGPLv3 option. The driver image has a valid Authenticode signature. The archive publishes x86 and x64 builds only, so no win-arm64 or other-architecture WinDivert binary is committed; Windows arm64 fake-TCP is not supported. WinDivert is redistributed next to the win-x64 executables that use it, not on Linux, macOS, mobile, or other RIDs.
=