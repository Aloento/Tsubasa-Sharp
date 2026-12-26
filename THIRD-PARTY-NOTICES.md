# Third-Party Notices

Tsubasa-Sharp is released under the GNU Affero General Public License v3.0 only (see [LICENSE](LICENSE)); Copyright (C) 2026 Aloento. Upstream tsubasa names and copyrights belong to their respective authors. Tsubasa-Sharp is an independent rewrite and is not endorsed by or affiliated with the upstream project.

This file summarizes the third-party components, data sets, and reference material that the repository uses or distributes. It is a provenance summary, not legal advice; the applicable license texts control. Where a third-party component ships its own license, that text takes precedence over this summary.

## Runtime and redistributed components

| Component | Version | Use | License | Where to find the text |
| --- | --- | --- | --- | --- |
| BouncyCastle.Cryptography | 2.7.0 | Argon2id, X25519 fallback, and ML-KEM-768 primitives used by the cryptography, protocol, and Look libraries | MIT | [Directory.Packages.props](Directory.Packages.props); the NuGet package's `LICENSE.md` |
| QRCoder | 1.10.0 | QR code rendering for `share qr` output and QR image generation | MIT | [src/TsubasaSharp.Qr/TsubasaSharp.Qr.csproj](src/TsubasaSharp.Qr/TsubasaSharp.Qr.csproj) and the package metadata |
| Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent, Avalonia.Fonts.Inter, Avalonia.Android, Avalonia.iOS | 12.2.2 | Cross-platform desktop, Android, and iOS user interface | MIT | [src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj](src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj) and the package metadata |
| AWS-LC | v5.19.0, commit `99ba05918ab9a80159d7404f8aefc2c21fb668ed` | Preferred AES-256-GCM native backend. Prebuilt shared libraries are checked in for `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `android-arm64`, and `android-x64`; the source tree is not vendored. The managed cryptographic implementation is the fallback. | New AWS-LC code: Apache-2.0 OR ISC; BoringSSL-derived code: ISC; OpenSSL-derived code: Apache-2.0 | [native/PROVENANCE.md](native/PROVENANCE.md); `LICENSE.aws-lc` and `NOTICE.aws-lc` in each RID directory under `native/` |
| WinDivert | 2.2.2 | Windows x64 fake-TCP carrier: packet diversion, outbound injection, and RST suppression. Unmodified prebuilt binaries are checked in under `native/win-x64` and copied into win-x64 build/publish outputs. | LGPL-3.0-only OR GPL-2.0-only; used here under LGPL-3.0-only | [native/PROVENANCE.md](native/PROVENANCE.md); [NOTICE.WinDivert](native/win-x64/NOTICE.WinDivert) and [LICENSE.WinDivert](native/win-x64/LICENSE.WinDivert) |
| VpnHood.Net.TcpStack, VpnHood.Net.TcpStack.Abstractions, VpnHood.Net.Packets, VpnHood.Net.Toolkit | 9.1.908 | TCP/IP stack used by the TUN implementation | LGPL-2.1-only | [src/TsubasaSharp.TcpStack/TsubasaSharp.TcpStack.csproj](src/TsubasaSharp.TcpStack/TsubasaSharp.TcpStack.csproj) and the package metadata |
| Microsoft.Extensions.Configuration, Microsoft.Extensions.Configuration.Binder, Microsoft.Extensions.DependencyInjection, Microsoft.Extensions.Logging, Microsoft.Extensions.Logging.Configuration, Microsoft.Extensions.Logging.Console, Microsoft.Extensions.Options.ConfigurationExtensions | 11.0.1 | Configuration, dependency injection, logging, and options support brought in with the TUN TCP stack | MIT | Transitive package metadata of VpnHood.Net.TcpStack 9.1.908 |
| .NET SDK and .NET runtime | SDK 11.0.101 (pinned in `global.json`); runtime 11.0.1 | Build and run prerequisite. The SDK and runtime are not bundled in this repository. | MIT | [global.json](global.json); the license shipped with your .NET installation |
| gVisor helper (bundled native executable) | Go 1.27.5; `gvisor.dev/gvisor v0.0.0-20261010064756-cd110d9dec04`, `github.com/google/btree v1.1.2`, `golang.org/x/exp v0.0.0-20250711185948-6ae5c78190dc`, `golang.org/x/sys v0.50.0`, `golang.org/x/time v0.15.0`; checked-in binaries under `native/<rid>/gvisor-helper[.exe]` | Default TCP terminator for normal desktop TUN sessions, not used by the Layer 3 VPN or mobile managed stacks; built for win-x64, win-arm64, linux-x64, linux-arm64, osx-x64, and osx-arm64 | gVisor: Apache-2.0; `github.com/google/btree`: Apache-2.0; `golang.org/x/exp`, `golang.org/x/sys`, `golang.org/x/time`: BSD-3-Clause | [native/gvisor-helper/go.mod](native/gvisor-helper/go.mod); [native/gvisor-helper/licenses](native/gvisor-helper/licenses) |
| Wintun | 0.14.1 | Windows TUN driver DLL; unmodified official prebuilt `wintun.dll` is bundled for win-x64 and win-arm64 in Windows CLI, desktop and server archives | Wintun Prebuilt Binaries License (WireGuard LLC) | `native/win-x64/wintun/LICENSE.txt` and `native/win-arm64/wintun/LICENSE.txt`; provenance in [native/PROVENANCE.md](native/PROVENANCE.md) and per-RID `wintun/PROVENANCE.txt` |

AWS-LC, Wintun and WinDivert are distributed only as prebuilt binaries together with the unchanged or required license and notice files; see [native/PROVENANCE.md](native/PROVENANCE.md) for per-file sizes, hashes, and build or release provenance. Wintun is the unmodified official prebuilt `wintun.dll` for win-x64 and win-arm64 with its upstream license; no separate driver binary is included. WinDivert's source is available from its project; its unmodified binaries and license are redistributed next to the win-x64 executables under the LGPLv3 option. Avalonia and the VpnHood packages bring their own transitive dependencies at restore time; consult each package's metadata for those components.

## Rule data

The `data/rule-data` directory carries pinned, converted rule datasets and their original license files. Conversion is described in [data/rule-data/README.md](data/rule-data/README.md); per-file hashes, source URLs, and entry counts are recorded in [data/rule-data/manifest.json](data/rule-data/manifest.json). The loader verifies the manifest and file hashes before use.

| Data set | Source | Snapshot | Entries | License | File |
| --- | --- | --- | --- | --- | --- |
| v2fly-geosite | [v2fly/domain-list-community](https://github.com/v2fly/domain-list-community) `dlc.dat` | Release `20261225104325` | 114,979 | MIT | `geosite-v2fly.tsv` |
| metacubex-geoip-lite | [MetaCubeX/meta-rules-dat](https://github.com/MetaCubeX/meta-rules-dat) `geoip-lite.dat` | Release `latest` dated 2026-12-25; the source hash is recorded in the manifest | 15,642 | GPL-3.0-only | `geoip-metacubex-lite.tsv` |
| metacubex-ads | MetaCubeX/meta-rules-dat, commit `d03eb1d1a9bf8daa5017c98c02595cf00b24d31c` | Category ads list | 910 | GPL-3.0-only | `ruleset-metacubex-ads.tsv` |
| metacubex-private-domain | MetaCubeX/meta-rules-dat, same commit | Private-domain list | 132 | GPL-3.0-only | `ruleset-metacubex-private-domain.tsv` |
| metacubex-cn-ip | MetaCubeX/meta-rules-dat, same commit | Regional IP list | 5,404 | GPL-3.0-only | `ruleset-metacubex-cn-ip.tsv` |
| metacubex-private-ip | MetaCubeX/meta-rules-dat, same commit | Private IP list | 28 | GPL-3.0-only | `ruleset-metacubex-private-ip.tsv` |

The original license texts are kept in `data/rule-data/licenses/`: [MIT for the domain list](data/rule-data/licenses/v2fly-domain-list-community-MIT.txt) and [GPL-3.0-only for the MetaCubeX data](data/rule-data/licenses/MetaCubeX-meta-rules-dat-GPL-3.0.txt). The TSV files converted from MetaCubeX data are derivative works and are distributed under GPL-3.0-only. A small content filter removes rows carrying excluded labels; the manifest counts and hashes describe the filtered output, while the source hashes pin the upstream inputs. The CLI TUN command loads and hash-verifies the bundle through `RuleDataLoader.LoadBundle` when `--rule-manifest` is given. The desktop GUI's advanced TUN settings expose a rule-manifest path and pass it to its TUN child. Mobile data planes do not load this desktop rule-data bundle. Android and iOS use their own mobile data-plane configuration and do not load this desktop rule-data bundle. See [Configuration](docs/en/configuration.md) and [Protocol](docs/en/protocol.md) for the shipped rules and data-plane paths.

## Protocol reference

The wire protocol, behavior, known-answer test vectors, and performance results were compared against the upstream `tsubasa` project at commit `808c8d6b231d4e1fc29f75843717d72ce63227ff` and the upstream `yamabiko` project at commit `ea74a17`. Those references are for protocol study, interoperability testing, and benchmarking only. No upstream source code is copied into Tsubasa-Sharp; the product components are independent implementations, and no upstream code or binaries are distributed in this repository or included in the runtime.

At the referenced commits, upstream `tsubasa` and `yamabiko` are distributed under the PolyForm Noncommercial License 1.0.0, which is source-available but not an open-source license. The required notice for upstream tsubasa reads: `Required Notice: Copyright 2026 AFK-in-RL (https://github.com/AFK-in-RL)`. This notice records provenance only and does not imply endorsement or a legal conclusion about license compatibility. Tested interoperability is limited to matching base v2 UDP datagram sessions, including the hybrid ML-KEM exchange in those sessions; streams, relay extensions, Look, TUN, multipath and the Layer 3 VPN have separate compatibility boundaries described in [Protocol](docs/en/protocol.md#upstream-compatibility). There is no claim of complete upstream feature parity.

## Build, test, and benchmark tools

These tools are not part of the runtime and are not redistributed with the product:

| Tool | Version | Use | License |
| --- | --- | --- | --- |
| xunit | 2.9.3 | Test framework | Apache-2.0 |
| xunit.runner.visualstudio | 3.1.5 | Test runner adapter | Apache-2.0 |
| Microsoft.NET.Test.Sdk | 18.13.0 | `dotnet test` host | MIT |
| Go toolchain | 1.27.5 (declared in `native/gvisor-helper/go.mod`) | Building the gVisor helper | BSD-3-Clause |
| Python | 3.12 for CI and release workflows | Data conversion, packaging, documentation and release validation scripts. The scripts use the standard library; `check-release.py` also parses workflow YAML with PyYAML, installed by the workflows. | PSF License Version 2 |

## Full license texts

- Tsubasa-Sharp itself: [LICENSE](LICENSE) (GNU AGPL v3.0 only).
- AWS-LC: `LICENSE.aws-lc` and `NOTICE.aws-lc` in each directory under `native/`.
- WinDivert: [native/win-x64/LICENSE.WinDivert](native/win-x64/LICENSE.WinDivert) (LGPLv3/GPLv3/GPLv2 texts) and [native/win-x64/NOTICE.WinDivert](native/win-x64/NOTICE.WinDivert).
- gVisor helper: `native/gvisor-helper/licenses/LICENSE.gvisor`, `LICENSE.github.com-google-btree`, `LICENSE.golang.org-x-exp`, `LICENSE.golang.org-x-sys`, and `LICENSE.golang.org-x-time`.
- Wintun: `native/win-x64/wintun/LICENSE.txt` and `native/win-arm64/wintun/LICENSE.txt` (the upstream Prebuilt Binaries License); provenance in `native/PROVENANCE.md` and per-RID `wintun/PROVENANCE.txt`.
- Rule data: files under `data/rule-data/licenses/`.
- AWS-LC notices: `native/PROVENANCE.md` and per-RID files under `native/`.
- Other packages: the license file or metadata included in each NuGet package.
