# Tsubasa-Sharp M0 收尾报告：交付、G0 闸门与未决项

> **2026-12-24 晚 v13/v14 更新（最新；下文 v12 的 596 项/旧 CI 数字为当时记录）**：本地 Release 全量 **617/617** 通过（10 个项目；FakeTcp 62→83），构建 0 警告/0 错误，见 [M5 加固证据](evidence/m5-faketcp-hardening/README.md)。 干净单根提交 `3cb0cd3` 的 CI run `51646942315` 在 Windows/Ubuntu 成功（[CI 记录](evidence/v13-ci-root-3cb0cd3.json)）。六条公网链路正式实测中 Sharp goodput 中位 4/6 不低于上游、CN–NL 98.66% 与 NL–HK 99.93% 低于上游，延迟/CPU 非全面更优，**G2 未通过**；见 [公网链路实测报告](benchmarks/public-links-v13/README.md)。**G0 仍未全部通过**：UDP 批量 pps 未明显超过逐包 syscall、产品服务/TUN 集成 AOT 等缺口仍在；Android 仅 CI 模拟器壳层、FakeTcp 可靠性切片未接生产、不改变本报告 G0 结论。隐私清理与历史重写见 [隐私清理报告](privacy-cleanup-zh.md)；最新总进度见 [PLAN §0.1](../PLAN.md)。

| 项 | 内容 |
| --- | --- |
| 日期 | 2026-12-24 |
| 基线 | [docs/PLAN.md](../PLAN.md) v0.4 + 2026-12-24 实施进度 §0.1（M0 收尾与 M1/M2/M3/M4 切片同步；原计划正文保留并标注） |
| 正式热循环冻结代码 | commit `4dd9191`（`4dd91911f4808bffed8b0a68f041c8d4fbfd623e`） |
| 后续验证提交 | `21a766b`（NativeAOT 基准 CI）、`cd7408d`（桌面 CI）、`16eeae5`（真实 TUN）、`909ec68`（M1 协议核心）、`df7965d`/`7947d61`/`ea006cd`/`456f2fc`（M2 FEC）、`00c1f0d`/`5c67d47`/`c0b02dd`（M2 HARQ、M3/M4 首片）、`e9d6c11`（重排/包长模型）、`51c049d`（UDP 诊断）、`7ba9109`（Config）、`0f97d7c`（E2 netem）、`af5e431`（Look）、`fbde2f0`/`7cb05ae`/`f55c9ae`/`e430cdf`/`160c06c`（Android，证据 `d275f23`）、`28ef5f1`/`2b67087`（CLI AOT M3/M4）、`5e9398a`（Config 测试行尾修正）；v12 `e4373f3`（M2 queue 回压修复）、`c507b8d`（M5 Carrier）、`88cfd13`（M5 FakeTcp）；最终 CI run `51631027395` success |
| 上游参考（只读） | `C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`；仅用于规范、oracle 与对照 |
| 关联 | [加密 ADR](adr/crypto-libraries.md) · [运行时形态 ADR](adr/runtime-form.md) · [Avalonia ADR](adr/avalonia-shell.md) · [TUN 栈 ADR](adr/tun-stack.md) · [基准方法](benchmarks/methodology.md) · [最终基准](benchmarks/final/summary.md) · [M2 报告](m2-report.md) · [M3 报告](m3-report.md) · [M4 报告](m4-report.md) · [Android 证据](evidence/android-shell-160c06c/summary.md) · [CLI AOT M3/M4 证据](evidence/aot-m3m4-28ef5f1/summary.md) · [M2 netem 基线](benchmarks/m2-netem-baseline/README.md) · [M3 上游 streams 证据](evidence/m3-upstream-interop-notes-zh.md) · [Look 首片证据](evidence/m4-look-first-flight/README.md) · [Issue #36 ADR](adr/quic-look-first-flight.md) · [M5 报告](m5-report.md) · v12 测试日志 · [v12 CI 记录](evidence/v12-ci-51631027395.json) · [第三方声明](third-party-notices.md) |

## 1. 结论摘要

**M0 交付物已完成，但 G0 仍未全部通过：UDP 批量 I/O 的 pps 目标未达成，产品服务/TUN 集成的 NativeAOT 与跨平台集成仍未验证；UI 项的 Android 外壳构建/启动缺口已补齐，但数据面 smoke、CI 启动耗时等仍未完成。CLI 的独立 NativeAOT 冒烟已覆盖基线、outer FEC 与 M3/M4 本地路径（无损 loopback），不等同于 M0 全部门禁。不能把 G0 标为通过，也不能把 M0 脚手架、M1 基线或后续 M2/M3/M4 切片当作完整隧道产品；M5 首片（Carrier 决策表、FakeTcp E1 raw）不改变门禁，也不计入 G0 通过；G2/L4/G7/G8 未通过，M2 仍未完成。**

- **CoreCLR 合成热循环达标**：固定 CPU 3、逐轮交替 3 次，C# 中位 **5.459 GB/s** vs Go 上游 oracle **4.776 GB/s**，**1.1431×（114.31%）≥110%**；三轮 digest 均为 `4c5946ad20ec737b`，见 [final/summary.md](benchmarks/final/summary.md)。这是合成 AEAD+FEC 核心循环，不是端到端隧道 goodput。
- **NativeAOT 基准与 CLI 冒烟**：GitHub Actions run `51473110256`（`21a766b`，success）中，加 `-p:IlcInstructionSet=native` 后 AOT 与 CoreCLR 都走 `gfni512` + Intel IPsec MB；AOT **5.441 GB/s** vs CoreCLR **5.602 GB/s**（**0.9711×**），digest 一致。这是 runner 单次对照，不是固定 CPU 3 轮，只覆盖 benchmark app。独立 CLI 的 NativeAOT 冒烟已在 Windows/Linux x64 覆盖 M3/M4：最新 run `51631027362`（`88cfd13`，success；[记录](evidence/v12-ci-51631027362-aot.json)）与历史 run `51607268171`（`28ef5f1`）对本地 TSMS/1 `relay`+`socks5` 及 `--obfs --obfs-prefix tls` 各做 4 个尺寸（1 B–128 KiB）回显，两平台均 2/2 stages、8/8 checks、395,266 B、`allStopped=true`，见 [AOT 冒烟证据](evidence/aot-m3m4-28ef5f1/summary.md)。更早的基线/FEC CLI 冒烟 run `51598277640`（`5c67d47`）保留为历史。均为短时无损 loopback，不是恢复/性能或产品服务/TUN 集成验证。
- **分配为 0，长稳见 §5**：5 trial × 2000 代全部 0 字节（[alloc.json](benchmarks/final/alloc.json)）；10 分钟合成 soak 的内存有界结果与各自范围见 §5。
- **真实 TUN 通过（范围受限）**：E2 Linux x64 4/4 载荷（8192–524288 B）通过真实 `/dev/net/tun` → VpnHood 9.1.908 → Stream 回显，SHA-256 全部一致、0 校验错、清理验证通过。仅 Linux x64 本地有序单连接；不是生产采用或性能/长稳结论，Windows/macOS/Android TUN 与 AOT 未验证。
- **桌面与 Android 外壳已有运行证据（范围受限）**：桌面 CI run `51472938264`（`cd7408d`）三个 job 均 success，产出 self-contained CoreCLR Release 包并做 8 s 存活冒烟；Android CI run `51611425589`（`160c06c`）产出 debug-signed Release APK 并在 API 36 x86_64 KVM 模拟器冷启动（TotalTime 7914 ms）、8 s 后进程存活且前台 resumed，截图见 [Android 证据](evidence/android-shell-160c06c/summary.md)。Android 仅模拟器/调试签名；桌面与 Android 均无 CI 启动耗时或数据面 smoke（本机 Windows 单次探索 3882 ms），更无真机/正式 AAB/交互/性能验证；**UI 项仍只是部分通过**。
- **测试与 CI（代码至 `88cfd13`）**：Release 全解构建 **0 警告 / 0 错误**；本地全量 **596 passed**（**38 Crypto + 124 Protocol + 44 Socks5 + 26 Streams + 24 Obfs + 94 Config + 117 Look + 22 UpstreamStreams + 45 Carrier + 62 FakeTcp**）；最终全量 CI run `51631027395`（`88cfd13`）在 Windows + Ubuntu 均 success（[记录](evidence/v12-ci-51631027395.json)）；此前 `c47c1b5` 的 486 项为历史快照。历史失败：Config 测试在 Windows 因样例 CRLF/LF 行尾差异失败，`5e9398a` 仅让比较规范化行尾（仍解析样本）后通过。上一里程碑 run `51599216589`（`c0b02dd`）的 197 项为历史快照。M1 协议核心与普通 v2 UDP 双向 L1 互通、负向回归，以及 M2 FEC/HARQ、M3 本地 TSMS/SOCKS5 代理、M4 obfs 均保留既有证据；v10 重排/包长模型、E2 netem 基线、M3 上游 streams 首片、M4 Look 与 Config/Padding 切片，以及 v12 的 M2 消融/回压修复与 M5 Carrier/FakeTcp 首片见 §12；均不改变门槛结论，**G0 仍未通过，G1/G3/G4/G5/G6/G7/G8/G11 也未通过**。

**最初阻塞与现状**：本机 Windows NativeAOT 仍缺 MSVC C++ Build Tools/Windows SDK（日志），已由 GitHub Actions 补齐 benchmark app 对照、CLI 基线/FEC 冒烟（历史 run `51598277640`）与 M3/M4 CLI 本地路径冒烟（run `51607268171`）；真实 TUN 已由 E2 Linux 补齐；桌面三 RID 发布/存活与 Android APK/模拟器启动已由 CI 补齐。仍缺：产品服务/TUN 集成的 AOT、Android 真机/正式 AAB 与 UI 数据面 smoke、桌面/Android CI 启动耗时、Windows/macOS/Android 真实 TUN，以及 UDP 批量 I/O 的 pps 门槛（诊断已完成但未达标）。后续 M2/M3/M4/M5 切片均不计入 G0 通过。

## 2. 环境与清理

| 环境 | 用途与关键配置 |
| --- | --- |
| 本地 Windows（SOAR-ECS） | CoreCLR C#/Go 正式 3 轮热循环、alloc、已提交 soak、本地构建与测试。Windows 10 企业版 10.0.19045 x64；16 物理核/32 逻辑；CPU 名 `General Purpose Processor`，未锁频；.NET SDK 11.0.101 / .NET 11.0.1，CoreCLR Release；Intel IPsec MB `3.1.0-dev (9a691004278e)`；Go oracle go1.27.3（VAES512、`gfni512`）；Avalonia 12.2.2 |
| GitHub Actions | NativeAOT benchmark 对照（Windows runner，run `51473110256` @`21a766b`）；全量测试 CI（Windows+Ubuntu；最新 run `51631027395` @`88cfd13`，596 项 success；此前 run `51616294806` @`c47c1b5`，486 项；再早 run `51599216589` @`c0b02dd`，197 项）；桌面发布（Windows/Linux/macOS，run `51472938264`）；Android 外壳构建/模拟器启动（run `51611425589` @`160c06c`）；CLI NativeAOT 冒烟（Windows+Linux x64，最新 run `51631027362` @`88cfd13` success；此前 run `51607268171` @`28ef5f1` 覆盖 M3/M4 本地路径；更早 FEC CLI run `51598277640` @`5c67d47`） |
| E1（`<ssh-target>`） | UDP 基线、批量 I/O 与批量 pps 诊断：AMD EPYC 7551，2 个逻辑 CPU（同一物理核的 SMT 兄弟），Ubuntu 24.04.5、kernel 7.0.0-1013-oracle、952 MiB；.NET 11.0.1 自包含 linux-x64。诊断已清理，临时目录/测试进程无残留 |
| E2（`<ssh-target>`） | 真实 TUN 与普通 v2 UDP netem 受控基线：Ubuntu 26.04.1、kernel 7.0.0-1015-oracle x86_64、Python 3.14.4；.NET 11.0.1 裁剪自包含 linux-x64；netem 使用双 netns+veth、双向 delay 60 ms/loss 5%/rate 100mbit/limit 1000 |
| 清理 | E1 `/tmp/tsubasa-udpio` 不存在、无测试进程（诊断记录 `REMOTE_ROOT_ABSENT`/`NO_BENCH_PROCESS`）；E2 `/tmp/tsubasa-tun` 已删除，`tsubasa-m0tun` 接口、`10.253.0.0/30` 路由与相关进程无残留（记录）；netem 基线后 netns/veth/qdisc/进程复核无残留（清理验证）；未修改其他服务器配置 |

## 3. G0 闸门逐项状态（PLAN §5.7）

| G0 要求 | 结论 | 证据 | 说明与缺口 |
| --- | --- | --- | --- |
| ① 桌面三端与 Android 均能发布并启动 Avalonia 12 外壳；记录启动时间、包体与 runtime；每 RID 至少一种运行时形态 Release 启动并完成一次数据面 smoke | **部分通过（Android 外壳已发布/启动；仍缺数据面 smoke 与 CI 启动耗时等）** | [Avalonia ADR](adr/avalonia-shell.md)、[桌面 CI 证据](evidence/desktop-ci-51472938264.json)、启动记录、[Android 证据](evidence/android-shell-160c06c/summary.md) | 桌面 run `51472938264` @`cd7408d` 三 job success，self-contained CoreCLR Release（SDK 11.0.101）：win-x64 zip 79,352,689 B / publish 222,495,892 B / 232 文件；linux-x64 tar.gz 46,913,081 B / 109,678,825 B / 230 文件；osx-arm64 tar.gz 46,787,523 B / 121,517,448 B / 230 文件；仅 8 s 进程存活（Windows 另读到 mainWindowTitle=Tsubasa-Sharp），无 CI 启动耗时、无数据面 smoke。Android run `51611425589` @`160c06c`：Release `net11.0-android37.0` debug-signed APK 28,601,668 B（SHA-256 `2e8b30a8de83257012dbb9a4768a25958675e2e5288848804373a5cf5e291f37`），API 36 Android 16 x86_64 KVM 模拟器冷启动 COLD TotalTime 7914 ms / WaitTime 7960 ms，8 s 后进程存活且前台 resumed，截图确认真实仪表盘。仅模拟器/调试签名，不是真机、正式 AAB、交互/性能/启动耗时或数据面 smoke 验收；UI 项仍部分通过。 |
| ② 同机同脚本同核 C# 加密+FEC 合成热循环 ≥ Go 110%；记录 NativeAOT 与 CoreCLR；批量 I/O pps 明显高于逐 syscall | **未通过（仅 UDP 批量 pps 项）** | §4；[final/summary.md](benchmarks/final/summary.md)、`nativeaot-ci/summary.txt`、[UDP I/O 基线汇总](benchmarks/udp-io/summary.md)、[批量 pps 诊断](evidence/udp-io-batch-pps-diagnosis.md)、[诊断摘要](benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/summary.md)、[CLI AOT M3/M4 证据](evidence/aot-m3m4-28ef5f1/summary.md) | CoreCLR C#/Go **114.31%** 达标；AOT vs CoreCLR CI 单次 **0.9711×**（5.441 vs 5.602 GB/s，均 `gfni512` + Intel IPsec MB，digest 一致），非固定 CPU 3 轮，仅 benchmark app。UDP 批量 I/O 的 syscall/消息可从 2.0 降至 2/batch，但 pps **未明显高于逐包 syscall**：E1 两 vCPU 为同一物理核 SMT 兄弟；新诊断 roundtrip 合并配对中位 0.961–1.038×，stream 仅温和提升（1.017–1.134×，个别配对 0.92–1.42×），绝对 22,927–27,756 pps 仍不到逐包方式约一半；`MSG_WAITFORONE` 使 stream 实际 syscall/消息约 0.58–0.80；~10% 主要来自上下文切换减少。**G0 批量 pps 要求未满足**，这是本项与 G0 未通过的直接原因；需要非 SMT 物理核、真实 NIC/GSO、Ring、Windows RIO 等继续实验，不降低门槛。独立 CLI AOT 已覆盖 M3/M4 本地路径：最新 run `51631027362` @`88cfd13` success（历史 `51607268171` @`28ef5f1`）（Windows/Linux x64，TSMS/1 `relay`+`socks5` 和 `--obfs --obfs-prefix tls`，各 4 尺寸、2/2 stages、8/8 checks、395,266 B、allStopped）；仅短时无损 loopback，不是上游 streams、丢包/性能或产品服务/TUN 集成验证。 |
| ③ TUN 读/写/解析正确；候选 TCP 栈或最小验证路径完成真实 TCP Stream；ADR 明确选择与未决风险 | **通过（Linux x64，范围受限）** | [真实 TUN 证据](tun-real/README.md)、[TUN 栈 ADR](adr/tun-stack.md) §4.2、`evidence/tun-real-*` | E2 Linux x64 4/4 载荷 8192/65536/131072/524288 B：真实 TUN 原始 IPv4 → VpnHood.Net.TcpStack 9.1.908 → `ITcpListener.AcceptAllAsync` → `ITcpClient.Stream` echo；真实内核 socket，SHA-256 全一致，0 校验错，接口/路由/目录/进程清理验证通过。仅 Linux x64、本地有序单连接；不是生产采用、性能或长稳证据。Windows/macOS/Android TUN 与 AOT 未验证。 |
| ④ 稳态逐包堆分配 0；满载 10 分钟无无界内存增长 | **通过（合成热循环范围）** | §5；[alloc.json](benchmarks/final/alloc.json)、[soak.json](benchmarks/final/soak.json) | 5 trial × 2000 代全部 0 字节，`steadyStateZeroAllocation=true`。长稳是固定时长循环的 WorkingSet/Private/GC 观察（§5）；只覆盖合成热循环与当前线程托管分配，不含真实数据面/原生 malloc 审计，不是泄漏证明。 |
| ⑤ 关键基准可一键复现，记录硬件/OS/.NET 版本与提交哈希 | **通过（Windows x64 本地范围）** | [基准方法](benchmarks/methodology.md)、[run-m0-bench.ps1](../../scripts/bench/run-m0-bench.ps1)、[summary.json](benchmarks/final/summary.json) 与 `raw/` | 脚本需显式提供 `-GoOracleExe` 或 `-GoSourceDir`；硬件/OS/.NET/commit 均有记录。CPU 型号为通用字符串、未锁频、CPU 3 为预跑后选定；结论不外推。 |

**总体：G0 未通过。** 第 ① 项已补 Android 外壳构建/启动，但仍缺 UI 数据面 smoke 与 CI 启动耗时（桌面和 Android 均只有外壳存活/启动证据），故为部分通过；第 ② 项热循环与 CLI AOT 冒烟通过，但 UDP 批量 pps 未达标，故未通过；第 ③–⑤ 项在各自限定范围内通过。后续 M2/M3/M4/M5 切片与收口**不计入 G0 通过**。

**未做，不得声称完成**：.NET 10 同代码对照、上游官方 yamabiko/tsubasa 二进制端到端对照、完整 Look 真实抓包/隐藏流量分析、p99/GC 暂停直方图；E2 netem 只是普通 v2 UDP 受控基线，不是 TUN/streams 或 G1/G4/G5；可选的 E1↔E2 互联速度测试未执行。

## 4. 合成热循环基准

### 4.1 CoreCLR：C# vs Go 上游 oracle（commit `4dd9191`，正式 3 轮）

**工作负载**：每代 16 个独立源包，每包 1200 B 明文；同一 AES-256-GCM 密钥、12 B nonce、16 B AAD；封包为 1216 B（含 16 B tag）；随后对 16 个封包帧做 GF(256) 0x11D FEC，产生 4 个修复符号（不计入逻辑字节）。每代逻辑字节 = 16 × 1200 = 19,200 B。C# 在 Windows x64 用 Intel IPsec MB 多缓冲 GCM + managed GFNI512 FEC；Go 用上游内部 VAES512/VPCLMULQDQ GCM + GFNI512 FEC 的 oracle。两进程串行、逐轮交替顺序、绑定同一逻辑 CPU 3（affinity `0x8`）。每进程预热 1500 ms、5 个 3000 ms 样本；每轮取样本中位数，三轮中位数再取中位数。每轮 C# 与 Go 的 digest 一致（`4c5946ad20ec737b`）。

| 轮次 | 顺序 | C# 逻辑 GB/s | Go 逻辑 GB/s | C#/Go | digest 一致 | 原始 JSON |
| ---: | --- | ---: | ---: | ---: | --- | --- |
| 1 | C# → Go | 5.459 | 4.695 | 1.1628× | 是 | C# / Go |
| 2 | Go → C# | 5.431 | 4.776 | 1.1372× | 是 | C# / Go |
| 3 | C# → Go | 5.478 | 4.811 | 1.1386× | 是 | C# / Go |
| **中位数** | — | **5.459** | **4.776** | **1.1431×（114.31%）** | 全部一致 | [summary](benchmarks/final/summary.md) |

- 封包吞吐（每代 16×1216 B）：C# 中位 5.532 GB/s，Go 4.839 GB/s；每代耗时中位 C# 3516.9 ns，Go 4020.3 ns（比值同为 1.1431×）。
- **门槛判定**：≥110% 的最低线在本机本提交通过，高出 4.31 个百分点；三轮各自的中位数比值也都 >110%。
- **方差**：C# 轮内样本范围第 1 轮 4.829–5.880、第 2 轮 4.622–5.492、第 3 轮 4.361–5.611 GB/s；Go 第 1 轮 4.644–5.024、第 2 轮 4.698–4.809、第 3 轮 4.736–4.817 GB/s。C# 有低值尾部（第 3 轮最低 4.361，低于 Go 中位），所以这是中位数口径的通过，不是每样本必胜；没有删除不利样本。
- **限制**：CPU 3 是探索预跑后选定（CPU 0 冒烟 C# 1.914 vs Go 2.592 GB/s；CPU 3 单轮预跑 C# 5.460 vs Go 4.746 GB/s）；固定核且逐轮交替只能缓解顺序偏差，不能消除共享宿主机噪声；未用特权性能计数器锁频。不能外推到其他 CPU/OS、NativeAOT、真实网络 goodput、CPU 秒/GB 或 p99（G1–G4 未测）。
- 该对比是合成核心循环，不是 yamabiko/tsubasa 官方二进制的端到端测试，也不是 G0 所要求的 UDP/fake-TCP 批量 I/O 场景。

优化轨迹（探索性前后测量，仅用于归因，不作为正式门槛数据；详见 [优化记录](optimize/)）：

| 阶段 | 观察 |
| --- | --- |
| BCL AesGcm + AVX2 FEC | combined 约 1.87–2.17 GB/s；AEAD-only 约 8.6–9.0 µs/代 |
| GFNI512 四修复 FEC + BCL AEAD | FEC-only 约 8.68–9.02 GB/s；combined 仍约 2.17 GB/s（AEAD 为主要瓶颈） |
| 托管 AES-NI/PCLMUL GCM 实验 | AEAD-only 2.20 GB/s，不优于 BCL；**否决进主线**（[0003](optimize/0003-rejected-managed-aes-gcm-simd.md)） |
| Intel IPsec MB 批量 Seal + suite/session 缓存 + 零拷贝 FEC 源帧 | quick combined 约 5.34 GB/s；正式 3 轮中位 5.459 GB/s（[0001](optimize/0001-gfni-fec-simd.md)、[0002](optimize/0002-native-aead-batch.md)） |

### 4.2 NativeAOT vs CoreCLR（GitHub Actions run `51473110256`）

| 指标 | NativeAOT | CoreCLR |
| --- | ---: | ---: |
| 中位逻辑吞吐 | 5.441 GB/s | 5.602 GB/s |
| 中位 sealed 吞吐 | 5.513 GB/s | 5.677 GB/s |
| 中位 ns/代 | 3529.0 | 3427.2 |
| FEC 路径 / AEAD | `gfni512` / Intel IPsec MB | 同左 |
| Digest | `4c5946ad20ec737b` | 同左 |
| AOT/CoreCLR 逻辑吞吐比 | **0.9711×** | — |

- run `51473110256`（commit `21a766b`，success）由 [m0-nativeaot.yml](../../.github/workflows/m0-nativeaot.yml) 触发，[run-m0-nativeaot.ps1](../../scripts/bench/run-m0-nativeaot.ps1) 用相同 hotloop 参数（16 源包、4 修复符号、1200 B、warmup 1500 ms、measure 3000 ms、5 样本）各跑一次 NativeAOT 与 CoreCLR；证据 `summary.txt`、[run.json](benchmarks/nativeaot-ci/run.json)、`nativeaot-ci/raw/`。
- 加 `-p:IlcInstructionSet=native` 后两者都使用 `gfni512` 与 Intel IPsec MB。首次基线 AOT 尝试（commit `c3a2948`，run `51472573227`）走了 `scalar-table` FEC，只有 **0.376 GB/s**（CoreCLR 5.536 GB/s，比值 0.0678），原因是基线 ILCompiler 镜像把托管 `Avx2.IsSupported`/`Gfni.V512.IsSupported` 折成 false；记录在 `baseline-attempt-c3a2948.txt` 与 [优化记录 0004](optimize/0004-nativeaot-instruction-set.md)。脚本现在会在 CoreCLR 报告 `gfni512` 而 AOT FEC 不是时让 CI 失败。
- **ISL 警告**：`native` 会按构建机 CPU 特性发出代码，产物不是可在任意旧 x64 上运行的基线二进制；向不同 CPU 分发需按目标构建或选保守指令集。
- **范围**：这是 GitHub 托管 Windows runner 上的单次同作业前后对照，不是固定 CPU 3 轮的正式基准；只覆盖 benchmark app。独立 CLI 的 NativeAOT 短时冒烟已在 Windows/Linux x64 CI 通过，最新 run `51631027362`（`88cfd13`，success，默认指令集；历史 `51607268171` @`28ef5f1`）覆盖 `--help`、1024 B 基线、FEC 5120 B 与 M3/M4 本地路径（TSMS/1 `relay`+`socks5`、`--obfs --obfs-prefix tls`，4 尺寸、395,266 B、2/2 stages、8/8 checks），见 [AOT 冒烟证据](evidence/aot-m3m4-28ef5f1/summary.md)；仅短时无损 loopback，不覆盖上游 streams、丢包/HARQ、性能或产品服务/TUN 集成。更早基线/FEC CLI 冒烟为历史 run `51598277640` @`5c67d47`。本地 Windows AOT 仍缺 MSVC/Windows SDK（失败日志）。

## 5. 分配与长稳

**稳态分配**（[alloc.json](benchmarks/final/alloc.json)，commit `4dd9191`，`--mode alloc --allocation-iterations 2000`，native AEAD + `gfni512`）：预热 2000 代后，5 trial × 2000 代，`GC.GetAllocatedBytesForCurrentThread` 结果 `[0, 0, 0, 0, 0]` 字节，`allocatedBytesPerIteration=0`、`steadyStateZeroAllocation=true`。该次 `processAffinity=0xFFFFFFFF`（未绑核）；只测当前线程托管堆分配，不覆盖原生/非托管 malloc、其他线程或全数据面。

**补充复测（M1 代码状态）**（[soak-native.json](benchmarks/final/soak-native.json)，commit `996383f`，native AEAD + GFNI FEC，固定 CPU 3）：`elapsedSeconds=600.0000046`、`iterations=182,997,392`（逻辑字节 3,513,549,926,400）；WorkingSet 26,796,032 → 32,714,752 B（max 32,714,752，peak 32,718,848），Private 8,978,432 → 13,316,096 B（max 13,316,096），managed heap 823,640 → 1,183,544 B；GC 0/0/0；121 个约 5 s 快照；`processAffinity=0x8`、`processorCount=1`；累计 digest `51744c4b2993feea`（累计运行口径）。两次原生 10 分钟测试的 WorkingSet/Private 均为早期上升后平稳，未见持续增长；仍只覆盖合成热循环。

**已提交的 10 分钟长稳**（[soak.json](benchmarks/final/soak.json)，commit `4dd9191`，native AEAD + GFNI FEC，固定 CPU 3）：`elapsedSeconds=600.0000029`、`iterations=173,513,776`（逻辑字节 3,331,464,499,200）；WorkingSet 26,845,184 → 33,337,344 B（max 33,337,344，peak 33,341,440），Private 8,994,816 → 13,365,248 B（max 13,721,600），managed heap 823,640 → 1,183,320 B；GC 0/0/0；121 个约 5 s 快照；`processAffinity=0x8`、`processorCount=1`；累计 digest `52b916ca1b6fd50b`（累计运行口径，不能与 §4 每轮 gen-0 digest 比较）。

**更早的 BCL + GFNI 基线**（仅本地 `artifacts/m0/final-soak.json`，gitignored、未提交；`aead=AesGcm (.NET built-in)`，未绑核，commit=`unknown`）：600.0000153 s、67,553,152 代；WorkingSet 26,046,464 → 31,526,912 B（max 31,526,912），Private 9,474,048 → 12,627,968 B（max 13,164,544），GC 0/0/0。只作历史基线，不是最终 native 配置数据。

长稳是固定时长观察，不是泄漏证明；未采集 p99/GC 暂停直方图或真实数据面负载。以上长稳均只覆盖合成热循环（单线程 AEAD+FEC，非网络/TUN）。

## 6. 密码学、FEC 与测试

- **测试与 CI**：Release 全解构建 **0 警告 / 0 错误**；本地全量 **596 passed**（**38 Crypto + 124 Protocol + 44 Socks5 + 26 Streams + 24 Obfs + 94 Config + 117 Look + 22 UpstreamStreams + 45 Carrier + 62 FakeTcp**）。最终全量 CI run `51631027395`（`88cfd13`）在 Windows + Ubuntu 均 success（[记录](evidence/v12-ci-51631027395.json)；此前 `51616294806` @`c47c1b5` 为 486 项历史快照）；此前 Config 测试在 Windows 上因样例 CRLF/LF 差异失败，`5e9398a` 仅让测试比较规范化行尾（仍解析样例）后修复。上一里程碑 run `51599216589`（`c0b02dd`，197 项）与 run `51485260867`（`456f2fc`，93 项）是历史快照。新增测试项目 Config/Look/UpstreamStreams 详见证 [M4 报告](m4-report.md)、[M3 报告](m3-report.md) 与 [基准方法](benchmarks/methodology.md) §7。另有非 xunit 的本地端到端负向回归 [run-m1-negative.ps1](../../scripts/interop/run-m1-negative.ps1)，在已验证代码上复跑 4 场景 / 41 条断言 PASS（[证据](evidence/m1-negative-evidence.md)、日志）；依赖 Go 上游二进制，不在 CI 单测命令中。所有单测均在 CoreCLR 上运行，不外推为 NativeAOT 测试。CLI NativeAOT 冒烟最新 run `51607268171`（`28ef5f1`；[证据](evidence/aot-m3m4-28ef5f1/summary.md)）覆盖 M3/M4 本地路径；仍不是 NativeAOT 单测，不覆盖上游 streams、HARQ 丢包、性能、产品服务/TUN。
- **Crypto（38）**：KAT、native backend differential、BCL fallback 38/38 通过。覆盖 Argon2id→PSK（2 向量）、X25519 RFC 7748（内置与 BouncyCastle 回退）、HKDF RFC 5869、AES-256-GCM NIST TC13/TC16 与坏标签、ML-KEM-768（Go 固定种子公钥/密文 + BC 封装解封装往返）、会话密钥表（初始/普通 ML-KEM 升级/QUIC look hybrid 升级）、FEC 上游 Go fixture 逐字节 4 修复符号 + 标量方程 + 零拷贝校验；原生 Intel IPsec MB 120 用例跨 64-job burst 与 BCL 逐字节一致，并用 BCL Open 验证。M2 新增 `FecDecoderTests` 11 项：上游 decoder oracle 5 场景 KAT（不同长度/丢失、k=8 全丢、混合重复、多代交错、k=256 部分丢）、FIFO 淘汰、seed 去重、`k+8` 上限、畸形输入不建代、空负载语义等，见 [m2-fec-core.md](evidence/m2-fec-core.md)。
- **Protocol（121）**：M1 的握手 KAT、错误口令、时间戳、重放窗口、畸形输入、1200 条确定性随机输入的模糊测试、FRAG 重组继续通过（详见 [m1-protocol-core.md](evidence/m1-protocol-core.md)）；M2 新增 `FecFrameTests` 7、`OuterFecTests` 7、`CliSessionLifetimeTests` 2；M2 HARQ 新增 `OuterFecHarqTests` 10（NACK 观测与 50 ms settle、两份间隔 20 ms、100 ms 重试/3 次上限/400 ms 截止、旧代与新代、重复/过期/未知 NACK 忽略、保留期限、禁用时不 NACK、内存闭环两源恢复、MTU 内 FecField 广告与 `--harq` 需 FEC 等）；M2 第一片后 Protocol 为 55，M2 HARQ 后为 65。v10 新增 56 项：重排 29（ReorderBuffer 15、CLI receiver 集成 4、CLI 选项 10）与包长模型 27（PacketSizing 13、SizeProbeCodec 7、SizeDiscovery 7）；重排默认关闭、本地 loopback 5 场景/30 检查见 [重排证据](evidence/m2-reorder-evidence.md)，包长仅模型/未接 CLI，见 [包长证据](evidence/m2-sizing-evidence.md)。另有独立项目的 **UpstreamStreams 22、Carrier 45、FakeTcp 62 项**（10 Go-oracle 字节 KAT + 12 状态机），见 [M3 上游证据](evidence/m3-upstream-interop-notes-zh.md)。
- **会话表修正**：普通两阶段 ML-KEM 升级用原始 `ek||ct`；QUIC look 一次性混合握手才用 `tsubasa-hybrid-v1|ek||ct`；`DeriveUpgraded`、`DeriveHybridUpgraded` 与通用 transcript 入口均有 Go oracle KAT。
- **原生 AEAD**：仅 `Seal` 走 Intel IPsec MB，`Open` 仍为 BCL；`NativeLibrary` 动态加载，缺库/非 x64/CPU 不满足/自检失败时回退 BCL；`TSUBASA_AEAD_BACKEND=bcl` 可强制回退。版本、许可、P/Invoke 边界与支持矩阵见 [加密 ADR](adr/crypto-libraries.md)。
- **FEC 范围**：外层 baseline 系数的编码器、解码器、帧编解码与 CLI FEC 收发已实现；CLI 侧每 20 ms flush 未满代，默认关闭。M2 HARQ/NACK 请求-应答闭环已实现（提交 `00c1f0d`、`5c67d47`；[M2 HARQ 证据](evidence/m2-harq-evidence.md)）；**仍未实现** streams 的 mixed 系数、自适应冗余、数据面批量 I/O/缓冲池；重排缓冲已有库+CLI opt-in（默认关闭，仅本地 3 包场景验证）；包长模型（PROBEREQ/PROBE/SIZES `0x11`/SizeDiscovery）仅在库中，未接 CLI/数据面，不是完整上游探测/PMTU。M2 第一片的单丢包注入、HARQ 双丢包、5 场景重排和 E2 netem 基线都不等同于 G1/G4/G5 或完整 M2。
- **依赖说明**：上游仅作只读规范/行为 oracle；`benchmarks/oracle*` 的 Go 代码不进入产品运行时；Intel IPsec MB 为第三方原生库，DLL 与许可证随仓库（[第三方声明](third-party-notices.md)）。

## 7. TUN：真实链路与选型

- **结论**：E2 Linux x64 真实 TUN 4/4 通过。候选 `VpnHood.Net.TcpStack 9.1.908` 在 [TUN 栈 ADR](adr/tun-stack.md) 中被有条件首选（置于本项目自己的 `ITcpTerminator` 边界后）；ADR 记录了无拥塞控制、无窗口扩大（最大 65535）、无乱序重组/SACK、无时间戳/TIME_WAIT、简化状态机、无 IPv4 分片处理等边界。
- **真实路径**：Python 真实内核 socket → 本地 `/30` 路由 → `/dev/net/tun`（`tsubasa-m0tun`，`IFF_TUN|IFF_NO_PI`，MTU 1500）→ `VpnHood.Net.TcpStack 9.1.908` → `ITcpListener.AcceptAllAsync` → `ITcpClient.Stream` 回显 → 同一 TUN 写回内核。

| 载荷 B | TUN 读/写包 | TUN 校验错（入/出） | Stream 读 / 回显 B | 客户端 |
| ---: | ---: | ---: | ---: | --- |
| 8,192 | 23 / 18 | 0 / 0 | 8,192 / 8,192 | exit 0，SHA-256 一致 |
| 65,536 | 86 / 78 | 0 / 0 | 65,536 / 65,536 | exit 0，SHA-256 一致 |
| 131,072 | 149 / 146 | 0 / 0 | 131,072 / 131,072 | exit 0，SHA-256 一致 |
| 524,288 | 547 / 607 | 0 / 0 | 524,288 / 524,288 | exit 0，SHA-256 一致 |

- 4 次合计 `accepted=4`、`completed=4`、`streamBytesRead=streamBytesEchoed=729,088`，`inBadChecksums=outBadChecksums=0`，`readErrors=writeErrors=echoErrors=0`；每次 `RESULT: PASS`、`interfaceRemoved=True`、客户端 exit 0。清理确认接口、路由、`/tmp/tsubasa-tun` 与相关进程均无残留（最终清理）。
- **范围**：仅 E2 Linux x64、单一本地 IPv4 `/30`、本地有序链路、单连接、最大载荷 524,288 B；未做丢包/乱序注入、并发、性能、长稳或上游完整测试集。不是生产采用批准，也不改变 G0 其他项；Windows/macOS/Android 真实 TUN 与 AOT 未验证，DNS/fake-IP/NAT/规则、生产 `ITcpTerminator` 适配不在本次范围。此前无特权内存注入 6/6 与 win-x64 trimmed 6/6 仍有效（[spike README](tun-spike/README.md)）。
- 证据：[tun-real/README.md](tun-real/README.md)、[TUN 栈 ADR](adr/tun-stack.md) §4.2、`evidence/tun-real-*`（例：8192 B harness）；复现：[run-on-e2.ps1](../../scripts/tun-real-example/run-on-e2.ps1)。

## 8. Avalonia 外壳、桌面发布与 Android 启动

- CI run `51472938264`（commit `cd7408d`，success）在 Windows x64、Linux x64、macOS arm64 三个 job 全部 success；SDK 11.0.101，Release，self-contained CoreCLR（`NativeAOT not used`）。证据 [desktop-ci-51472938264.json](evidence/desktop-ci-51472938264.json)；细节见 [Avalonia ADR](adr/avalonia-shell.md) 与 [.github/workflows/m0-desktop.yml](../../.github/workflows/m0-desktop.yml)。

| 平台 / RID | 包（字节） | 发布字节 / 文件数 | 冒烟结果 |
| --- | ---: | ---: | --- |
| Windows x64 / `win-x64` | zip 79,352,689 | 222,495,892 / 232 | PASS：process alive，`mainWindowTitle=Tsubasa-Sharp` |
| Linux x64 / `linux-x64` | tar.gz 46,913,081 | 109,678,825 / 230 | PASS：`xvfb-run` 下存活 8 s |
| macOS arm64 / `osx-arm64` | tar.gz 46,787,523 | 121,517,448 / 230 | PASS：runner 窗口会话存活 8 s |

- **限制**：冒烟只验证短时（最多 8 s）进程存活，不测启动耗时，也不证明页面可交互或视觉正确；CI **没有**启动耗时数据。桌面端唯一启动耗时是本地 Windows 单次探索 `3882 ms`（`shell-launch.txt`），不是可重复统计或其他平台数据。无数据面 smoke，无截图/视觉验收。
- 外壳为本地导航/主题/状态空壳，明确显示未连接状态，不伪造连接状态；无引擎接入。桌面端选定形态为 self-contained CoreCLR Release；NativeAOT 未用于桌面。
- **Android 已构建并启动（仅模拟器）**：Android head 经 `fbde2f0`、`7cb05ae`、`f55c9ae`、`e430cdf`、`160c06c` 落地；CI run `51611425589`（commit `160c06c`，证据归档 `d275f23`）在 GitHub Ubuntu runner 上 `build-apk` 与 `emulator-smoke` 两个 job 均 success。产物为 Release `net11.0-android37.0`、debug-signed APK **28,601,668 B**（SHA-256 `2e8b30a8de83257012dbb9a4768a25958675e2e5288848804373a5cf5e291f37`）；包内 `arm64-v8a` 与 `x86_64` 均含 `libcoreclr.so`，确认是 CoreCLR 而非 NativeAOT；不是正式发布签名/AAB，也无真实设备验证。AVD 为 API 36.1 Android 16 x86_64 google_apis（KVM、无窗口），`adb install` 成功，`am start -W` 得 `Status ok`、`LaunchState COLD`、**TotalTime 7914 ms**、WaitTime 7960 ms；8 s 后 PID 2147 存活且前台 resumed，logcat 未见 FATAL EXCEPTION；[截图](evidence/android-shell-160c06c/emulator/screenshot.png) 为真实深色仪表盘（未连接、隧道未启动、底部五页签）。
- **Android/UI 边界**：仅模拟器冷启动→存活→前台→截图，无真实 arm64 设备、正式 AAB/签名、交互导航/主题切换、性能、后台恢复或数据面 smoke；桌面 CI 也只做 8 s 存活。UI 项仍部分通过；iOS 不在 v1.0 范围，也无证据。详见 [Android 证据](evidence/android-shell-160c06c/summary.md)。

## 9. M1 协议核心与 L1 互通

- **交付**（commit `909ec68`）：`TsubasaSharp.Protocol` + 测试 CLI（client/server）。范围为普通 v2 UDP 基线：握手、`capabilities=0` 会话、DATA/FRAG/KEEPALIVE/none、字段 TLV、每 `(phase, path)` 重放窗口、KAT、错误/畸形输入处理。CLI 为框架依赖 CoreCLR，`capabilities=0`，**不包含** PQ/streams/FEC/carry/paths。
- **L1 互通**（Windows IPv4 loopback）：我方 client ↔ 上游 Go server、上游 Go client ↔ 我方 server 两个方向；载荷 1/64/1100/1300/3000/9000 B 全部 echo **PASS** 且 `attempts=1`（`m1-interop-run.log`）。
- **测试**：该切片交付时为 39 项 Protocol 测试（覆盖握手 KAT、错误口令、时间戳、重放、畸形输入、1200 条确定性模糊输入、FRAG，[m1-protocol-core.md](evidence/m1-protocol-core.md)）；M2 第一片后 Protocol 增至 55、Crypto 38；至 v12 Protocol 124（含重排/包长 56 与 CliOutboundQueueTests 3）、Socks5 44、Streams 26、Obfs 24、Crypto 38，另有 Config 94、Look 117、UpstreamStreams 22、Carrier 45、FakeTcp 62，全量 596 项（见 §6；最终 CI run `51631027395` 在 `88cfd13` 上成功）。
- **端到端负向回归**（[m1-negative-evidence.md](evidence/m1-negative-evidence.md)，运行日志，退出码 0）：本地 loopback 故障代理下 4 个场景 / **41 条断言全部 PASS**，总耗时 19,339 ms（含约 3.6 s CLI Release 构建）：我方 client 与上游 server、上游 client 与我方 server 各自握手丢首个 init 和 response 后以不同新 init 重试并恢复；代理将消费过的加密 DATA 原样重放到两个方向，我方对应端点未产生新应用回显/上游请求，进程无错误且后续新载荷仍可回显；错误口令两个方向均未建立会话或投递数据。该脚本不修改产品代码、无新增第三方包，不在 CI 中运行。
- **范围限制**：仅本地 IPv4 loopback、Windows/PowerShell 7；负向回归只丢握手 init/response，未验证 DATA 丢失重传、会话后重排/拥塞/长稳；回放仅覆盖已消费 DATA（各有界 700 ms 观察窗口），未来计数器、多路径/phase1 与长期窗口边界未做端到端注入（窗口边界由单测覆盖）；响应被丢弃会在服务端留下一个孤儿会话（无空闲清理），属已知限制。未在默认 `-window auto`/streams/重排开启的上游配置下验证。独立 CLI NativeAOT 冒烟已通过（[M2 报告 §3.4](m2-report.md#34-cli-nativeaot-收口与-ci)）；FEC 启用后的与上游互通及丢包恢复见 [M2 报告 §3.2–3.3](m2-report.md)，该验证 HARQ 关闭、仅丢单个源；后续 [M2 HARQ 证据](evidence/m2-harq-evidence.md) 覆盖 HARQ 双丢包，但仍不改变 M1 基线的未验证范围。**M1 首个切片、其负向补测与 M2 第一片已交付，但 G0 未全部通过**；本基线不构成 G0 的补证，也不是可用的隧道产品。

## 10. 剩余工作

1. **UDP 批量 I/O（G0 未通过项）**：E1 批量 pps 诊断确认 syscall 大幅下降但 pps 没有明显优势，且两 vCPU 是同一物理核 SMT 兄弟；继续做非 SMT 物理核、真实 NIC/GSO、kernel bypass/Ring、Windows RIO 等实验，把 syscall 降幅转为可重复 pps 提升；不降低 G0 门槛。详见 [诊断证据](evidence/udp-io-batch-pps-diagnosis.md)。
2. **Android 与 UI G0**：Android 外壳已由 CI 模拟器构建/启动（见 §8）；仍缺真机/正式签名 AAB、交互/主题/后台恢复/性能、CI 启动耗时与数据面 smoke；桌面同样缺 CI 启动耗时、数据面 smoke 与交互/视觉验收。
3. **产品级 NativeAOT**：独立 CLI 的 NativeAOT 冒烟最新 run 为 `51631027362` @`88cfd13` success（历史 `51607268171` @`28ef5f1`）（Windows/Linux x64，包含 TSMS/1 relay/socks5 与 `--obfs --obfs-prefix tls` 的本地短时回显；[证据](evidence/aot-m3m4-28ef5f1/summary.md)）；仍待产品客户端服务、TUN/引擎集成、服务化安装、更多 RID、上游 streams 路径、FakeTcp 与丢包/性能的原生验证；M5 FakeTcp/AOT 尚未验证。benchmark 对照用的 `IlcInstructionSet=native` 绑定构建机 CPU 特性，分发需按目标构建或选保守指令集；本地 MSVC 工具链仍缺。
4. **TUN 其余范围**：Windows/macOS/Android 真实 TUN、IPv6、丢包/乱序/并发/高 BDP/性能/长稳；生产 `ITcpTerminator` 适配、DNS/fake-IP/NAT/规则、LGPL 合规复核。
5. **M2、M3、M4 及其余计划项**：M2 已有 FEC/HARQ、CLI opt-in 重排（仅无损 3 包 loopback）、包长模型（未接数据面）与 E2 netem 受控基线（普通 v2 UDP，C# 丢包/goodput/CPU 明显落后，配置不完全相同）；仍缺重排深度/超时/Reset 端到端与 AOT、上游包长发现/PMTU、自适应冗余、数据面批量 I/O/缓冲池及 G1/G4/G5 测量。M3 现有自研 TSMS/1 代理与上游 streams 首片（4096–1048576 B 单流功能互通）；仍缺 streams FEC/REPAIR、pacing/CC、产品化 `FieldReport`、CLI/SOCKS5/TUN 接线、上游双向/丢包/跨主机/长稳与 G3 测量，另缺 HTTP 代理/系统代理/连接池等。M4 现有 obfs、Look 首片（mock/单次公开探测/离线回放）与 Config/Padding 规划；仍缺 Look 运行时接入、完整 QUIC/TLS 状态机、真实 pcap/隐藏流量验证、后台刷新调度、padding 线格式/默认档位/KAT/开销测量与 G6/G7/G11 测量。其余：PQ/carry/多路径、会话后 DATA 丢包/重排/拥塞/长稳、重试上限与服务端空闲会话清理、CLI 优雅退出、.NET 10 对照、E1↔E2 可选互联速度测试未完成。

## 11. 复现入口

```powershell
# 全量构建与测试（本地 Release 596 项；最终 CI run 51631027395 在 88cfd13 上成功）
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build

# CoreCLR C#/Go 正式同核对（3 轮；需要 Go oracle 或上游副本）
pwsh -File scripts/bench/run-m0-bench.ps1 -OutDir artifacts/m0/reproduce -Cpu 3 -Runs 3 `
  -GoOracleExe artifacts/m0/go-m0hot.exe -Commit 4dd9191
# 完整参数（-CpuNote 等）与原地 -Force 用法见 benchmarks/final/summary.md

# 分配与长稳（写入新路径；长稳正式运行还通过 ProcessorAffinity=8 固定 CPU 3）
dotnet src/TsubasaSharp.Benchmarks/bin/Release/net11.0/TsubasaSharp.Benchmarks.dll --mode alloc --allocation-iterations 2000 --commit 4dd9191 --json artifacts/m0/reproduce-alloc.json
dotnet src/TsubasaSharp.Benchmarks/bin/Release/net11.0/TsubasaSharp.Benchmarks.dll --mode soak --soak-seconds 600 --soak-interval-seconds 5 --commit 4dd9191 --json artifacts/m0/reproduce-soak.json

# NativeAOT vs CoreCLR（本机需 MSVC + Windows SDK；CI 同款脚本）
pwsh -File scripts/bench/run-m0-nativeaot.ps1 -Commit (git rev-parse HEAD)

# UDP 批量 I/O（E1；完整参数与证据路径见 benchmarks/udp-io/summary.md）
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir artifacts/udp-io/reproduce -Mode roundtrip -Samples 5 -Payloads '64,1200' -BatchSizes '32,64' -Cpu 0

# 真实 TUN（E2 Linux x64；需要 SSH key 与远端 sudo）
pwsh -NoProfile -File scripts/tun-real-example/run-on-e2.ps1 -PayloadBytes 65536 -RunLabel 65536

# M1 L1 互通（Windows loopback）
pwsh -NoProfile -File scripts/interop/run-m1-interop.ps1

# M1 端到端负向回归（需要缓存的上游 client/server 二进制，或 gitignored 上游源码副本）
pwsh -NoProfile -File scripts/interop/run-m1-negative.ps1

# M2 FEC 无丢包双向互通与单丢包恢复（本地 loopback，需要同一套上游二进制）
pwsh -NoProfile -File scripts/interop/run-m2-fec-interop.ps1
pwsh -NoProfile -File scripts/interop/run-m2-fec-loss.ps1

# M2 HARQ 两丢包恢复（本地 loopback；已构建后可加 --skip-build）
python scripts/interop/m2-harq-run.py

# M3 本地 SOCKS5 → TSMS/1 → v2 UDP 回环（第二条为加 -Obfs -ObfsPrefix tls 的 obfs 版本）
pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild
pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild -Obfs -ObfsPrefix tls

# M4 obfs 与上游互通（本地 loopback；需要同一套上游二进制）
pwsh -NoProfile -File scripts/interop/run-m4-obfs-interop.ps1 -SkipBuild

# M2 重排 5 场景/30 检查（本地 loopback、需要上游二进制；已构建可加 --skip-build）
python scripts/interop/m2-reorder-run.py

# M2 E2 netem 受控基线（需 E2 SSH/sudo；复现到新目录，完整参数见 benchmarks/m2-netem-baseline/README.md）
pwsh -NoProfile -File scripts/bench/m2-netem/run-e2.ps1 -Rounds 3 -Pps 2000 -PayloadBytes 1200 -WarmupSeconds 2 -SettleSeconds 1 -DurationSeconds 10 -DrainSeconds 2 -ShortRounds 3 -ShortPayloadBytes 1100 -EvidenceDir docs/dev/evidence/m2-netem-baseline -BenchmarkDir docs/dev/benchmarks/m2-netem-baseline

# M3 上游 streams 首片功能互通（临时上游 Go relay envelope + TCP echo；默认 4096 B，可 -PayloadBytes）
pwsh -NoProfile -File scripts/interop/m3-upstream-run.ps1 -PayloadBytes 4096

# M4 Look 首片：本地 UDP mock 完整闭环（输出到 evidence 目录会覆盖样本；先写入独立目录）
dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll mock-e2e --out-dir artifacts/look-reproduce

# M4 Config/Padding：只读校验样本（首次先构建 Config.Tool；完整命令见 evidence/m4-setup-spec-zh.md）
dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release -- validate src/TsubasaSharp.Config/samples/china-default.json
```

CI 工作流：[ci.yml](../../.github/workflows/ci.yml)（push/PR，Windows+Ubuntu 全量测试；最终 run `51631027395` @`88cfd13` success，596 项；此前 v10 run `51616294806` @`c47c1b5` 为 486 项历史快照）、[m0-nativeaot.yml](../../.github/workflows/m0-nativeaot.yml)（benchmark app 对照 run `51473110256`）、[m0-desktop.yml](../../.github/workflows/m0-desktop.yml)（桌面三 RID run `51472938264`）、[m0-android.yml](../../.github/workflows/m0-android.yml)（Android APK/模拟器 run `51611425589`）、[m1-cli-nativeaot.yml](../../.github/workflows/m1-cli-nativeaot.yml)（CLI NativeAOT 短时冒烟，最新 run `51631027362` @`88cfd13` success；历史 run `51607268171` @`28ef5f1` 覆盖 M3/M4 本地路径）。所有命令均为非交互式；E1/E2 脚本只使用各自授权的临时目录并自清理。复现就地覆盖正式结果前请阅读 `benchmarks/final/summary.md` 的 `-Force` 说明。

## 12. v10/v12 增量切片摘要（不计入 G0 通过）

| 切片 | 已落地与证据 | 范围/未完成 |
| --- | --- | --- |
| M2 重排与包长模型（`e9d6c11`） | CLI 默认关闭 `--reorder[=DEPTH|Nms]`，5 场景/30 检查 PASS（[重排证据](evidence/m2-reorder-evidence.md)）；库内 PacketSizing/SizeProbeCodec/SizeDiscovery 27 测试（[包长证据](evidence/m2-sizing-evidence.md)） | 重排只验证单向 3×160 B、无损 CoreCLR loopback，未 AOT；深度溢出/超时/Reset 由单测覆盖但无端到端；包长模型未接 CLI/数据面，不发 PROBEREQ/PROBE、不解析 SIZES；自适应冗余/批量 I/O/缓冲池未实现；G1/G4/G5 未通过 |
| M2 E2 netem 基线（`0f97d7c`） | 普通 v2 UDP 1200 B/2000 pps/10 s ×3 轮交替：C# 丢包 73.20%、goodput 5.145 Mbit/s、CPU s/GB 1614.1；Go 18.72%、15.604 Mbit/s、250.2；1100 B 对照见 [基线报告](benchmarks/m2-netem-baseline/README.md) | 双向 5% 丢包/60 ms/100mbit 的 loopback netns；C# 额外丢包疑点（512 容量 DropOldest）未证因；双方 caps 不同（C# 0x0，上游协商 CapPQ 0x1）；单主机、1 物理核 SMT、3 轮、无曲线；E2 已清理；不是 G1/G4/G5 |
| M3 上游 streams 首片（`c47c1b5`） | `TsubasaSharp.UpstreamStreams` 22 测试；上游 relay streams + TCP echo 在 4096/131072/1048576 B 全字节一致（[证据说明](evidence/m3-upstream-interop-notes-zh.md)） | 无 streams FEC/REPAIR 生成与恢复；MEMBER/DATAGRAM/ACKFREQ/PING 仅解析；无 pacing/CC、固定 200 ms Tick；`FieldReport` tag 0x01 仅 harness 发；未接 CLI/SOCKS5/TUN；未测 server 角色/丢包/乱序/跨主机/长稳/AOT；G3 未通过 |
| M4 Look 首片（`af5e431`） | Look 库 117 测试 + LookTool；本地 UDP mock 2×1250→6 包 6158 B、3×账本余 1342 B、Q=0；公开站点单次短探测与离线回放（[证据](evidence/m4-look-first-flight/README.md)） | mock 为合成形状；公开探测各 1 次，不是稳定性/隐藏流量证明；无真实 pcap、完整 QUIC/TLS、合法 Finished/证书验证、后台 6 h 调度或 300 ms 重试；未接 CLI/relay/doctor；G6/G7/G11 未通过 |
| M4 Config/Padding（`7ba9109`） | `tsubasa-sharp.setup` schema v1 / china 样例与只读校验工具，94 测试（[规范](specs/m4-setup-padding-slice-zh.md)、[证据](evidence/m4-setup-spec-zh.md)） | 仅离线生成/校验；未接运行时/CLI；无真实密钥/DNS/HTTP3/look-site/端口检查；padding 仅长度预算规划，未做线格式/默认档位/KAT/G11 |

| v12 M2 收口（`e4373f3`） | 产品只保留有界 512 `Wait` queue 回压修复（`CliOutboundQueueTests` 3 项）；[消融诊断](benchmarks/m2-netem-baseline/diag-20261224/README.md)记录 TieredCompilation/4 MiB buffer 候选与最终否决；原始 1200 B/2000 pps 正式基线（C# 73.20% 丢包/5.145 Mbit/s，Go 18.72%/15.604 Mbit/s）保留 | 回压修复不修复 E2 丢包；最终回滚默认态未重跑 E2，**不能引用候选（如 36.82% 或 18.06%）作为已改善最终结果**；G1/G4/G5 未通过 |
| M5 Carrier 首片（`c507b8d`） | `TsubasaSharp.Carrier` 确定性自动选择纯函数；45 测试，含上游 oracle 23 场景/973 操作（[规范](specs/m5-auto-slice-zh.md)、[证据](evidence/m5-auto-slice/README.md)） | 仅决策表单测；未接 CLI/网络/指标，没有实测切换/回退，G8 未通过 |
| M5 FakeTcp 首片（`88cfd13`） | `TsubasaSharp.FakeTcp` 62 portable 测试、上游 KAT；E1 Linux x64 raw self-echo 8/8；C# client→上游 Go fake-TCP server→UDP echo **framed 4/4**（8/17/300/1150 B），修复 `IP_HDRINCL=2→3` 真实缺陷（[规范](specs/m5-faketcp-slice-zh.md)、[E1 证据](evidence/m5-faketcp-linux-raw/README.md)、[基准摘要](benchmarks/m5-faketcp/summary.md)） | 仅 Linux x64 raw、loopback 单流/单向；无重传/乱序重组/FIN/拥塞/接收性能；无 AOT、跨主机、多流、丢包、长稳；TLS look/synGate/诱饵/TCP look-site 未实现；G2/L4/G7/G8 未通过 |

上述切片、实现与单测都不改变 §3 的 G0 结论，也不代表完整 M2/M3/M4/M5；G0 仍未通过。
