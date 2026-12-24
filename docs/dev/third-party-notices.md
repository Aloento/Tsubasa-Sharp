# 第三方组件、数据与工具声明（M0，含 M1–M5 切片）

> 适用范围：M0、M1 首个切片、M2 外层 FEC + HARQ/NACK + 重排/包长模型、M3 本地 SOCKS5/TSMS 流与上游 streams 首段、M4 obfs / look / setup 与 padding 切片、M5 fake-TCP / 自动载体选择器切片（2026-12-24）。本文件记录当前仓库实际引入的第三方组件、仅测试或构建期依赖，以及参考数据；它是工程记录，不构成法律意见。仓库自身以 **AGPL-3.0-only** 发布（[LICENSE](../../LICENSE)），Copyright (C) 2026 Aloento；上游 tsubasa 的名称与版权归其作者。`TsubasaSharp.Socks5`、`TsubasaSharp.Streams`、`TsubasaSharp.Obfs`、`TsubasaSharp.Config`、`TsubasaSharp.UpstreamStreams`、`TsubasaSharp.Carrier`、`TsubasaSharp.FakeTcp` 与 `TsubasaSharp.NetemBench` 只使用 BCL 与项目引用（FakeTcp 的 Linux raw socket 经 P/Invoke 调用系统 libc/内核，不引入第三方原生库）；`TsubasaSharp.Look` 直接引用 BouncyCastle.Cryptography 2.7.0（MIT，与 Crypto/Protocol 同一包，未新增版本），`LookTool` 经项目引用使用同一依赖。测试项目现为 10 个（Crypto、Protocol、Socks5、Obfs、Streams、Config、Look、UpstreamStreams、Carrier、FakeTcp），沿用原有 xunit、runner 与 Test SDK 依赖。M5 的 FakeTcp/Carrier 只使用 BCL 与项目引用，E1 编排脚本使用 PowerShell、shell 与 Python 标准库，未新增 NuGet；上游 Go fake-TCP 服务端仍只作 oracle/对照，不随仓库分发。M2 HARQ/重排、M3 代理/CLI AOT 冒烟与 M4 obfs 的 Python 3 验证脚本只导入标准库（仅测试/证据工具）；上游 Go 二进制与临时 Go relay 只作 oracle/对照，不随仓库分发；CLI NativeAOT 发布仅用现有 .NET SDK 与 GitHub Actions runner（见 §4）。`Protocol`/`Cli` 沿用 Crypto、BouncyCastle 与既有测试依赖。Android head 新引用的 `Avalonia.Android`（12.2.2，MIT）已列入 §1；其余新增传递依赖见 §6 的说明。
>
> 核对方式：NuGet 包以本机 `%USERPROFILE%\.nuget\packages\<id>\<version>\<id>.nuspec` 的 `<license>` 元数据、包内许可证文件及仓库 ADR 为准（本机缓存位于 `%USERPROFILE%\.nuget\packages\`）。本表列出已核对的直接依赖与 ADR 记录的 VpnHood TUN harness 闭包；NuGet 还原带入的其他传递依赖不在此逐项展开。`Avalonia.Android` 的本机缓存中未找到该包，因此按 NuGet.org flat-container 的 12.2.2 nuspec 核对（见对应行）。

## 1. 产品项目直接引用或随仓库分发的组件

| 组件 | 版本 | 用途 / 引入方式 | 许可证 | 来源证据 |
| --- | --- | --- | --- | --- |
| BouncyCastle.Cryptography | 2.7.0 | `TsubasaSharp.Crypto`、`TsubasaSharp.Protocol` 与 `TsubasaSharp.Look` 直接引用：Argon2id、X25519 回退、ML-KEM-768（含 Look 的密钥对生成）等密码原语 | MIT | [Directory.Packages.props](../../Directory.Packages.props)、[Protocol.csproj](../../src/TsubasaSharp.Protocol/TsubasaSharp.Protocol.csproj)、[Look.csproj](../../src/TsubasaSharp.Look/TsubasaSharp.Look.csproj)；本地 nuspec `<license>MIT</license>`；包内 `LICENSE.md` 为 MIT 文本 |
| Avalonia | 12.2.2 | `TsubasaSharp.App.Avalonia` 的 M0 共享界面外壳基础库 | MIT | [App.Avalonia.csproj](../../src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj)；本地 nuspec `<license type="expression">MIT</license>` |
| Avalonia.Desktop、Avalonia.Themes.Fluent、Avalonia.Fonts.Inter | 12.2.2 | M0 桌面外壳的宿主、Fluent 主题与 Inter 字体接入，均为直接包引用 | MIT（三个包的本地 nuspec 均声明；Fonts.Inter 包内未找到独立字体许可证文件，按包元数据记录） | [App.Avalonia.csproj](../../src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj)；三个包的本地 nuspec 各自声明 MIT |
| Avalonia.Android | 12.2.2 | Android head（`net11.0-android37.0`）的 Android 宿主包，仅在显式 Android 目标时通过 `VersionOverride` 直接引用 | MIT | [App.Avalonia.csproj](../../src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj)；本机缓存无此包，按 [NuGet.org flat-container nuspec](https://api.nuget.org/v3-flatcontainer/avalonia.android/12.2.2/avalonia.android.nuspec) 的 `<license type="expression">MIT</license>` 核对（2026-12-24） |
| Intel IPsec MB | 3.1.0-dev（commit `9a691004278e34c85df42fe8902dbaf6564b2214`） | Windows x64 的 AES-256-GCM Seal 原生后端；DLL 随仓库放在 `native/win-x64/`，Windows 构建复制到输出/发布目录；缺失、非 Windows x64 或 CPU 特性不足时回退 .NET BCL | BSD-3-Clause；另附 OpenSSL 文本（Apache-2.0） | [LICENSE.intel-ipsec-mb](../../native/win-x64/LICENSE.intel-ipsec-mb)、[LICENSE.OpenSSL](../../native/win-x64/LICENSE.OpenSSL)；[密码学 ADR](adr/crypto-libraries.md) §2–§4；[Crypto.csproj](../../src/TsubasaSharp.Crypto/TsubasaSharp.Crypto.csproj) |
| .NET SDK / .NET Runtime | SDK 11.0.101（`global.json`）；运行时 11.0.1 | 构建与运行前提；未随仓库分发二进制 | MIT（仓库 ADR 记录；本机 `%USERPROFILE%\.dotnet\LICENSE.txt` 为 Microsoft .NET Library 许可条款） | [global.json](../../global.json)；[密码学 ADR](adr/crypto-libraries.md) §2；本机 `%USERPROFILE%\.dotnet\LICENSE.txt` |

- `native/win-x64/libIPSec_MB.dll` 为随仓库签入的二进制（5,405,184 字节），SHA-256 为 `87e0729e022db9ad9e82c8adc3f5429bb5492e2e2b2c879632c5297f1acd78b0`；两份许可证文件位于同目录。哈希已在本机复核。
- `.NET` 运行时不在本仓库内；表格中的 MIT 依据来自 [密码学 ADR](adr/crypto-libraries.md) §2，实际使用请以所安装 SDK/运行时的许可证文本为准。
- Android head 由 `Avalonia.Android` 的 nuspec 和构建还原带入平台/AndroidX 等传递依赖；本表尚未逐项展开或核对它们，当前 CI APK 仅为调试签名验证产物。

## 2. 仅测试使用（不进入产品运行时）

| 组件 | 版本 | 用途 / 引入方式 | 许可证 | 来源证据 |
| --- | --- | --- | --- | --- |
| xunit | 2.9.3 | 10 个测试项目（`TsubasaSharp.Crypto.Tests`、`Protocol.Tests`、`Socks5.Tests`、`Obfs.Tests`、`Streams.Tests`、`Config.Tests`、`Look.Tests`、`UpstreamStreams.Tests`、`Carrier.Tests`、`FakeTcp.Tests`）的测试框架 | Apache-2.0 | [Directory.Packages.props](../../Directory.Packages.props)、[tests/](../../tests/) 下各测试 csproj（含新增的 [Config.Tests.csproj](../../tests/TsubasaSharp.Config.Tests/TsubasaSharp.Config.Tests.csproj)、[Look.Tests.csproj](../../tests/TsubasaSharp.Look.Tests/TsubasaSharp.Look.Tests.csproj)、[UpstreamStreams.Tests.csproj](../../tests/TsubasaSharp.UpstreamStreams.Tests/TsubasaSharp.UpstreamStreams.Tests.csproj)、[Carrier.Tests.csproj](../../tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj)、[FakeTcp.Tests.csproj](../../tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj)）；本地 nuspec |
| xunit.runner.visualstudio | 3.1.5 | VSTest 测试运行器适配器 | Apache-2.0（不是 MIT；本地 nuspec 明确为 Apache-2.0） | 同上；本地 nuspec |
| Microsoft.NET.Test.Sdk | 18.13.0 | `dotnet test` 测试 SDK | MIT | 同上；本地 nuspec |

## 3. 仅 TUN 内存 spike 与真实 TUN 示例 harness 使用（不进入主项目或产品运行时）

`docs/dev/tun-spike/TunStackSpike.csproj` 与 `scripts/tun-real-example/TunRealExample.csproj` 都是不在 `TsubasaSharp.slnx` 中的独立工程，唯一直接包引用均为 `VpnHood.Net.TcpStack 9.1.908`；`src/`、`tests/` 的项目文件未引用 VpnHood 包。前者做无特权内存包链路，后者在 E2 Linux x64 上以真实 TUN 完成回显验证；Windows/macOS/Android 真实 TUN、生产适配层与生产采用仍未验证或未批准，LGPL-2.1-only 的合规路径仍待复核（见 [TUN 栈 ADR](adr/tun-stack.md) §2.2、§3.1 与 [真实 TUN 报告](tun-real/README.md)）。

| 组件 | 版本 | 用途 / 引入方式 | 许可证 | 来源证据 |
| --- | --- | --- | --- | --- |
| VpnHood.Net.TcpStack | 9.1.908 | TUN 内存 spike 与真实 TUN 示例 harness 的直接包引用（[TunStackSpike.csproj](tun-spike/TunStackSpike.csproj)、[TunRealExample.csproj](../../scripts/tun-real-example/TunRealExample.csproj)） | LGPL-2.1-only | 两个工程文件；本地 nuspec `<license>LGPL-2.1-only</license>`；[TUN 栈 ADR](adr/tun-stack.md) §2.1–§2.2 |
| VpnHood.Net.TcpStack.Abstractions、VpnHood.Net.Packets、VpnHood.Net.Toolkit | 9.1.908 | 上述两个 TUN harness 的传递依赖闭包 | LGPL-2.1-only（三个包本地 nuspec 均声明） | [TUN 栈 ADR](adr/tun-stack.md) §2.2；spike `obj/project.assets.json`；三个包的本地 nuspec |
| Microsoft.Extensions.Configuration、Microsoft.Extensions.Configuration.Binder、Microsoft.Extensions.DependencyInjection、Microsoft.Extensions.Logging、Microsoft.Extensions.Logging.Configuration、Microsoft.Extensions.Logging.Console、Microsoft.Extensions.Options.ConfigurationExtensions | 11.0.1 | 上述两个 TUN harness 的传递依赖闭包（配置、依赖注入、日志与选项） | MIT（七个包本地 nuspec 均声明） | [TUN 栈 ADR](adr/tun-stack.md) §2.2；spike `obj/project.assets.json`；七个包的本地 nuspec |

## 4. 仅基准、规范或互通对照使用（不进入产品运行时）

| 组件 | 版本 | 用途 / 引入方式 | 许可证 | 来源证据 |
| --- | --- | --- | --- | --- |
| Go 工具链 | 本机 CLI：`go version go1.27.1 windows/amd64`；正式 oracle 自报 `go1.27.3` | 构建/运行 Go oracle、生成或对照测试向量、构建 M1/M2/M4 互通的上游对端、M3 临时 `m3-upstream-relay` 与 M5 上游 fake-TCP 服务端（`tsubasa-server -transport faketcp`），并生成/对照 M5 fake-TCP 与 auto-wire 向量；仅基准与测试 | BSD-3-Clause | [基准方法与结果](benchmarks/final/summary.md)（软件版本）；[基准方法](benchmarks/methodology.md)；[M1 证据](evidence/m1-protocol-core.md)；[M2 FEC 证据](evidence/m2-fec-core.md)；[M2 HARQ 证据](evidence/m2-harq-evidence.md)；[M2 重排证据](evidence/m2-reorder-evidence.md)；[M3 上游 streams 备注](evidence/m3-upstream-interop-notes-zh.md)；[M4 obfs 规格](specs/m4-obfs-slice-zh.md)；[M5 fake-TCP 规范](specs/m5-faketcp-slice-zh.md)；[M5 自动载体规范](specs/m5-auto-slice-zh.md)；[M5 E1 证据](evidence/m5-faketcp-linux-raw/README.md)；本机 `go version` 与 `GOROOT/LICENSE` |
| 上游 tsubasa 参考副本与 oracle 模板 | commit `808c8d6b231d4e1fc29f75843717d72ce63227ff`；本机副本 `C:/CaChe/tsubasa-ref` | 规范、行为、KAT 与性能对照；M1 双向 L1 互通，M2 FEC/丢包/HARQ/重排实验，M3 上游 streams KAT 与临时 relay（`Config.Streams=true`），以及 M4 obfs KAT/互通的上游对端与 M5 fake-TCP/auto-wire 的只读语义核对及 KAT/oracle 向量（`relay/autowire.go`、`fake-tcp` 与 M5 生成器；临时副本运行 oracle，不复制上游源码进仓库）；`benchmarks/oracle-upstream/m0hot/main.go`、`vaes_width.go` 为 oracle 模板，`benchmarks/oracle-upstream/m1/`、`m2/`、`m3/`、`m4/`、`m5/`、`m5-auto/` 为相应 KAT/行为生成器；上游 Go 二进制仅作 oracle，不随仓库分发；仅测试/基准，不进入业务运行时 | **PolyForm Noncommercial License 1.0.0**（`PolyForm-Noncommercial-1.0.0`，source-available、非开源）；`NOTICE` 要求：`Required Notice: Copyright 2026 AFK-in-RL (https://github.com/AFK-in-RL)` | 2026-12-24 读取 `C:/CaChe/tsubasa-ref/LICENSE`、`NOTICE`、`README.md`（提交如上）；[密码学 ADR](adr/crypto-libraries.md) §2、§5；[M1 证据](evidence/m1-protocol-core.md)；[M2 FEC 证据](evidence/m2-fec-core.md)；[M2 HARQ 证据](evidence/m2-harq-evidence.md)；[M2 重排证据](evidence/m2-reorder-evidence.md)；[M3 上游 streams 规范](specs/m3-upstream-streams-slice-zh.md)；[M4 obfs 规格](specs/m4-obfs-slice-zh.md)；[M5 fake-TCP 规范](specs/m5-faketcp-slice-zh.md)；[M5 自动载体规范](specs/m5-auto-slice-zh.md)；[M5 E1 证据](evidence/m5-faketcp-linux-raw/README.md) |
| Python | 本机 `python --version` 为 3.14.7 | 仅运行自写的 M2 HARQ/重排、M3 代理与 CLI AOT 冒烟、M4 obfs 互操作/证据编排、M5 E1 UDP echo 脚本；脚本只导入标准库，不进入产品运行时 | PSF License Version 2（本机安装 `LICENSE.txt` 声明） | 本机 `python --version` 与安装目录 `LICENSE.txt`；[m2-harq-run.py](../../scripts/interop/m2-harq-run.py)、[m2-reorder-run.py](../../scripts/interop/m2-reorder-run.py)、[m3-proxy-harness.py](../../scripts/interop/m3-proxy-harness.py)、[m3-cli-aot-smoke.py](../../scripts/interop/m3-cli-aot-smoke.py)、[m4-obfs-interop.py](../../scripts/interop/m4-obfs-interop.py)、[udp_echo.py](../../scripts/interop/m5-faketcp/udp_echo.py) 的 import 列表 |
| iproute2（`tc`/netem、`ip`、veth、network namespace） | 未记录具体版本（E2 Ubuntu 24.04.5 LTS） | 仅 M2 netem 受控网络基线：搭建 veth、双侧 netem `delay`/`loss`/`rate` 并采集 `tc` 统计；测试/基准环境工具，不随仓库分发或进入产品运行时 | 未核对（本表尚未确认许可证） | [M2 netem 基线](benchmarks/m2-netem-baseline/README.md)；M2 netem 证据目录 |

> 核对说明：上述上游参考副本的 `LICENSE` 为 **PolyForm Noncommercial License 1.0.0**，并不是 AGPL-3.0；其 `README.md` 也说明它不是开源许可证，商业使用需另行许可。此处只记录该副本的核对结果，不对它与本仓库 AGPL-3.0-only 的兼容性作法律结论。
>
> 另一项只读研究：[QUIC look 首飞 ADR](adr/quic-look-first-flight.md) 记录了对上游 `main` 的只读核对，以及 M4 look 库切片的设计与边界（见 [M4 look 首片规范](specs/m4-look-slice-zh.md) 与 [实测证据](evidence/m4-look-first-flight/README.md)）；公开站点的单次探测只保存 datagram 形状/时序元数据，不复制站点 payload 或可复用字节。
>
> M5 E1 实测环境为 Ubuntu 24.04 / kernel `7.0.0-1013-oracle` x86_64，使用系统 raw socket、`iptables`/`nft`、`ss`/`ip` 与 Python 3 仅作测试机运行；系统内核、工具链及版本/许可证未逐一核对，不随仓库分发。见 E1 环境与清理核验。

测试数据与参考物（不进入产品运行时）：

- `tests/TsubasaSharp.Crypto.Tests/Vectors/*.json`（`fec-upstream-kat.json`、`mlkem768-kat.json`、`session-key-schedule.json`、M2 新增 `fec-decoder-kat.json`）：KAT 与行为对照数据；来源与生成方式见[密码学 ADR](adr/crypto-libraries.md) §5（上游 `internal/fec` 只读参考以及 Go oracle）与 [M2 FEC 证据](evidence/m2-fec-core.md) §2.1（上游 encoder/decoder 输出，仅作为测试向量）。
- `tests/TsubasaSharp.Protocol.Tests/Vectors/m1-handshake-kat.json` 与 `benchmarks/oracle-upstream/m1/m1_kat_generator_test.go`：M1 握手 KAT 向量及其 Go oracle 生成器，仅用于测试。
- `tests/TsubasaSharp.Protocol.Tests/Vectors/m2-fec-frames-kat.json`、`benchmarks/oracle-upstream/m2/m2_fec_frame_kat_generator_test.go` 与 `benchmarks/oracle-upstream/m2/fec_decoder_kat_test.go`：M2 FEC 帧（FECDATA/FECREPAIR/NACK）构造向量、解码器 KAT 生成器，仅用于测试/对照，不含运行时代码。
- `tests/TsubasaSharp.Obfs.Tests/Vectors/obfs-upstream-kat.json` 与 `benchmarks/oracle-upstream/m4/obfs_kat_generator_test.go`：M4 obfs 上游 KAT（4 组密钥派生、28 个固定向量与 12 个 live `Wrap` 向量，`schema: 1`，`upstreamCommit` 固定为 `808c8d6b...`）；由 gitignored 临时副本中的 Go 生成器导出后删除副本，仅用于测试/对照，不含上游运行时代码。
- [tests/TsubasaSharp.UpstreamStreams.Tests/Vectors/m3-streams-kat.json](../../tests/TsubasaSharp.UpstreamStreams.Tests/Vectors/m3-streams-kat.json) 与 [benchmarks/oracle-upstream/m3/m3_streams_kat_generator_test.go](../../benchmarks/oracle-upstream/m3/m3_streams_kat_generator_test.go)：M3 上游 streams KAT（18 个 uvarint、19 帧、9 包、2 个 quirk、18 个拒绝用例）；来源与复验见 [M3 上游 streams 规范](specs/m3-upstream-streams-slice-zh.md) 与 [证据备注](evidence/m3-upstream-interop-notes-zh.md)，仅用于测试。
- [tests/TsubasaSharp.Look.Tests/Vectors/sample-issue-6158-synthetic.json](../../tests/TsubasaSharp.Look.Tests/Vectors/sample-issue-6158-synthetic.json) 是合成的 6 数据报 / 6158 B 回环样例；[M4 look 首飞证据](evidence/m4-look-first-flight/README.md) 中的 `public-probe-*.json` 是 Cloudflare/Google 各一次短探测的被动首飞元数据（数据报长度、类别、时序），`mock-*` / `replay-*` 字节由本库 builder 或本地 mock 生成，不含原站 payload，仅作测试/证据，不作为上游源码或可复用字节库。
- M2 HARQ/重排、M3 Socks5/Streams/UpstreamStreams、M4 Look/Config 与 M5 FakeTcp/Carrier 的其余测试使用自写 C# 夹具、内存网络与内联字节向量；运行证据以未分发的上游 Go 二进制/临时 relay/临时复制的 upstream 为 oracle（见各证据与 [M3 上游 streams 备注](evidence/m3-upstream-interop-notes-zh.md)、[M5 fake-TCP 规范](specs/m5-faketcp-slice-zh.md)、[M5 自动载体规范](specs/m5-auto-slice-zh.md)）。
- [tests/TsubasaSharp.FakeTcp.Tests/Vectors/m5-faketcp-kat.json](../../tests/TsubasaSharp.FakeTcp.Tests/Vectors/m5-faketcp-kat.json) 与 [benchmarks/oracle-upstream/m5/faketcp_kat_generator_test.go](../../benchmarks/oracle-upstream/m5/faketcp_kat_generator_test.go)：M5 fake-TCP 上游 KAT（34+8+8 checksum、6 packet、8 scenario/69 step、2 window×3 phase），仅测试；来源、生成方式与运行结果见 [M5 fake-TCP 规范](specs/m5-faketcp-slice-zh.md) 与 [摘要](benchmarks/m5-faketcp/summary.md)。
- [tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json](../../tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json) 与 [benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go](../../benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go)：M5 Carrier 自动载体选择器的上游行为向量（23 场景 / 973 ops），由临时副本中调用真实上游 `autoWire` 的 Go oracle 生成；仅测试，见 [M5 自动载体规范](specs/m5-auto-slice-zh.md) 与 [证据](evidence/m5-auto-slice/README.md)。
- M2 E2 诊断的原始测量/环境/构建记录位于 [diag-20261224](benchmarks/m2-netem-baseline/diag-20261224/README.md)、[diag-20261224-final](benchmarks/m2-netem-baseline/diag-20261224-final/summary.json) 与 `docs/dev/evidence/m2-netem-diag-*`；由自写脚本和系统 netem/iproute2 生成，仅作基准/诊断证据，不进入产品运行时。
- [scripts/interop/](../../scripts/interop/) 下的 `m2-fec-loss-proxy.ps1` / `.cs`、`m2-harq-proxy.ps1` / `.cs`、`m2-harq-run.py`、`m2-reorder-proxy.ps1` / `.cs`、`m2-reorder-run.py`、`m3-proxy-harness.py`、`m3-cli-aot-smoke.py`、`m3-upstream-run.ps1`、`m3-upstream-client/`、`m3-upstream-relay/main.go`、`m4-obfs-interop.py`、`m4-look/LookTool/` 等：自写的本地 loopback/故障注入/证据编排/离线工具，不进入产品或业务运行时；`m3-cli-aot-smoke.py` 由 AOT 冒烟工作流调用。它们使用项目引用与已有包，未新增 NuGet（LookTool 经 Look 传递使用 BouncyCastle）。
- [scripts/interop/m5-faketcp/](../../scripts/interop/m5-faketcp/) 下的 `M5FakeTcpHarness.csproj`/`Program.cs`、`run-e1-framed-interop.ps1`、`remote-run-framed.sh`、`e1-upstream-attempt.sh` 与 `udp_echo.py`：自写的 Linux x64 raw-socket 自环/framed 上游互通 harness、E1 远程编排与 UDP echo 工具；harness 未加入 slnx，不进入产品或产品运行时；仅使用项目引用/BCL，未新增 NuGet。
- GitHub Actions `windows-latest`/`ubuntu-latest` runner 与安装的 .NET SDK（含 NativeAOT/ILCompiler 工具链）仅用于 CI 构建、测试、CLI AOT 冒烟、Android head 与基准证据；v12 全量 CI run `51631027395`（`88cfd13`，Windows 与 Ubuntu 均 success，[证据](evidence/v12-ci-51631027395.json)）；v12 CLI NativeAOT run `51631027362`（`88cfd13`，Windows 与 Linux x64 均 success，[证据](evidence/v12-ci-51631027362-aot.json)）；Android head 为 run `51611425589`（`160c06c`，调试签名 APK/模拟器冒烟）。这些 runner、预装工具（含 Android SDK/JDK）的许可证未单独核对；CI 日志/摘要保存在 `docs/dev/evidence/` 与 `docs/dev/benchmarks/`。除 Android head 新引用的 `Avalonia.Android` 外，本轮未新增其他直接 NuGet 包。
- [benchmarks/oracle-upstream/](../../benchmarks/oracle-upstream/) 下的 `m0hot`/`m1`/`m2`/`m3`/`m4`/`m5`/`m5-auto` Go oracle 模板与 KAT/行为生成器，以及 `benchmarks/oracle/katgen/` 的向量生成器：仅用于基准和测试向量，不进入业务运行时。

## 5. 仅构建期工具（不随仓库或产物分发）

| 组件 | 版本 | 用途 / 引入方式 | 许可证 | 来源证据 |
| --- | --- | --- | --- | --- |
| MinGW-w64 GCC、NASM、CMake、Ninja（以及 Git for Windows Perl） | ADR 记录：MinGW-w64 GCC 16.2.0、NASM 2.16.03、Ninja 1.13.2、CMake 4.5.2、Git for Windows Perl | 仅在维护者重建 `native/win-x64/libIPSec_MB.dll` 时使用；不参与普通 `dotnet build`，不随仓库或产物分发 | 仅构建期工具；本表未核对其许可证结论 | [密码学 ADR](adr/crypto-libraries.md) §2；[build-ipsec-mb.ps1](../../scripts/native/build-ipsec-mb.ps1) |
| Android SDK（API 37 构建目标）、OpenJDK 21.0.13.1 LTS、.NET Android workload 37.2.65/11.0.100 | 见左列（CI 证据 §1） | 仅 GitHub Actions 的 Android head 构建与 API 36 x86_64 模拟器冒烟使用；不随仓库分发 | 未核对 | [Android 证据](evidence/android-shell-160c06c/summary.md) §1；[App.Avalonia.csproj](../../src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj) |

## 6. 维护说明

- 新增或升级组件、替换原生二进制或改变上游参考用途时，应同步更新本文件所依据的 ADR 与证据。
- 许可证以包内/仓库附带的原始文本为准；尚未核对的项目应明确标记，不臆测许可证。VpnHood 的 LGPL-2.1-only 合规路径仍是未决项，详见 [TUN 栈 ADR](adr/tun-stack.md)。
- Android head 通过 `Avalonia.Android` 的 NuGet 依赖带入 AndroidX 等传递包，本表尚未逐项展开/核对；若要发布签名 APK/AAB，需在发布前补充这些传递依赖的许可证清单，不能把当前调试 APK 当作合规审计或发布产物。
