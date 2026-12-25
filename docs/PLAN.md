# Tsubasa-Sharp 详细计划书

- 状态：v0.4 实施前计划（2026-12-23）保留为设计基线；2026-12-24 已按负责人指示完成 M0 收尾并推进 M1–M5 切片，v20 已落地品牌资源、Actions 路径过滤与 M6 本地控制面首片；2026-12-25 已完成 M6/M7 切片集成与多轮产品化推进（最终进度见 §0.1 顶部记录与 [当日全计划推进证据](dev/evidence/plan-progress-2026-12-25-zh.md)；性能目标未降低）。**截至 2026-12-25 晚间（HEAD `ae7c4c0`），G0–G14 仍无完整通过项；但 M7 已新增一次 Linux 特权 TUN 实机闭环与代理 UDP 证据，当前是带部分产品前端和可演示数据面的切片集合。签名 Release 工作流 run `51813733907` 在 `ae7c4c0` 全 job 成功并产出工作流 artifact（Android 使用临时演示签名；未创建 GitHub Release，未做真实安装验收）。基线差距见 [全计划差距审计](dev/evidence/plan-gap-audit-zh.md)，最新实机结果见 [特权 Linux TUN 证据](dev/evidence/live-tun-relay-2026-12-25-zh.md)。** 历史状态：v19 最终代码 `eef41c1`：原生 AEAD 由 AWS-LC 取代已移除的 Intel IPsec MB，基础 UDP 路径加入零分配 fast path，自动包长实验已全部回滚；FakeTcp 83 项、全量 **638** 项本地 Release 通过（构建 0 警告/0 错误），v19 全量 CI run `51678599292`（`eef41c1`）success；CLI NativeAOT 冒烟 run `51671182857`（`b0995b3`）与 AWS-LC 运行时矩阵 run `51664077736`（`e45d355`）成功。当时（v19 记录写作时）最近已确认的全量 CI 是 v14 历史 run `51646942315`（`3cb0cd3`，617 项）。最新数据与未通过门槛见 §0.1、[原生 AEAD 矩阵 ADR](dev/adr/native-aead-matrix.md)、[M0 报告](dev/m0-report.md)、[M5 加固摘要](dev/benchmarks/m5-faketcp/hardening.md)。下文未改写的目标仍是目标，不是实测结果；G0/G1/G2/G3/G4/G5/G6/G7/G8/G11 等门槛未降低、未全部通过。
- 项目目录：<repo>
- 命名：产品与项目名 Tsubasa-Sharp；C# 命名空间 TsubasaSharp；命令行 tsubasa-sharp；分享链接前缀 tsubasa-sharp://
- 参考基线：AFK-in-RL/tsubasa @ 808c8d6（release v310.34，线协议 v2）；yamabiko @ ea74a17
- 技术基线：C# 15 / .NET 11（GA）/ Avalonia UI 12（客户端界面）；服务端优先 NativeAOT，客户端不强制 NativeAOT；AGPL-3.0-only；非商业
- 版权：Copyright (C) 2026 Aloento。项目原创部分版权归 Aloento；上游 tsubasa 的名称与版权归其作者
- 语言约定：本文件及全部内部开发文档用中文；面向用户的界面与文档中英双语
- 事实口径：标注“上游实测”的数字来自上游文档；其余是本项目目标，未实现前不当成结果

### 0.1 实施进度（2026-12-25 更新；v10–v14、v12 等旧记录保留为历史）

> 本节为 v0.4 计划之后的实际进度补充；原 §5.7、§9、§10.3 的目标门槛不改。详细证据与复现命令见 [M0 收尾报告](dev/m0-report.md)、[M2 报告](dev/m2-report.md)、[M3 报告](dev/m3-report.md)、[M4 报告](dev/m4-report.md)、[M5 报告](dev/m5-report.md)、[基准方法](dev/benchmarks/methodology.md)、[原生 AEAD 矩阵 ADR](dev/adr/native-aead-matrix.md)、[M2 重排证据](dev/evidence/m2-reorder-evidence.md)、[M2 netem 基线](dev/benchmarks/m2-netem-baseline/README.md)、[M3 上游 streams 证据](dev/evidence/m3-upstream-interop-notes-zh.md)、[Look 首片证据](dev/evidence/m4-look-first-flight/README.md)、[Issue #36 首飞 ADR](dev/adr/quic-look-first-flight.md)、[M5 加固证据](dev/evidence/m5-faketcp-hardening/README.md)。
- **2026-12-25 晚间推进（HEAD `ae7c4c0`；M7 实机闭环、代理 UDP、加密 DNS/规则包与发布基础件，部分完成）**：本地 Release **26 个测试项目 3124 passed / 4 skipped / 0 failed**（`5f1f659` 实测，0 警告/0 错误；`07f1c52` 的 CI 修复见本节末尾）。**真实 Linux TUN 实跑**：Ubuntu 24.04.5 特权网络命名空间 + `/dev/net/tun`，TUN 前目标 TCP 超时（curl 28），启动后半默认路由与 `/etc/resolv.conf` 接管，字面 IPv4 HTTP marker、`example.org`/`example.net`（fake-IP → relay，HTTP 200）、`example.com`（DOMAIN-SUFFIX REJECT，curl DNS exit 6）与认证代理 UDP echo 全部通过；75 秒正常退出 0，网卡/journal/DNS 恢复。见 [实机证据](dev/evidence/live-tun-relay-2026-12-25-zh.md)。**自 `b9db154` 新增**：`7276bdb` 代理 UDP 协议/relay/TUN 适配器；`06390fb` DoH/DoT 传输库、主流来源规则数据包与 GeoSite/RuleSet 领域策略桥；`73fb771` Update 签名 feed/下载暂存库（未接 UI/安装器）；`f8b3358` 多平台签名 Release 工作流与 Windows/macOS 安装脚本；`52b3211` Linux/Windows 受保护直连 socket 与 Linux resolv.conf 后端；`34ae414` Happy Eyeballs；`5f1f659` NativeAOT 冒烟标记；`07f1c52` Windows UDP 握手测试容错与规则数据强制 LF。**仍未通过 G0–G14**：G12 尚缺抓包泄漏/崩溃恢复/长稳与 Windows/macOS/Android 实跑；G13 无性能实测；UI 仍未接 TUN 捕获，Android 无生产引擎工厂；完整非域名规则/DoH/DoT 产品接线、真实 Linux/systemd 升级回滚、多平台发布工件与安装验收、G14 无障碍/真机验收待完成。后续 `634ed13`/`ae7c4c0` 修复 Android 签名证书收集（build-tools 37 标签与二进制 DER），Release run `51813733907` 在 `ae7c4c0` 全 job 成功并产出 `tsubasa-sharp-release-0.1.0-preview.1` 工作流 artifact（演示签名，未发布 GitHub Release）；`ae7c4c0` CI run `51813734612` success。详见证据 §0.2。
- **2026-12-25 当日收尾推进（HEAD `b9db154`；部分完成，仍无完整 G 门通过）**：本地 Release 构建 0 警告/0 错误，25 个测试项目 **2951 passed / 4 skipped（均为显式 opt-in live/E2E）/ 0 failed**；四个 skip 是 3 个 Windows 实机系统代理测试与 1 个真实 CLI E2E（显式启用后分别 2+1 与 1 passed）。本轮新增 `Routing`/`TcpStack`/`Tun.Runtime`/`TunnelHost`/`Rollout`/`Qr`/混合 HTTP+SOCKS5 监听等库级产品件与 CLI `version`/`doctor`/`status`/`setup`/`serve`/`share`/`qr`/`tun`/`upgrade`/`rollback`/`rollout`：`tun` 走真实 TunnelHost 与 fail-closed 规则守卫，但真实特权 TUN 未实跑；`upgrade` 为签名 manifest 的排空/备份/原子切换/健康/自动回滚编排，Linux 打包脚本已适配 rollout 布局，但真实 Linux/systemd 未实跑、本机无 MSVC NativeAOT 发布；系统代理混合监听完成 opt-in 真实 WinINet HTTP→CLI 引擎+relay→本地目标端到端，Windows 仅声明 HTTP/HTTPS 角色（WinINet 不支持 SOCKS5），非浏览器/HTTPS 全面验收。客户端有 lifecycle/健康/代理恢复、Android VpnService 主机接缝（无生产引擎工厂、无新 APK/真机）；中英 15+15 页镜像用户文档已同步。证据与逐门缺口见 [全计划推进证据](dev/evidence/plan-progress-2026-12-25-zh.md)。**G0–G14 仍全部未通过**；下一步优先真实 TUN/系统服务实测、代理 UDP、完整规则/DoH/DoT、Android 引擎、签名安装包与 Linux/systemd 验收，不降任何门槛。
- **2026-12-25 M6/M7 切片集成与基线审计（HEAD `315c431`）**：`Client.Net`、`Dns`、`Rules`、`SystemProxy`、`Presentation` 与 Avalonia 五页壳已集成，默认 Light/zh-Hans，密码仅在内存掩码输入；本地 Release 全量 16 个测试项目 **1906 passed / 1 skipped / 0 failed**，构建 0 警告/0 错误，隐私扫描 0 发现。代码提交 `b2bf46a` 的 CI、M0 Desktop、M0 Android（APK+模拟器冒烟）与 M1 CLI NativeAOT 四个工作流均 success（首次推送暴露的 Android `Application` 二义与 CLI NativeAOT JSON 问题已由 `6134b6c`、`72b2468` 修复）。这些仍是库/壳切片：无真实 TUN/用户态 TCP 栈/Helper，无系统代理真实流量验证，无 DoH/DoT 联网测试，Android 无 VpnService；**G0–G14 无一完整通过，M6/M7 仍部分完成**。完整差距见 [2026-12-25 基线差距审计](dev/evidence/plan-gap-audit-zh.md) 与 [M6/M7 切片证据](dev/evidence/m6-m7-slices-zh.md)。

- **v20 进展（2026-12-25；仍为部分完成，不宣称 G0/G1/G14 通过）**：提供原图按字节保存 `assets/branding/Tsubasa-Sharp.jpeg`，派生桌面 ICO/PNG 和 Android 图标，窗口/侧栏/README/Settings 已接入；`8e08eed` CI `51683174140`、Desktop `51683174238`、Android `51683174142` success（首次 `1ede9d9` 的真实 `app.ico` 打包失败已修复）。Actions 收窄为相关源码/测试/构建配置/native/实际脚本/工作流触发，纯文档 `2273d65` 实测零新运行，代码提交实测仅触发相关工作流；两个 native 构建保持手动。新增 `TsubasaSharp.Client.Core` 119 项测试：版本化档案、原子持久化、连接控制快照/错误脱敏与导航；Avalonia 设置页读写本地档案，默认候选 `china-lossy-v1` 为 v19 CN–NL 胜出的 `gen16/repairs8/noHARQ/noReorder/noObfs`，**仅候选，不是六链路最优证明，CLI/引擎尚未使用此默认，性能/G1 未提升**。全量 Release **757 passed**，0 警告/错误；集成后 Desktop `51684674111`、Android `51684674061`、最终 CI `51684841890`（Windows+Ubuntu）实测 success；详见 [v20 证据](dev/evidence/v20-progress-zh.md)、[logo 来源](dev/branding-zh.md)。M0–M5 其余未完成项仍保持未通过状态，M6 仅首片（无真实引擎/系统代理/双语页面/系统代理模式 G14 验收）。
- **v19 最终状态（HEAD `eef41c1`；638 项 Release 测试在产品代码相同的提交上验证）**：Release 全解构建 0 警告/0 错误，本地 **638 passed**（Crypto 51 + Protocol 132 + Socks5 44 + Streams 26 + Obfs 24 + Config 94 + Look 117 + UpstreamStreams 22 + Carrier 45 + FakeTcp 83）。v19 全量 CI run `51678599292`（`eef41c1`）success；当时（v19 记录写作时）最近已确认的全量 CI 是 v14 历史 run `51646942315`（`3cb0cd3`，617 项 success，[记录](dev/evidence/v13-ci-root-3cb0cd3.json)）。最新 CLI NativeAOT run `51671182857`（`b0995b3`，Windows/Linux x64 success，[摘要](dev/evidence/aot-m3m4-b0995b3/summary.md)）仍只做 `--help`、1024 B 基线、FEC 5120 B 与 TSMS/1 + obfs 的短时无损 loopback，不是上游 streams、HARQ 丢包、性能或产品服务/TUN 集成验证。**G0 仍未全部通过；G1/G3/G4/G5、G2/G6/G7/G8/G11 均未通过。**
- **v19 原生 AEAD（`7d87540`，取代 Intel IPsec MB）**：AWS-LC v5.19.0 成为首选 AES-256-GCM 原生后端，所有 Intel IPsec MB 代码、测试、脚本、DLL 与许可证已移除；缺库、不支持或禁用时回退 BCL。原生构建 run `51656560628`（`a3b3f39`）产出 linux-x64/linux-arm64/osx-arm64/android-arm64/android-x64 库；win-x64 本地 MinGW 产出。运行时矩阵 run `51664077736`（`e45d355`）五 job 全 success：linux-x64、linux-arm64、macos-arm64、windows-x64 Crypto 51/51 且 `REQUIRE_NATIVE=1`、`EXPECT=awslc`；windows-arm64 无原生库，51/51 按预期为 `bcl`。Android 库仅编译未打包加载，iOS 未测且系统 CryptoKit/CommonCrypto 未接入；**仅是库级验证，不是 CLI/服务 NativeAOT、Android APK 或 iOS App 验收**。详见 [原生 AEAD 矩阵 ADR](dev/adr/native-aead-matrix.md)、[运行时证据](dev/evidence/awslc-runtime-51664077736/run.json)。v19 未重跑 hotloop 性能，M0 的 114.31% 与 AOT 0.9711× 等 Intel IPsec MB 数字保留为历史；不据此声称 AWS-LC 性能。
- **v19 基础零分配 UDP fast path（`2fbbc03`）**：`CliFastPathTests` 新增 8 项（Protocol 124→132），覆盖 fast/generic 线字节一致、接收 fast path 与回退队列。仅基础 UDP 路径启用（我方 client 要求无 obfs/HARQ/reorder 且 FEC 修复为 0；server 要求无 HARQ/reorder），发送还要求 sender ready 且出站队列空，失败回退；不是所有模式、FEC/HARQ/streams 或真实数据面的 G5 稳态零分配验收，G5 仍未通过。
- **v19 自动包长实验否决（`436c626`，已由 `bc4b0f6` 完整回滚）**：不保留运行时自动包长切换，记录见 [优化记录 0005](dev/optimize/0005-rejected-auto-sizing.md)。204 次探测、17 尺寸×12、2500 ms、阈值 ≥11/12；CN–E1 1100 B 被拆成 960+222 B，goodput 0.5735 vs 上游 3.1064 Mbit/s；CN–HK 仍高丢包 50.38%。结论为有害/无收益，保持固定配置，**不降低任何门槛**。
- **v19 未完成与下一步**：UDP 批量路径的 pps 仍未明显超过逐包 syscall（G0 失败，继续非 SMT 物理核、真实 NIC/GSO/Ring、Windows RIO 实验）；产品服务/TUN 集成 NativeAOT 与跨平台验证仍缺；Android 仅外壳、原生 AEAD 库未集成；M2 自适应冗余、完整包长发现、数据面批量 I/O/缓冲池未完成；M3 上游 streams 仍缺 REPAIR/FEC、pacing/CC、FieldReport 产品接线；M4 Look/Config/Padding 未接运行时；M5 ReliableTcpEndpoint 未接生产 FakeTcpConnection/CLI。正式三轮复测报告已归档 [v19 公网链路报告](dev/benchmarks/public-links-v19-zh.md)：goodput 3/6 条中位不低于上游，E1–E2、CN–HK、CN–E1 仍低；G1/G4 未通过，详见报告。
- **v13 公共链路实测（v13 历史，G2 未通过）**：按授权经公网地址（非 CF Mesh）对 NL–E1、CN–HK（公网路径经绕行）、E1–E2、CN–E1、CN–NL、NL–HK 六条链路先做 12 方向 traceroute，再以同一脚本/进程顺序交替做 3 轮普通 v2 UDP echo 基准（Sharp Linux NativeAOT @ `88cfd13` vs 上游 main `d6cf4c0` Go 1.27.3；ping 64 B×25，bulk 1100 B、500 pps、6 s、warmup 1.5 s）。正式中位：Sharp goodput ≥ 上游 **4/6**（NL–E1 4.4000/4.4000=100.00%；CN–HK 3.0375/3.0155=100.73%；E1–E2 4.3193/4.3105=100.20%；CN–E1 3.0565/3.0389=100.58%），**CN–NL 3.0301/3.0712=98.66% 与 NL–HK 4.3956/4.3985=99.93% 低于上游**；延迟/CPU 并非全面更优（Sharp 客户端 CPU 六条均更高）。配置不同：Sharp CLI 公告 `caps=0x0`，未改上游公告并协商 PQ。探索性 pilot（旧计分母/非交替，仅参考）与 E1–E2 单轮饱和显示 enhanced 在饱和时明显更慢（11.43 vs 16.98 Mbit/s、丢包 20.16% vs 0%），未据此选型。原始行、聚合、截断的 traceroute 摘要（无主机地址/凭据）、脚本见 [公网链路报告](dev/benchmarks/public-links-v13/README.md)、[路由摘要](dev/benchmarks/public-links-v13/routes-zh.md)；报告只保留汇总/去标识数据，原始 SSH 日志不发布。**G2 强制不低于未通过；G1/G4/G5 未测/未通过。** 测试用临时防火墙规则、远端 `/tmp/tsubasa-*` 与进程全部清理并独立复查，见 [清理记录](dev/evidence/v13-public-cleanup-zh.md)。
- **v13 隐私清理与历史重写**：清除被跟踪的原始基准/互通日志、重复与空文件 2,024 个，脱敏路径/主机地址/固定测试口令，增加 `scripts/ci/check-privacy.py`；详见 [隐私清理报告](dev/privacy-cleanup-zh.md)。经用户明确确认，当前干净树随单一新根提交发布，旧历史仅本地私有 bundle 备份（不在仓库）、旧 Actions 运行记录随后删除；文档中的旧 SHA 均为历史标识，不再可从远端解析。
- **v13 干净根提交 CI（历史）**：`3cb0cd3` 的 GitHub Actions CI run `51646942315` 在 Windows 与 Ubuntu 成功（含 Linux 隐私回归扫描；[CI 记录](dev/evidence/v13-ci-root-3cb0cd3.json)）。
- **v14 M5 FakeTcp 可靠性加固（历史，未接生产）**：新增独立可选 `ReliableTcpEndpoint`/`ReliableTcpOptions`（有界发送/接收/交付/发件队列、逐段 RTO 指数退避、累计 ACK、有界乱序重组去重、SYN 重试、双向 FIN 优雅关闭、RST），旧 `Endpoint`/KAT/raw API 未改，无新 NuGet。新增 21 项测试，FakeTcp **83** 项、全量本地 Release **617 passed**、构建 0 警告/错误；16 流并发丢包仿真全完成。E1 Linux x64 真实 raw socket loopback：4 并发流×8 datagram=32 个/17,099 B，harness 注入 12 个 SYN-ACK/第三握手 ACK/首数据丢失，全部精确回显并干净关闭（客户端重传 8、服务端重复乱序受控），RTO 100→400 ms；未用内核 netem，运行后规则/临时目录/进程恢复。详见 [加固规范](dev/specs/m5-faketcp-hardening-zh.md)、[加固摘要](dev/benchmarks/m5-faketcp/hardening.md)、[证据](dev/evidence/m5-faketcp-hardening/README.md)。**限制：未接入 `FakeTcpConnection`/CLI/上游互通/FEC/拥塞控制/吞吐/长稳/AOT；G2/L4/G7/G8 仍未通过。**
- **v14 未完成事项（历史，仍不宣称通过）**：M0 G0 仍因 UDP 批量 pps 未明显提升、产品服务/TUN 集成 AOT 等缺口未全过；M2 自适应冗余与数据面批量 I/O/缓冲池未做，G1/G4/G5 未过；M3 上游 streams 仍缺 REPAIR/FEC、pacing/CC、FieldReport 产品接线与上游 server 角色，G3 未过；M4 Look/Config/Padding 仍未接产品且缺真实 pcap/完整 QUIC/线格式，G6/G7/G11 未过；M5 的 TLS look/synGate/诱饵/TCP look-site、Carrier 运行时与性能未做；E1↔E2 仅做普通 v2 互通功能/链路测试，未做早期设想的 E1↔E2 互联吞吐矩阵扩展。

- **v12 总览（历史，代码至 `88cfd13`）**：Release 全解构建 0 警告 / 0 错误，本地全量 **596 passed**（Crypto 38 + Protocol 124 + Socks5 44 + Streams 26 + Obfs 24 + Config 94 + Look 117 + UpstreamStreams 22 + Carrier 45 + FakeTcp 62）；CI run `51631027395`（`88cfd13`）在 Windows+Ubuntu success；CLI NativeAOT 冒烟 run `51631027362`（`88cfd13`）在 Windows/Linux x64 success。见 v12 最终测试日志、构建日志、[CI 记录](dev/evidence/v12-ci-51631027395.json)、[AOT 记录](dev/evidence/v12-ci-51631027362-aot.json)。**G0 仍未全部通过；M5 是首片，不是 G2/L4/G7/G8 通过；M2 仍未完成。**
- **M2 收口（`e4373f3`）**：产品仅保留 queue backpressure 修复：`ClientRuntime` 由 `DropOldest` 改为有界 512 的 `Wait` 模式，接收循环等待 `EnqueueAsync` 并支持取消，新增 `CliOutboundQueueTests` 3 项（Protocol 124）。这修复了静默淘汰真实缺陷，但不修复 E2 基线丢包。4 MiB socket buffer 与 `TieredCompilation=false` 的消融候选因无重复收益且增加延迟被否决并回滚；**回滚后的默认状态未在 E2 重跑，不能引用候选数字作为已改善最终结果**。历史正式基线仍为 1200 B/2000 pps/10 s ×3：C# 丢包 73.20%、goodput 5.145 Mbit/s、CPU s/GB 1614.1，Go 18.72%、15.604 Mbit/s、250.2；诊断显示 1200 B 回显=4 分片/每侧 8000 wire frames/s，受单物理核（2 SMT）CPU 饱和/调度限制，1100 B=2 帧/回显的对照亦一致。证据：[消融报告](dev/benchmarks/m2-netem-baseline/diag-20261224/README.md)、[M2 报告](dev/m2-report.md) §3.10。**G1/G4/G5 仍未通过。**
- **M5 Carrier 首片（`c507b8d`）**：`TsubasaSharp.Carrier` 纯确定性自动载体选择决策函数（匹配上游 `relay/autowire.go`），45 项 Release 测试通过，含上游 oracle 23 场景/973 操作与重生成核对。**仅决策表测试，未接 CLI/网络/指标，没有实测切换或回退，不构成 G8 通过**；见 [规范](dev/specs/m5-auto-slice-zh.md)、[证据](dev/evidence/m5-auto-slice/README.md)。
- **M5 FakeTcp 基础首片（历史，`88cfd13`）**：新增 `TsubasaSharp.FakeTcp`（18 个 C# 文件，无新 NuGet，AOT/trim 分析器）：IPv4/TCP 包 codec/校验和、SYN/SYN-ACK/ACK/PSH|ACK/RST 端点状态机（窗口字/选项、无重传）、Linux x64 raw socket+BPF、Listener/Dial/Connection、PeerTable、仅自有规则清理的 `RstDropRule`。62 项 portable 测试通过（PacketCodec 13、Endpoint 27、Kat 7、LinuxSupport 15），KAT 对照上游 `808c8d6`。E1 真实 raw self-echo **8/8** 载荷（1–65495 B）逐字节一致；对照上游 Go CLI 经 framed harness **4/4**（8/17/300/1150 B）精确回显、`handshake-ok attempts=1`、`HARNESS_EXIT=0`，退出清理独有规则/目录/进程。E1 运行发现并修复真实缺陷 `Libc.IP_HDRINCL` 错写为 2（Windows 值，在 Linux 是 IP_TTL），正确值为 3，并加 ABI 回归测试；早先“握手成功不回显”是 harness 直接发送应用字节、未封 tunnel DATA 帧，修复只在 harness，非产品缺陷。范围：Linux x64 raw、loopback 单流、C# client→上游 fake-TCP server→UDP echo 单向，无丢包/重传/FEC/HARQ/streams/性能/长稳/多流/跨主机；**G2/L4/G7/G8 未通过**。fake-TCP 的 TLS look、`synGate`、诱饵栈和 TCP look-site（M5 计划 A–F）仍未实现。证据：[FakeTcp 规范](dev/specs/m5-faketcp-slice-zh.md)、[E1 证据](dev/evidence/m5-faketcp-linux-raw/README.md)、[基准摘要](dev/benchmarks/m5-faketcp/summary.md)、[ADR](dev/adr/faketcp-look.md)、[M5 报告](dev/m5-report.md)。
- **v12 下一步（历史）**：① 在非 SMT 物理核或真实 NIC/GSO/Ring/Windows RIO 上继续 UDP 批量实验；回滚后默认态需重新取得正式 E2 基线后，才能评估任何后续改善；不降低 G0 门槛。② M2：把重排/包长发现接入数据面，补自适应冗余、批量 I/O/缓冲池、AOT 与 G1/G4/G5 测量。③ M3/M4：维持既有首片边界，补 streams REPAIR/FEC/CC/FieldReport、Look/Config 产品接线、完整握手/pcap/padding 与 G3/G6/G7/G11 验收。④ M5：为 FakeTcp 补重传/乱序/FIN/强健清理/多流/跨主机与性能，再推进 Carrier 运行时接线与 A-F look/诱饵组件。⑤ 产品服务/TUN AOT、Android 真机/正式签名/数据面 smoke、桌面启动耗时等 G0 缺口保持未完成。
- **v10 总览（历史，代码至 `c47c1b5`）**：Release 全解构建 **0 警告 / 0 错误**；全量 **486 passed**（**38 Crypto + 121 Protocol + 44 Socks5 + 26 Streams + 24 Obfs + 94 Config + 117 Look + 22 UpstreamStreams**）；CI run `51616294806`（`c47c1b5`）在 Windows + Ubuntu 均 success。**M0 交付物已完成，但 G0 未全部通过；M1 首个切片已交付；M2/M3/M4 仍是不完整切片，G1/G3/G4/G5 与 G6/G7/G11 未通过。** 单测、切片功能验证与合成都不能替代门禁。
- **M0 已具备的证据**：CoreCLR 合成热循环 C# **5.459 GB/s** vs Go **4.776 GB/s** = **114.31%**（固定 CPU 3、3 轮交替、digest `4c5946ad20ec737b`）；NativeAOT benchmark app CI `51473110256`（`IlcInstructionSet=native`，5.441 vs 5.602 GB/s，**0.9711×**，均走 `gfni512` + Intel IPsec MB）；稳态托管分配 0（5 trial × 2000 代）；10 分钟合成 soak 内存有界（`final/soak.json`、M1 代码态 `final/soak-native.json`）；E2 Linux x64 真实 TUN → VpnHood 9.1.908 → Stream 回显 4/4；桌面三 RID（win-x64/linux-x64/osx-arm64）CoreCLR 发布 + 8 s 存活冒烟 CI `51472938264`。读取口径见 [M0 报告](dev/m0-report.md) §4–§5。
- **G0 本轮补齐**：① Android 外壳已构建并运行：CI `51611425589`（`160c06c`）产出 debug-signed Release `net11.0-android37.0` APK **28,601,668 B**（SHA-256 `2e8b30a8de83257012dbb9a4768a25958675e2e5288848804373a5cf5e291f37`），在 API 36 Android 16 x86_64 KVM 模拟器冷启动 **TotalTime 7914 ms**，8 s 后进程存活、前台 resumed，真实仪表盘截图见 [Android 证据](dev/evidence/android-shell-160c06c/summary.md)。仅 CI 模拟器调试签名启动证据，不是真机/正式 AAB/交互/性能验证。② 独立 CLI 的 NativeAOT 冒烟已覆盖 M3/M4 子命令：CI `51607268171`（`28ef5f1`）在 Windows/Linux x64 对 TSMS/1 本地 `relay`+`socks5` 及 `--obfs --obfs-prefix tls` 各做 4 档（1 B–128 KiB）无损 loopback 回显，两平台均 2/2 stages、8/8 checks、395,266 B、`allStopped=true`，见 [AOT 冒烟证据](dev/evidence/aot-m3m4-28ef5f1/summary.md)。该 smoke 不覆盖上游 streams、丢包/HARQ、性能或产品服务/TUN。
- **G0 仍未通过**：UDP 批量 I/O 的 pps **没有明显高于逐包 syscall**。E1 两 vCPU 是同一物理核的 SMT 兄弟；新诊断中 roundtrip 合并配对中位 **0.961–1.038×**，stream block batching 仅温和提升（合并配对中位约 **1.017–1.134×**，个别配对 0.92–1.42×）；syscalls/消息可降到 2.0→2/B，但 `MSG_WAITFORONE` 使 stream 实际仅约 0.58–0.80，绝对批量吞吐 22,927–27,756 pps 仍不到 roundtrip 逐包方式的约一半；~10% 提升主要来自活跃上下文切换减少。测的是 SMT loopback，不是 NIC 结论；[诊断证据](dev/evidence/udp-io-batch-pps-diagnosis.md)只支持“syscall 降幅成立、pps 门槛未达成”。后续需非 SMT 物理核、真实 NIC/GSO、Ring、Windows RIO 实验，**不降低门槛**。产品服务/TUN 集成的 NativeAOT 与跨平台验证仍未完成。因此 **G0 不能宣布通过**。
- **M1 首个切片（`909ec68`）**：Protocol 库 + 测试 CLI（client/server）实现普通 v2 UDP 基线（Argon2id PSK、X25519、能力协商、FRAG、重放窗口、KAT、错误/畸形输入、1200 条确定性模糊输入）；Windows IPv4 loopback 与上游 Go 双向 L1 互通 6 个尺寸（1–9000 B）全部 PASS；4 场景/41 条负向断言通过。详见 [M0 报告](dev/m0-report.md) §9、[M1 证据](dev/evidence/m1-protocol-core.md)。该切片不含 PQ/streams/FEC/carry/paths。
- **M2 外层 FEC/HARQ（已交付部分）**：`df7965d` 等实现外层 baseline FEC；`00c1f0d`、`5c67d47` 补 HARQ/NACK 闭环，CLI `--harq` opt-in 且需 `--fec`。上游 FEC 互通 2×6 尺寸通过；单丢包 4 场景/23 检查、HARQ 精确双丢包 4 场景/27 检查 PASS，保留 64 代/4 MiB/800 ms，`capabilities=0`。[M2 报告](dev/m2-report.md)、[HARQ 证据](dev/evidence/m2-harq-evidence.md)。
- **M2 重排与包长模型（本轮，`e9d6c11`）**：CLI 增加默认关闭的 `--reorder[=DEPTH|Nms]`/`--reorder-depth/--reorder-hold/--reorder-late`；按内层 datagram seq 重排。本地故障代理 5 场景/30 检查 PASS：两种我方路径及上游 client→我方 server 将 `[1,2,0]` 恢复为 `[0,1,2]`，关闭时保留 `[1,2,0]`；仅 3 个单向 160 B 报文、无损、CoreCLR loopback，未 AOT，不覆盖深度溢出/超时/Reset 端到端。`PacketSizing`、`SizeProbeCodec`（SIZES `0x11`）、`SizeDiscovery` 仅库与模型（27 项测试）：未接 CLI/数据面，不发 PROBEREQ/PROBE、不解析 SIZES，不是完整上游包长发现/PMTU。自适应冗余、数据面批量 I/O 与缓冲池仍未实现；**G1/G4/G5 未通过**。详见 [重排证据](dev/evidence/m2-reorder-evidence.md)、[包长证据](dev/evidence/m2-sizing-evidence.md)。
- **M2 E2 netem 受控基线（`0f97d7c`）**：[基线报告](dev/benchmarks/m2-netem-baseline/README.md) 在 E2 双 netns+veth、双向 `delay 60ms loss 5% rate 100mbit limit 1000` 上做普通 v2 UDP echo（1200 B、2000 pps、10 s、3 轮交替）：C# 丢包中位 **73.20%**、goodput **5.145 Mbit/s**、CPU s/GB **1614.1**；Go 为 **18.72%**、**15.604 Mbit/s**、**250.2**。1100 B 单帧对照 C# 丢包 55.33% / goodput 7.863 Mbit/s，Go 9.88% / 15.863 Mbit/s。理论 4 分片回显损耗约 18.55%、单帧约 9.75%；C# 多出的丢包仅定位到 512 容量 `DropOldest` 通道疑点（未做 A/B，未证因），且双方能力配置不同（我方 `caps=0x0`，未改上游客户端/服务端协商 `CapPQ=0x1`）。这是普通 UDP 受控基线，不是 TUN/streams，不代表 G1/G4/G5 或 M3 通过；E2 已清理。
- **M3 本地 SOCKS5/TSMS（已交付部分）**：`Socks5` RFC 1928 无认证 CONNECT（44 测试）与自研临时 `Streams` TSMS/1（26 测试），CLI `socks5`/`relay` 经现有 v2 UDP Session；本地回环 12/12 PASS（1 B–1 MiB、域名、半关闭、8 并发、拒绝与 RST 后恢复；17 连接、双向各 2,325,505 B 只是计数，不是吞吐）。**不是上游 streams，G3 未通过**。[M3 报告](dev/m3-report.md)。
- **M3 上游 streams 首片（本轮，`c47c1b5`）**：新增 `src/TsubasaSharp.UpstreamStreams`（uvarint、STREAM/tunnel 帧与控制帧 codec、最小 StreamConnection/StreamChannel ARQ/流控），22 项测试 = 10 Go-oracle 字节 KAT + 12 状态机。临时 Go 上游 relay streams 与 TCP echo 互通：**4096 / 131072 / 1048576 B 全字节一致**（15/21/54 ms 只是单次功能耗时，不是基准）。上游路径估计依赖隧道 `FieldReport` tag `0x01`（37 B 大端路径报告），目前仅测试 harness 的 `LinkReports` 发送，**不在产品库/CLI**；缺它时 upstream 收 TALLY 但 DeliveredBytes=0、在 ~32 包/CWND 处停滞。仍无 streams FEC/REPAIR 生成与恢复、MEMBER/DATAGRAM/ACKFREQ/PING 仅解析、无 pacing/CC、固定 200 ms Tick、逐包 TALLY，只做单流最小闭环；未接 CLI/SOCKS5/TUN，未测 server 角色、丢包/乱序/跨主机/长稳/AOT。详见 [M3 上游证据说明](dev/evidence/m3-upstream-interop-notes-zh.md)、[上游 streams 规范](dev/specs/m3-upstream-streams-slice-zh.md)。**G3 仍未通过。**
- **M4 上游兼容 obfs（已交付部分）**：`Obfs` 与 24 测试（28 固定上游 KAT + 密钥派生 + live vectors），四个 CLI 命令均支持 `--obfs`/`--obfs-prefix none|random|tls`；与上游跨 prefix 互通 34/34，obfs(TLS) + SOCKS5 代理 12/12，AOT smoke 覆盖 `--obfs --obfs-prefix tls`（见上）。只是预加密混淆层，无 padding/QUIC look；[M4 报告](dev/m4-report.md)。
- **M4 Look 首片（本轮，`af5e431`）**：`TsubasaSharp.Look` 117 项测试与独立 `LookTool`。真实 UDP 回环 mock：客户端 2×1250 B（2500 B）→服务端 6 包 6158 B，3× 账本预算 7500 B、余 1342 B、Q=0；ServerHello 1178 B（suite `0x1301`、group `0x11ec`、keyShare 1120 B）。两次公开站点单次短探测（非稳定性证明）：Cloudflare 6 包/6548 B；Google 7 包/7540 B；离线形状回放 `--client-bytes 2500` 时 Cloudflare 完整 6548 B，Google 受预算截为前 6 包 6290 B（余 1210 B，第 7 包未发）。过程中修正 hybrid server keyShare 长度（1120）与 ClientHello `legacy_session_id` 空（Google 对非空报 `UNEXPECTED_COMPATIBILITY_MODE`）。**未接 CLI/relay/doctor，不是完整 QUIC/TLS 状态机/合法 Finished/证书验证，无真实 pcap/relay 集成、无后台 6 h 调度或 300 ms 重试定时器，Chrome-like 非精确指纹；G6/G7/G11 未通过**，Issue #36 ADR 仍是上游核对与设计。详见 [Look 首片证据](dev/evidence/m4-look-first-flight/README.md)。
- **M4 配置/填充规划（本轮，`7ba9109`）**：`TsubasaSharp.Config` 与工具实现 `tsubasa-sharp.setup` schema v1 / `china` 配置样例（[样例](../src/TsubasaSharp.Config/samples/china-default.json)，94 测试）；`sample`/`validate` 离线校验可复现（拒绝遥测、SNI 不匹配、流窗口越界等）。**未接入运行时/CLI，未读取密钥/DNS/HTTP3/look-site，未做线格式、KAT、上游兼容或 G11 开销测量**；`PaddingPolicy`/`PaddingSession` 仅为独立长度预算规划，没有默认档位或数据面接线。详见 [配置/填充规范](dev/specs/m4-setup-padding-slice-zh.md)、[实测证据](dev/evidence/m4-setup-spec-zh.md)。
- **v10 下一步（历史）**：① M0：继续降低 UDP 批量路径开销并把 syscall 降幅转化为可重复 pps 提升（非 SMT 物理核、NIC/GSO、Ring、Windows RIO，不降门槛）；补产品服务/TUN 集成 AOT、Windows/macOS/Android 真实 TUN，并补桌面/Android CI 启动耗时与数据面 smoke 等 UI 门禁缺项。② M2：把重排/包长发现接入数据面并做丢包/乱序/超时/Reset 验证，补自适应冗余、数据面批量 I/O/缓冲池与 G1/G4/G5 测量。③ M3：在上游 streams 首片上补 REPAIR/FEC、pacing/CC、逐流统计与 `FieldReport`，接入 CLI/SOCKS5 并做双向/弱网互操作验证。④ M4：把 Look/Config 接入真实运行时，补完整 QUIC 状态机/缩放/重试/padding 线格式/KAT 与抓包，再评审 G6/G7/G11。可选的 E1↔E2 互联速度测试仍未执行。
## 0. 一页结论

**要做什么。** 以 tsubasa 的协议语义、安全模型和两条高速数据面为蓝本，用 **C# 15 / .NET 11** 独立重写一个面向中国大陆强审查网络的高速隧道工具，并配一个自研的跨平台客户端：**UDP 载体（FEC + streams）** 与 **fake-TCP 载体（同一数据面套 TCP 头）** 并行；默认 China profile 打开 look、FEC、streams、重排、包长发现，并在这两条载体间自动选快的。客户端用一套 **Avalonia 12 + C#** 界面覆盖 Windows、macOS、Linux 与 Android，提供系统代理、全局 TUN、DNS、规则分流、实时连接、日志和配置管理。服务端先做 Linux。

**性能与兼容。** 目标不是“追平原版”，而是用 **算法优化 + .NET 11 深度调优** 超越原版 tsubasa：协议受限受控场景下 UDP/streams/fake-TCP 的 goodput ≥ 上游 110%、CPU 秒/GB ≤ 上游 90%（目标 80%）、p99 不劣化；链路饱和场景按效率与不降速验收（§5.8、§10.2）。同时，**与原版 tsubasa v2 的双向互操作是硬约束**：Tsubasa-Sharp 客户端必须能连上游服务端，上游客户端必须能连 Tsubasa-Sharp 服务端；任何优化不得破坏基线，新增能力只能 capability 协商并在对端不支持时回退 v2。项目原创部分版权归 **Aloento**，以 AGPL-3.0-only 发布。

**明确不做。** 不做真 TCP/TLS 低速保底；不把 AnyTLS、VLESS 当外层或内置替代；不克隆 REALITY 握手，不实现它们的协议；不 fork sing-box，不携带 Go 内核，不写 Go/C++ 业务代码；不做 Clash/Mihomo 配置或其它代理协议的兼容层；不用 Flutter/JavaScript 应用框架做界面；不发明新的密码学；不声称“不可检测”。被封锁时由用户换端口、换节点，或换用 AnyTLS/VLESS 等独立工具。

**客户端路线。** 一套 C# 代码同时承担协议引擎、连接管理、DNS、分流、状态层和界面；界面选 **Avalonia UI 12**，共享一套 XAML/C# 视图，按桌面侧栏与手机底部导航自适应。没有选 .NET MAUI Blazor Hybrid：MAUI 官方支持 Android、iOS、Mac Catalyst、Windows，但没有 Linux 支持；若补 Linux 还要再接 Photino/WebView 壳，等于维护两套宿主。Avalonia 用单一 UI 栈覆盖五类平台。客户端**不强制 NativeAOT**：服务端以 NativeAOT 为默认发布形态；桌面客户端可按 RID 选择 NativeAOT 或 CoreCLR + ReadyToRun/JIT，移动端用 .NET 11 的 Android/iOS 标准发布链，由 M0 实测和平台约束决定，不能因 NativeAOT 不可用而否定整个客户端方案。TUN 由各平台 VPN/TUN 适配器接入，数据包处理与用户态 TCP 栈在 C# 的 Client.Net 中；桌面通过最小权限后台服务运行，Android 用 VpnService。

**第一个可发布版本（v1.0，目标）。** Linux 服务端；Windows、macOS、Linux、Android 客户端；两条高速载体、streams、look、默认 China profile、自动选路；FlClash 风格但不照搬的客户端：仪表盘、节点/配置、实时连接与日志、DNS 查询、规则分流、系统代理（桌面）、全局 TUN、fake-IP/real-IP DNS、Android 按应用分流、桌面按进程/域名/IP 分流；一键安装/打包、服务端生成分享 URI/二维码、doctor、升级回滚、中英用户文档。iOS 18+ 单列 v1.1，需要 Apple Developer、Network Extension 资质和真机验证，不混入 v1.0 的交付承诺。

**硬门槛（未达不发布）。** 性能目标是用实测定义的**超越原版 tsubasa**：协议受限受控场景（上游同场 goodput < 同路径无隧道基线 L 的 90%，定义见 §10.2）中，UDP、streams、fake-TCP 相对上游同场景的 goodput 几何均值 ≥110%，且每个主场景 ≥100%；全矩阵 CPU 秒/GB ≤ 上游 90%（目标 ≤80%）；p99 不劣于上游。上游已接近链路物理上限（≥0.90 L）的场景不要求超过物理带宽，改为要求同负载下 goodput 不低于上游、CPU 秒/GB ≤90% 且 p99 不退化。M0 的 C# 合成热循环吞吐/核 ≥ 上游同场景 110%，稳态逐包堆分配为 0；同机同路径 fake-TCP goodput ≥ 本项目 UDP 的 95%（目标 100%），且相对上游 fake-TCP 满足 ≥110% 的超越门槛；桌面 TUN 的 streams goodput ≥ 同机 SOCKS 模式的 90%。同时必须保持与上游 v2 的双向互操作且优化可回退；默认抓包无明文 session id/counter；非认证探针看到真实站点；不存在真 TCP/TLS 或其它慢速分支；TUN 的 DNS、分流与防回环测试通过，不能出现规则要求代理却静默直连的情况；界面与状态层不进入逐包路径。

## 1. 需求对照

| 负责人要求 | 本计划的回答 | 验收证据 |
|---|---|---|
| 基于 tsubasa，不重复造轮子，不替换 AnyTLS 和 VLESS，只吸收优点；与原版有互操作性 | 采用 tsubasa v2 的握手、密码学、帧、FEC、streams、look、fake-TCP 语义；**与上游 v2 双向互操作是硬约束**（L1–L4）；重写代码但复用系统/库能力；不实现、不包装、不自动调用 AnyTLS/VLESS；吸收点见 §4.5；优化仅走 capability 且上游对端可回退 | 与上游的黑盒互操作矩阵、每夜回归；依赖扫描；ADR 与代码来源清单 |
| 针对中国大陆强审查的默认设置，即开即用 | 安装即生成强口令与配置；China profile 默认开 look、FEC、streams、重排、包长发现、UDP↔fake-TCP 自动选路；客户端首次运行导入分享 URI/文件、授权、连接即可（客户端扫码导入列为 v1.1）；无默认明文头和敏感日志 | 无参数安装验收；默认配置抓包/探针检查；全新机器/手机首次连接录屏与自动化测试 |
| 不做低速保底，只做高速网络；被封换其他协议，但尽力抗检测 | 只保留两条高速载体；auto 只在二者间选择；失败报错并建议换协议；look-site 自动化、服务端下发 padding、模板更新与主动探测回落按“尽力而为”设计；规则要求代理时断线不静默直连 | 代码路径审计（无第三载体）；失败 UX 测试；探测/重放/抓包测试；Threat Model |
| 高性能且性能必须超过原版；优化算法；原生跨平台，不考虑 C++/Go | 主线 **C# 15 / .NET 11**；用零分配热路径、多缓冲 SIMD、批量/内核 I/O、FEC/调度算法与 .NET 11 特性调优，目标为协议受限场景 goodput ≥ 上游 110%、CPU 秒/GB ≤ 上游 90%（目标 80%）；不把语言偏好当证据 | 上游同场 A/B 基线（G0–G4，§5.8/§10.3）；协议 v2 互操作矩阵；代码扫描无 Go/C++ 业务代码；PoC 记录 |
| 使用 .NET 11，深度挖掘其能力做代码性能调优 | 目标框架 net11.0、C# 15；分项评估 Runtime Async（仅控制面实测启用）、动态 PGO/分层 JIT、.NET 11 去虚与边界检查消除、NativeAOT 共享接口分派、SIMD/硬件内建与 GC 改进；不靠预览特性，不把未测特性写成收益 | BenchmarkDotNet 同代码 .NET 10 对照 + 端到端 A/B；反汇编/计数器；ADR 记录采用/未采用及理由 |
| 没有 NativeAOT 的客户端可以不 AOT | **不强制客户端 AOT**：服务端优先 NativeAOT；桌面客户端可发布 CoreCLR + ReadyToRun/JIT 或 NativeAOT；Android/iOS 使用 .NET 11 移动发布链（平台有自身的 AOT 要求，但不是 NativeAOT 硬门禁）；核心库不得依赖“只有 AOT 才能跑”的写法 | 每个 RID 在构建记录中标注 runtime/AOT 形态；AOT 与 CoreCLR 双构建冒烟；G0/G10 |
| 服务端和客户端部署安装方便；用户文档中英双语，内部开发文档全中文 | 服务端单文件 + 一键安装 + systemd；桌面安装包、Android APK、分享 URI/二维码、doctor、升级回滚；用户文档 docs/zh-CN 与 docs/en；内部文档只写中文 | 干净虚拟机/真机安装/卸载/升级测试；文档链接检查；双语覆盖检查 |
| 不考虑 license 问题，非商业，AGPLv3；版权归属 Aloento | 项目原创部分版权归 **Aloento**，许可定为 **AGPL-3.0-only**，定位非商业；上游只读/黑盒测试，不复制源码；依赖记录在 THIRD-PARTY-NOTICES.md；README/LICENSE 写明版权 | 仓库 LICENSE 版权行、README、第三方声明、依赖清单 |
| 更名为 Tsubasa-Sharp；客户端学习 FlClash 的简洁现代设计；C# 原生跨平台，包括手机端；维护和构建方便 | 项目/产物全部改为 Tsubasa-Sharp/TsubasaSharp；界面用 Avalonia 12 一套 C# 代码覆盖桌面与 Android，信息架构学习 FlClash（状态优先、卡片、底部导航/侧栏、分段模式切换）但不复制其代码、图标或品牌；v1.0 含 Android，iOS 在 v1.1 条件交付 | 命名扫描无旧名；桌面三端 + Android 冒烟；视觉验收与截图回归；构建文档能从干净机器复现 |
| 提供全局 TUN、DNS、分流等常见客户端能力 | 自有 C# TUN 数据包管线、DNS 解析器（fake-IP/real-IP）、规则引擎与出站；系统代理为桌面可选模式并与 TUN 互斥；Android 按应用、桌面按进程；实时连接、日志、规则命中可观察 | G12/G13/G14；DNS 泄漏、规则、回环、断线失败路径测试；真机/虚拟机验收 |

### 1.1 不可破坏的不变量

1. **高速优先且必须超越原版**：只有 UDP 与 fake-TCP 两条载体。carrier auto 只能在二者间切换；失败就报错并建议换协议，绝不静默降级到真 TCP/TLS、WebSocket 或外部代理。性能目标与测量口径见 §5.8、§10.2–§10.3；未达性能门槛不发布。
2. **默认遮蔽**：look 开（UDP 为 QUIC look，fake-TCP 为 TLS record look）；若关闭 look，obfs 必须开；默认不允许裸 session id/counter，也不接受“先明文跑通再补”。
3. **协议基于 tsubasa v2，且与原版双向互操作是硬约束**：基础握手、密码学、帧、FEC、streams 语义继承；我方客户端 ↔ 上游服务端、上游客户端 ↔ 我方服务端都必须通过 L1–L4。任何优化不得改变默认 wire 语义；新增能力只走 capability 协商，未知对端必须回退 v2，不要求上游升级。不把 sing-box、Mihomo 或它们的 Go 内核变成本项目的一部分。
4. **来源干净**：只读 upstream 与其它项目的文档、行为、代码来重写，不复制源码；不引入 Go 运行时；不使用 anytls-go（无 LICENSE）源码；第三方通用库须记录版本、许可、AOT 兼容性和用途。FlClash 只作界面与信息架构参考，不复制其 GPL 源码、图标或截图资产。
5. **一套 C# 跨平台客户端，AOT 可选**：协议、引擎、状态层、DNS、路由、界面共享一套 C# 代码；Avalonia 共享 UI；平台专属代码限制在 Platform/宿主层。服务端优先 NativeAOT；客户端不强制 NativeAOT（桌面可选 NativeAOT 或 CoreCLR + ReadyToRun/JIT；Android/iOS 使用 .NET 11 移动发布链）；核心库同时支持 AOT 与 JIT。不依赖 JVM 或 JavaScript 应用运行时。
6. **客户端网络能力是一等公民**：系统代理、全局 TUN、DNS、分流、按规则出站、连接可观察都必须进入 v1.0；状态层与界面只读聚合快照，不进入逐包路径。
7. **规则失败不静默直连**：TUN 运行期间，命中代理/规则出站的连接在节点或载体不可用时失败并给出错误；只有显式的 direct 出站或用户切回 Direct/断开 TUN 才走直连。TUN 权限/平台不支持时绝不显示为已开启。
8. **文档与许可**：原创部分版权归 **Aloento**；AGPL-3.0-only、非商业；用户文档中英双语；内部开发文档全中文。
9. **诚实验收**：检测能力只写“尽力而为”；没有实测就不写数字，不用低门槛替换高门槛。移动端不能运行 fake-TCP 的限制必须在 UI 和文档里明说。
10. **性能必须超越原版，且不能靠牺牲边界换取**：以同场可复现 A/B 达到 §10.3 的 G0–G4 超越门槛；必须先通过 v2 互操作基线模式，不能为跑分关闭 look/FEC/pacing、破坏抗检测、突破内存上界或要求上游同步升级。未达门槛就优化或延期，不调低数字。

## 2. 基线：tsubasa 已经证明什么、还缺什么

以下事实来自本地基线仓库的 README、docs/how-it-works.md、PROTOCOL.md、THREAT-MODEL.md 与源码阅读（commit 808c8d6）。

### 2.1 已有能力

- **高速来自避免内层 TCP 把随机丢包当拥塞。** tsubasa 的 streams 在客户端终止 TCP，把字节作为自己的可靠流送过隧道，再由服务端向目标建连；条带 FEC（64–256 包）、尾部修复、按条带报告、按实测投递率 pacing、32 MB 连接窗口替代内层 TCP 的退让。上游 README 的受控路径（100 Mbit/s、120 ms、5% 丢包）streams 87.8 Mbit/s，同路径 WireGuard+BBR 43.7；无丢包时 89.8 对线速 89.7。
- **FEC、重排序、包长发现、多路径是 UDP 线的加成。** FEC 在小条带后跟修复包；重排序缓冲把乱序和丢失分开；启动时自动发现并避开路径丢弃的包长窗口；-paths 多路径仅 UDP，streams 通常只走一条路径。
- **CPU 效率是设计的一部分。** 上游在支持 VAES/VPCLMULQDQ 的处理器上有自研 AES-256-GCM 路径；老 CPU 吞吐明显下降。这说明服务器选型和实现层的 SIMD 会直接影响“大带宽”。
- **look 已有完整骨架。** UDP 用 Chrome 158 的 QUIC Initial 形状；fake-TCP 用 Chrome TLS ClientHello 形状；未认证的 QUIC 会话/未知 TCP 连接回落到真实 look-site（UDP 逐报文转发到真实 HTTP/3 站点；fake-TCP 用用户态 TCP 栈，上游用 gVisor）；服务端 TLS flight 的包大小会向真实站点校准。
- **fake-TCP 保留同一数据面。** 线头是 TCP 头与序列号/ACK 语义，但没有重传和流控；服务端 Linux 需 root（raw socket + 临时、按注释标记、只作用于该端口的 RST 丢弃规则，退出时清理）；客户端 Linux 需 root，Windows 需管理员 + WinDivert；macOS 没有现成服务端/客户端支持。上游文档测量：单核网络命名空间下 fake-TCP 67–74 Mbit/s，UDP 133–140 Mbit/s，差距主要来自每 segment 一次系统调用与 raw socket 开销。
- **真 TCP/TLS 兜底是慢路，已退休。** -tcp-listen/StreamServer/StreamClient 关闭 FEC、拥塞控制和丢包窗口 padding，relay/stream.go 明确说这是 TCP-over-TCP，丢包时会融化；CLI 把相关 flag 列为 retired，且与 -transport auto 互斥。本项目不移植它。
- **安全与检测的现状。** 口令经 Argon2id 得 PSK，X25519、AES-256-GCM，握手后 ML-KEM-768；数据包默认前 12 字节是明文 session id + counter（obfs/look 会盖住）。THREAT-MODEL 明确：自研握手未经外部审查；look 只模仿开场，不是真实 TLS/QUIC；不防流量时序分析；fake-TCP 可能被状态机 DPI 识别。

### 2.2 尚未解决／直接继承的风险

- **fake-TCP 吞吐只有 UDP 的约一半**（上游实测），这是“TCP 也要高速”的主工作包；客户端 Windows fake-TCP 还要与 TUN、WinDivert 共存。
- **streams 的线格式尚未写进 PROTOCOL.md。** 文档 §5 的 STREAM frame 条目明说 “This document does not specify the stream layer yet.” 因此要先从上游行为、源码与测试中整理出中文规范，再实现，并以 yamabiko 做黑盒 oracle。
- **look 有边界。** 只模仿握手与头部形状；活跃流的行为特征、包长/时序分布仍可能暴露；look-site 失效会退化；真实 TLS 证书语义并不存在。
- **客户端侧没有现成可搬的 C# 成品。** TUN 数据包管线、用户态 TCP 栈边界、DNS、规则分流、跨平台 UI、Android VpnService 和移动生命周期都要新建或选型验证。VpnHood 证明“纯 C# + Avalonia 的跨平台 VPN 客户端”可行，但它是另一套协议与产品，本项目只参考其分层方式，不接入其 VPN 引擎。
- **不承诺不可检测。** 上游自己都只把证据写成“尽力而为”。我们把它当作产品约束，而不是营销点。
- **移动端载体有硬边界。** Android/iOS 非 root 应用不能自由发送原始 TCP 段并抑制内核 RST，因此 v1.0 的 Android 与之后的 iOS 只能用 UDP/FEC/streams 作为隧道载体；被运营商完全封 UDP 的移动网络无法靠本项目的 fake-TCP 绕过。这一点不是 UI 能“优化”掉的。

### 2.3 “基于 tsubasa”具体指什么

1. **规范来源**：PROTOCOL.md、docs/how-it-works.md、THREAT-MODEL.md、配置/CLI 可观察行为；不足处（streams 层）整理成中文内部规范并冻结基线。
2. **黑盒 oracle**：上游 tsubasa/yamabiko 的官方二进制仅用于开发期互操作和基准测试，不随产品分发，也不是运行时依赖。
3. **代码独立**：全部业务代码用 C# 重写，不复制 Go 源码，不携带 Go 代码；算法、常数、字段格式以规范为准。

## 3. 产品边界

### 3.1 形态与角色

- **服务端**（Linux x64/arm64）：监听 UDP 443 与 fake-TCP 443（可配置），认证、会话、streams 出口、转发；对未认证探针执行 look-site 回落。
- **客户端**（Windows、macOS、Linux、Android；iOS 在 v1.1）：一个 GUI 应用 + 同一个 C# 引擎。桌面提供互斥的“系统代理”和“全局 TUN”两种接管方式；Android 只提供以 VpnService 为入口的全局 TUN，并保留本地代理端口给高级用途。桌面两种方式共用同一套配置模型、分流规则与出站；TUN 另负责系统级 DNS 劫持与防泄漏，系统代理只影响遵守代理设置的应用。
- **客户端不是内核壳**：不 fork sing-box，不携带 Go 内核，不读取 Clash/Mihomo 的 YAML、订阅或覆写脚本；客户端自己的配置/节点/规则模型是 Tsubasa-Sharp 的产品资产。
- **多用户**：配置 schema 从第一天按“用户 = 独立口令/PSK”设计；v1.0 先把单用户安装做到无参数可用，用户增删、限额、流量统计作为控制面 P1。

### 3.2 两条高速载体

| 维度 | UDP 载体 | fake-TCP 载体 |
|---|---|---|
| 线头 | UDP 数据报；look 时为 QUIC 形状 | 原始 TCP 头（序列号/ACK 语义），不是内核 TCP |
| 数据面 | 同一套 v2 握手、帧、FEC、重排、streams | 与 UDP 相同，只换载体 |
| 适用网络 | UDP 可通过且吞吐好（首选） | UDP 被丢/限速，但 TCP 头流量可通，或 fake-TCP 实测更快 |
| 依赖 | 普通 UDP socket | 服务端 Linux root + CAP_NET_RAW/CAP_NET_ADMIN；Linux 客户端 root/服务；Windows 客户端管理员 + WinDivert；macOS 不提供 fake-TCP |
| 移动端 | 可经 Android VpnService 的 TUN 使用 | **不提供**：非 root Android/iOS 无法安全地发送 raw TCP 并抑制内核 RST；Android/iOS 不承诺该载体 |
| v1.0 默认 | 开，单路径 | 桌面平台满足权限时开，由 auto 试用；macOS/移动端明确显示不可用 |
| 不承诺 | UDP QoS 下都高速 | 等同真 TCP、能躲过状态机 DPI |

**不是载体**：真 TCP/TLS stream（-tcp-listen 等价物）、WebSocket/gRPC/KCP、AnyTLS、VLESS/REALITY、TUIC、Hysteria、sing-box 的任何入站/出站。多路径只在 UDP 上做，且 v1.0 默认单路径；streams 只走 UDP 或 fake-TCP 中选出的那条。

**移动端事实边界**：Android 的 VpnService 能提供全局 TUN 与系统 VPN 权限，但普通应用没有 raw socket 能力；iOS 的 Network Extension 更封闭。因此移动端只能通过 UDP 载体使用 Tsubasa-Sharp 的高速数据面。运营商若在该网络完全丢弃 UDP，移动端只能报告 E_CARRIER_UNAVAILABLE 并建议换 Wi‑Fi/换网络，不能用假 TCP 或慢速真 TCP 兜底。

### 3.3 “无低速保底”的精确定义

1. 代码里只有两个 carrier 实现；没有任何“如果都失败就走真 TCP/TLS”的分支。
2. carrier auto 沿用上游原则：以**应用实际收到的字节**和 RTT 判定，而不是只看丢包率；客户端从 UDP 开始，UDP 交付变差时试用 fake-TCP，只有连续多个 2 秒计数明确更好才留下；回归同样按数据驱动。具体阈值随上游行为校准并在中文规范里记录。
3. 两条载体都无法交付时，返回稳定错误码（如 E_CARRIER_UNAVAILABLE、E_FAKETCP_UNAVAILABLE、E_FAKETCP_NEEDS_PRIVILEGE、E_FAKETCP_UNSUPPORTED_PLATFORM），并明确提示：本工具不会降级；可换端口/节点，或改用 AnyTLS、VLESS 等协议。
4. 不设置武断的固定 Mbps 断线值——线路本身的限速不是协议 bug；doctor 要展示握手结果、丢包、RTT、goodput 与当前载体，让用户判断。
5. 不自动探测、安装、启动任何第三方协议，也不读取它们的配置。换协议是用户的独立选择。
6. Windows 上 fake-TCP 需要管理员 + WinDivert；若没有权限，仍可用 UDP（高速路）；如果 UDP 也不通，就报 E_FAKETCP_NEEDS_PRIVILEGE 并说明如何获得权限，绝不悄悄改成慢速真 TCP。
7. **TUN 的失败方向是关闭，不是漏出。** 在 Rule 或 Global 模式下，命中代理出站的连接如果节点/载体不可用，应失败并在 UI 显示原因；只有显式 direct 规则、直连模式，或用户主动断开 TUN 才走直连。TUN 运行中不得因为规则引擎/DNS 无法判断就把流量改道直连。

### 3.4 平台与版本矩阵（v1.0 目标）

| 组件 | 平台/架构 | v1.0 目标 | 说明 |
|---|---|---|---|
| 服务端 | Linux x64、Linux arm64 | 支持 | 唯一官方服务端平台；fake-TCP 需要 raw socket 与 nftables 规则 |
| 服务端 | Windows、macOS | 不支持 | 不承诺；未来如需要另立项 |
| 客户端 | Windows 10 22H2+ x64、Windows 11 x64 | 支持：GUI + 系统代理 + TUN + fake-TCP | 安装服务；首次开启 TUN/fake-TCP 由系统授权/UAC；Wintun 与 WinDivert 的驱动签名/许可纳入发布工程 |
| 客户端 | macOS 15+ arm64 | 支持：GUI + 系统代理 + TUN（utun + 特权助手） | 不提供 fake-TCP；Network Extension/App Store 路线作为 v1.1 调研，不阻塞 v1.0 |
| 客户端 | Linux Ubuntu 24.04+/Debian 13+，x64/arm64 | 支持：GUI + 系统代理 + TUN + fake-TCP（服务） | X11 为 v1.0 基线；Wayland 按 Avalonia 12.1 的支持验证后再列入承诺；helper 使用系统权限 |
| 客户端 | Android 12+（API 31+），arm64-v8a | 支持：GUI + 全局 TUN + UDP 载体 + 按应用分流 | VpnService + 前台通知；不含 fake-TCP；Android x86_64 仅用于模拟器 CI；低版本与 armv7 后续再评估 |
| 客户端 | iOS/iPadOS 18+ arm64 | **v1.1，条件交付** | 需要 Apple Developer、Network Extension 权限、Mac/Xcode 和真机；不作为 v1.0 发布前提 |
| 客户端 | Windows arm64、macOS x64 | 后续 | 不阻塞 v1.0；Avalonia 支持时再排期 |
| 构建 | 各目标 OS 原生 runner | 服务端默认 NativeAOT；客户端 AOT 可选（CoreCLR + ReadyToRun/JIT 或 NativeAOT）；移动用 .NET 11 移动发布链 | Windows 需 VS Build Tools；Linux 需 clang；macOS 需 Xcode CLT；Android 需 Android SDK/JDK；iOS 需 Xcode；CI 固定 .NET 11 SDK |
| 运行基线 | .NET 11 最低硬件要求 | x64 至少 x86-64-v2（Windows/Linux）；ReadyToRun 目标 x86-64-v3；ARM64 按 .NET 11 官方基线 | 不假定 AVX2/VAES；热点 SIMD 路径必须 IsSupported 运行时探测并保留回退；更老 x64 不列入 v1.0 支持 |

| 能力 | Windows | macOS | Linux | Android | iOS（v1.1） |
|---|---|---|---|---|---|
| Avalonia 共享界面 | 有 | 有 | 有 | 有 | 有 |
| 本地 SOCKS5/HTTP | 有 | 有 | 有 | 可选（高级） | 可选（高级） |
| 系统代理开关 | 有 | 有 | 有（按桌面环境能力） | 不适用 | 不适用 |
| 全局 TUN | 有 | 有 | 有 | 有 | 计划 |
| UDP + FEC + streams | 有 | 有 | 有 | 有 | 计划 |
| fake-TCP 载体 | 有（UAC/WinDivert） | 不支持 | 有（服务权限） | 不支持 | 不支持 |
| 按应用分流 | 进程规则（尽力） | 进程规则（尽力） | 进程规则 | VpnService per-app 允许/排除 | 不提供 |
| rule/global/direct 分流 | 有 | 有 | 有 | 有 | 计划 |

**最低支持版本随 Avalonia 12 官方支持层级校准**：Windows 10 22H2、macOS 15、Linux 24.04/13 等属于该版本官方 Tier 1/2 的组合；低于此的版本只在文档标注“可能可用”，不作发布门禁。构建矩阵不要求跨 OS 交叉编译；但 Avalonia 文档允许的跨编译不能替代目标 OS 上的启动、签名与安装验收。

### 3.5 v1.0 明确不做

- **协议侧**：REALITY 握手/证书/uTLS 克隆；AnyTLS、VLESS、VLESS/XTLS Vision、TUIC、Hysteria、KCP、WebSocket、HTTP/2、gRPC 等其它载体或协议；“先慢后快”的任何自动兜底；sing-box/Mihomo 的 Go 内核、插件或配置兼容。
- **客户端侧**：fork sing-box/Mihomo/Clash；解析 Clash META 配置或通用机场订阅；MITM/HTTPS 解密抓包、脚本/覆写插件、广告过滤；WebDAV 自动备份、Tailscale/Tailnet、Android TV、负载均衡组、多跳代理链、路由器固件；在移动端提供 fake-TCP；v1.0 的 iOS 版。
- **范围外**：“不可检测”“永不封”的承诺；流量时序匿名化；模仿完整浏览器行为；远程管理面板内嵌 Go 插件。FlClash 的每个功能都要逐项决定，不把“像 FlClash”理解为无限复制其功能列表；v1.0 的具体基线见 §6.3、§6.6。


## 4. 协议与抗检测设计

### 4.1 基线 v2 与兼容层次

基线是 tsubasa wire protocol v2：密码派生、握手、字段与 capability、会话密钥、数据包头部、帧类型、FEC、路径、QUIC look、fake-TCP 载体。实现前在 docs/dev/protocol/ 写一份中文规范，逐项标注“来自 PROTOCOL.md”“来自 how-it-works.md”“来自行为观察”；streams 层另写自己的规范。

| 层次 | 内容 | 里程碑 | 互操作验收 |
|---|---|---|---|
| KAT | Argon2id → PSK、X25519/HKDF 会话密钥、握手封包、AEAD 数据帧的已知答案 | M0–M1 | 由公开规范独立推导的向量 + 与上游二进制黑盒对拍 |
| L1 | v2 UDP 基础会话：握手、fields/capabilities、数据包、DATA/FRAG、KEEPALIVE | M1 | 我方客户端 ↔ 上游服务端、上游客户端 ↔ 我方服务端，双向收发 |
| L2 | FEC/NACK、重排序、包长发现、streams | M2–M3 | 与 yamabiko 的 streams 会话（目标；若上游行为与文档不一致，记录并解决） |
| L3 | obfs、QUIC look、fake-TCP TLS look、look-site 回落 | M4 | 线形/抓包对比；与上游 look 配置互通 |
| L4 | fake-TCP 载体（含序列号/ACK、RST 处理） | M5 | 与上游 fake-TCP 双向互通 |

约定：新增能力（例如 padding-policy）用 version 2 的 capability 位协商，双方都声明才启用；未知能力被自动忽略；只有破坏性变更才升级 version，且必须写 ADR。上游基线固定在 808c8d6；升级基线时先跑全部互操作/基准回归。客户端 UI/TUN/分流不修改线协议；客户端自有的节点、规则、DNS 结构是本地配置，不是线上兼容承诺。

**双向互操作是不能拿来交换性能的硬约束。** L1–L4 必须在 v1.0 发布前全部通过：我方客户端 ↔ 上游服务端、上游 yamabiko/tsubasa-tun 客户端 ↔ 我方服务端。Tsubasa-Sharp 对等双方可以协商优化扩展，但对上游对端必须自动回退到 v2 基线，不要求上游同步升级；任何使 L1–L4 失败、需要改上游、或无法关闭的优化都不得合入。对上游的比较必须分别报告**互操作基线模式**（只启用上游也理解的 v2 能力，用来公平证明实现与算法优势）与**我方优化模式**（若启用，另列成绩），不能用扩展模式成绩冒充基线模式成绩。测试固定上游 release v310.34 / yamabiko ea74a17 的官方二进制，作为每夜回归的 oracle；升级上游基线前先写 ADR 并重跑整套互操作与基准。

### 4.2 密码学与身份（沿用 v2，不自创）

| 用途 | v2 规定 | C# 落地候选 |
|---|---|---|
| 口令 → PSK | Argon2id(password, salt = “tsubasa-psk-v1” ‖ 00 00, t=3, m=64 MiB, p=4, len=32) | 经审计、AOT 兼容的托管实现（候选 Konscious 或 libsodium 绑定，M0 ADR） |
| 临时密钥交换 | X25519 + 随机 nonce；时间戳 ±120 秒、eph 去重缓存 240 秒 | .NET 11 新增 System.Security.Cryptography.X25519DiffieHellman，M0 先验证其 API/平台支持/KAT；不足则 BouncyCastle 等已审库 |
| KDF | HKDF-SHA256；方向密钥 c2s/s2c 带 transcript 域分离 | .NET HKDF / HMAC 内建 |
| 记录加密 | AES-256-GCM（12 字节 nonce、16 字节 tag） | .NET 11 AesGcm 做正确基线；性能门槛由 §5.8 的批量/多缓冲实现争取，逐字节对拍且不改 wire |
| 后量子交换 | 握手后、首个数据前做 ML-KEM-768（v2 §6） | .NET 11 MLKem（AOT 与 CoreCLR 均需 KAT；.NET 11 的复合 ML-KEM/HPKE API 仍属实验性，不作为 v1.0 依赖） |
| 随机数 | 系统 CSPRNG | .NET RandomNumberGenerator |
| obfs | AES-256-CTR 加随机 nonce 与前缀，隐藏固定头 | .NET 内建；不是保密层，保密靠 AEAD |

口令与分享 URI 永不出现在日志/遥测；服务端配置权限 0600；内存中敏感缓冲区尽量 pin + zeroize。我们不修改 v2 的密码学结构；如果性能优化要改实现，先过测试向量与上游对拍。握手未经外部审查的现状写进威胁模型，v1.0 前安排一次独立评审（不把结果当卖点）。客户端凭据存系统安全存储（Windows DPAPI/Credential Manager、macOS Keychain、Linux libsecret + 0600 回退、Android Keystore、iOS Keychain），不以明文写入日志或界面。

### 4.3 数据面：FEC、重排、streams 与删除真 TCP/TLS

- **FEC/重排**：随机线性条带码（64–256 包）、尾部修复、按条带报告、NACK、重排缓冲、包长窗口探测都按 v2 语义重写；默认开 FEC 与重排，包长发现默认开。
- **streams**：客户端终止 TCP，按条带 FEC 送可靠字节流；服务端按映射建连；保留上游的按投递率 pacing、流窗口与 32 MB 连接窗口（可配置）、小请求跟随；streams.udp 默认关，除非实测证明在本场景更好。客户端 TUN 内的 TCP 连接最终进入同一条 streams 数据面，不绕过载体。
- **UDP 应用数据报**：默认留在数据报/FEC 路径，不强行套 streams 的可靠交付。TUN 的 UDP NAT、DNS 劫持和直连旁路在 Client.Net 处理；代理 UDP 会话按五元组映射到隧道。
- **真 TCP/TLS 不移植**：不实现 -tcp-listen/StreamServer 等价物，不保留“TCP 不行就走 TLS”的代码；文档解释为什么（TCP-over-TCP 在丢包时融化、上游已把 flags 标成 retired）。
- **多路径**：UDP 专属，v1.0 只保证单路径；多路径作为后续实验项，不阻塞发布。
- **移动端只支持 UDP 载体**：非 root Android/iOS 不能承载 fake-TCP 的 raw TCP 线头；客户端不得在移动端伪造“自动切换到 fake-TCP”。Android 的 TUN/DNS/分流是本地网络捕获与转发，不等于 fake-TCP 载体。

### 4.4 抗检测：做什么、不承诺什么

**威胁模型摘要。** 在范围内：被动 DPI/端口封锁、主动探测、重放、被动流量分析以外的简单启发式、UDP 限速与丢包。范围外：已有 PSK 的攻击者、被攻陷的端点、全局流量关联、长期 IP 封锁、法律手段、完整的主动探测对抗保证。

| 对手动作 | 默认应对 | 局限 |
|---|---|---|
| 端口扫描/随机探测 | UDP 错包不回应或经 QUIC look 转发给真实站点；fake-TCP 陌生 SYN 由诱饵 TCP 栈接到 look-site | 没有合适 look-site 时默认配置生成失败，拒绝裸启动 |
| 被动识别协议 | 默认 look（QUIC/TLS 开场）或 obfs；隐藏明文 session id/counter；包长尽量贴近真实站点 | look 只覆盖开场与部分形状；后续流量不是完整浏览器协议 |
| 重放握手/伪造包 | 时间戳窗口、eph 去重、AEAD 重放窗口；认证失败不泄身份 | 未认证流量只能尽量转发到真实站点 |
| 流量分析 | handshake/小写入按服务端下发策略 padding；会话复用与心跳 | 不防全局流量关联、不防长期元数据；不加人为延迟 |
| UDP 封锁/限速 | 桌面自动试用 fake-TCP；仍不可用时清晰报错并建议换协议；移动端只报告 UDP 不可用，不提供慢速替代 | 不是内核 TCP，状态机 DPI 可能识别；移动无 fake-TCP |
| IP 封锁 | 无协议级解法；用户换节点或换协议 | 不试图隐藏对端 IP |

**默认开启的遮挡。** UDP look 用真实 Chrome 158 的 QUIC Initial + 后续短头形状，并对未知 QUIC 流做逐报文转发至真实 HTTP/3 站点（按发送者独立 socket，遵守 RFC 9000 的 3 倍反放大限制）。fake-TCP look 用 TLS ClientHello 形状与 token ISN；陌生 SYN 交给自研的“诱饵 TCP 栈”再连同内容转到 look-site（不引入 gVisor 或 Go）。服务端回包的 TLS flight/记录大小向真实站点校准。

**look-site 自动化。** 安装/setup 时从候选清单探测（TLS 1.3、HTTP/3、证书链正常、可长期访问），把站点写入配置；doctor 和定期健康检查可重新探测。QUIC look 与 TLS look 必须使用与模板一致的站点/SNI；找不到合格站点时默认配置失败，提示用户显式选择或放弃 look（放弃时必须开 obfs）——不静默裸跑。

**模板治理。** 模板由我们自行用真实 Chrome 抓包生成（记录浏览器版本、抓包方法、生成脚本与校验器），不直接复制上游二进制里的数据；模板是数据文件、可按版本更新，但更新必须通过形状回归测试。Chrome 158 是基线；M4 做一次模板刷新演练。

**明确不承诺。** 握手后不是完整浏览器；状态机 DPI 可能识别 fake-TCP；流量时序/大小分析不在保证范围；不知道 GFW 下一步规则。被封锁是已知结果：换端口、换节点，或换 AnyTLS/VLESS。

### 4.5 吸收其他协议优点（只重写概念，不引入协议/代码）

| 来源 | 吸收什么 | 落点 | 不吸收什么 |
|---|---|---|---|
| AnyTLS 公开协议文档 | 服务端下发的 padding 档位（按第 N 次写、范围、数据耗尽提前结束）、会话复用/空闲心跳的思路 | Obfuscation.Padding 与会话层；新增 capability；默认低开销档 | 不实现其协议、不复刻字段名/哈希、不抄源码（仓库无 LICENSE）、不采用其 sha256(password) 认证 |
| REALITY（公开说明与源码阅读） | “认证失败回落到真实站点”的思路已在 tsubasa look-site 中存在；我们吸收其运营严谨性（站点校验、自动化） | 现有 look-site 流程的默认化与自动化 | 不做 TLS 1.3 握手克隆、伪造证书、uTLS、短 ID；不引入 xtls/reality 代码 |
| VLESS Vision 的 TLS-in-TLS 讨论 | 仅记录“真实 TLS 载体会有双重加密开销”的教训 | 设计评审研究项 | 本项目没有真实 TLS 载体；不实现 VLESS/XTLS 代码 |
| Hysteria/TUIC/现代 UDP 协议 | pacing、投递率估计、拥塞反馈作为对照基准 | 调度器与基准测试 | 不整合这些协议、不做兼容、不引入代码 |
| 真实 Chrome QUIC/TLS 实现 | 用真实抓包做 look 模板；包长与记录大小向站点校准 | look 模板生成器与测试 | 不声称实现完整 QUIC/TLS，不复制浏览器代码 |
| FlClash（当前公开版本） | 客户端的信息架构与体验：状态优先的仪表盘、卡片化分区、分段规则/全局/直连、桌面侧栏/手机底部导航、连接/DNS/日志可观察、配置导入与规则管理 | 仅 §6.3 的 Tsubasa-Sharp 自有 Avalonia 设计与产品要求 | 不复制其 Flutter/GPL 源码、图标、截图、文案或品牌；不 fork 其内核；不兼容 Clash 订阅 |

**服务端下发 padding 策略（P1，M4 交付）。** 认证通过后，服务端通过新增 capability 下发版本化的策略：按客户端第 N 次写决定补齐/拆分范围，可带“数据耗尽则提前结束”的标记；两端用摘要确认策略一致，服务端可更新。默认档只覆盖握手后的前几笔小写入与空闲心跳，不对大流量填充、不引入人工延迟；超过该档的字节预算或吞吐回退就自动停用会话级 padding。吞吐回归与字节开销是验收项，不能为了“像”牺牲主目标。

### 4.6 两条载体的自动选择

- 服务端 transport=auto 时同时监听 UDP 与 fake-TCP；客户端 carrier=auto 默认先 UDP，不预先通过握手探测另一条。
- 判定口径沿用上游：看“应用实际收到的字节”（双向、修复后）以及 RTT；UDP 变差或完全没有回应时试用 fake-TCP；连续四个 2 秒计数明显更好才留下；否则回到 UDP 并冷却一段时间再试。阈值与回退按上游实现校准，写进规范与测试。macOS 与 Android 没有 fake-TCP，因此它们在 UI 上只显示 UDP，不假装“正在尝试另一条”。
- 切换只影响新会话/流量分配，不打断应用；状态（当前载体、最近测量、上次切换原因）在 status、doctor 与客户端仪表盘可见。
- 权限不足或平台不支持 fake-TCP 时只工作于 UDP，不假装在试用；不自动降低到真 TCP。carrier auto 与客户端“节点组 url-test/fallback”是两回事，UI 和配置中必须使用不同名称。

## 5. C# 15 / .NET 11 / Avalonia / AOT 可选的技术路线

### 5.1 决策与理由

**决策：主线语言是 C# 15（.NET 11，GA），协议核心、服务端、客户端引擎、状态层与界面全部是 C#；服务端以 NativeAOT 为默认发布形态，客户端不强制 NativeAOT（AOT 或 CoreCLR + ReadyToRun/JIT 按 RID 实测选择），客户端界面用 Avalonia UI 12。** 性能上以算法和 .NET 11 深度调优超越原版 tsubasa，并保持 v2 双向互操作。这是对负责人“C# 原生跨平台、包括手机端、性能要强、方便维护和构建”的正面回答。

| 候选 | 覆盖范围 | 优点 | 为什么不选为 v1.0 主线 |
|---|---|---|---|
| **Avalonia UI 12 + C#/XAML（选中）** | Windows、macOS、Linux、Android、iOS（官方支持列表；具体版本按 Tier 1/2 校准） | 一套 C# 视图/控件/主题/导航；原生渲染；无浏览器/JS 运行时；客户端 AOT 可选；可直接共享引擎对象和强类型 ViewModel；适合高度定制的 FlClash 式卡片设计 | XAML/C# 团队需要自建设计系统；移动端成熟度低于桌面，必须设真机门禁 |
| .NET MAUI + Blazor Hybrid | Android、iOS、Mac Catalyst、Windows；**官方不支持 Linux** | 微软官方；Razor/HTML/CSS 开发快；一套 Web UI 可在 4 类平台复用 | Linux 无官方支持；若补 Linux 再接 Photino/WebView 就变成两套 Web 宿主和构建管线；WebView 引擎/版本差异要额外测试；不满足“一个代码库覆盖桌面三端 + 手机”的简洁目标 |
| Blazor UI + 各平台 WebView（MAUI + Photino 等） | 桌面/移动可拼齐 | HTML/CSS 设计与 Web 生态最丰富；社区资料多 | 多套宿主、多套打包；Linux WebView 依赖第三方；对 AOT/内存/安全性要额外审计；工程边界比 Avalonia 多 |
| Flutter / JS 应用框架 | 多平台 | 生态大 | 不是 C# 原生；额外内存/构建链；与“用 C# 提供能力”冲突 |

- 一套语言覆盖协议核心、载体、客户端引擎、DNS/分流、状态层、界面、服务端、CLI 与工具；桌面、Android 共享除平台胶水外的全部业务代码。
- .NET 11 自带 AES-GCM、HKDF、SHA-2、CSPRNG、ML-KEM 与新的 X25519DiffieHellman 等实现；C# 15 是 net11.0 的默认语言。服务端用 NativeAOT 产出目标 RID 的原生可执行文件；桌面客户端 AOT 可选，CoreCLR + ReadyToRun/动态 PGO 同样是一等发布形态，M0 按 RID 实测选择。.NET 11 移动工作负载已用 CoreCLR 取代 Mono，Android/iOS 按标准 .NET 11 发布链交付；不要求 NativeAOT。Avalonia 预编译 XAML，便于两种发布形态。
- C# 的 Span<byte>、System.Runtime.Intrinsics、System.Runtime.InteropServices 与 unsafe 能覆盖逐包处理、SIMD、raw socket 和平台调用；.NET 11 的分层 PGO/去虚、边界检查消除、宽向量归约/广播/掩码与 NativeAOT 共享接口分派等作为调优工具，必须用基准和反汇编证明收益（§5.8），不把语言或运行时版本当性能结论。Avalonia 的 ViewModel/状态层与引擎解耦，C# 强类型让 UI 与状态机使用同一契约。
- 风险是 GC 尾延迟、AOT 可选路径的兼容性、移动平台授权与用户态 TCP 栈复杂度；处理方式见 §5.2、§5.3、§5.5–§5.8，并在 M0 用真实 PoC 过关，而不是写“以后优化”。

本项目不编写 Go 或 C++ 业务代码。平台调用（libc、WinDivert、Wintun、系统 VPN API 等）通过 P/Invoke/LibraryImport 或 .NET 移动绑定使用系统/第三方接口；NativeAOT 的链接器、clang、Android SDK、Xcode 只是构建工具，不算业务语言。Avalonia 是 C#/.NET UI 框架，不是浏览器应用的包装；不引入 JavaScript 前端应用。Rust 不作为主语言；只有穷尽 C#/.NET 11 的算法与运行时优化仍不能达到 G0 最低线，才提交带数据的重选型 ADR（唯一允许的备选是 Rust，需负责人确认，详见 §5.7）。

### 5.2 热路径规则（写入代码审查清单）

1. **稳态零堆分配**：逐包路径不得 new/box/闭包/LINQ/字符串格式化/每次分配 Task；缓冲区来自启动时预分配池（unmanaged ring 或 pin 住的托管数组），Span<byte>/ref struct 解析。逐包路径不使用 async/Task/await——启用 Runtime Async 也不改变这条纪律，它只服务控制面真实异步 I/O（§5.8）。用分配计数器（GC.GetAllocatedBytesForCurrentThread）与基准证明，而不是口头保证。UI、DNS 缓存、规则解析与连接列表不在逐包路径；规则匹配结果和连接统计先进入固定大小的无锁/低锁环形缓冲，再由后台聚合。
2. **系统调用批量化**：Linux 用 sendmmsg/recvmmsg（P/Invoke libc，LibraryImport 源生成）；Windows 用 WinDivert 的批量收发；一次唤醒处理多个包。先 profile 再决定是否上 AF_PACKET RX/TX ring 或 PACKET_VNET_HDR（GSO/GRO）。“每 segment 一次 syscall”是 fake-TCP 的主瓶颈，不能照搬。若采用第三方 TUN 适配器/网络栈，也必须核实其批量接口，不把“第三方”当成免测理由。
3. **线程与队列**：每个载体有独立 RX/TX 线程，采用有界 SPSC/MPSC ring；热路径不拿全局锁，不把 Channel<T>、ConcurrentQueue 或每包 Task 当数据面。帧解析、解密、FEC、重排在 ring 上批量完成；backpressure 可观察，内存有上限。
4. **加解密与 FEC 走批量化 SIMD**：先用 .NET 11 AesGcm 做正确版本并基准；若 CPU/GB 达不到闸门，采用 §5.8 O1 的多缓冲批量加密/FEC（经审计的批量库优先，System.Runtime.Intrinsics 做运行时选择的 AES-NI/PCLMULQDQ、ARM64 AES/PMULL，支持 VAES/AVX-512/GFNI 时再向上），每段代码与内建实现逐字节对拍。FEC 的 GF(2) 乘加同样优先用 CLMUL/PMULL。硬件无加速时回退，不改变 wire。
5. **定时器与 pacing**：每个 worker 用单个定时轮询/timerfd/Stopwatch.GetTimestamp 驱动 pacing 和定时刷新，不为每个包创建 timer，不调用 Task.Delay。
6. **测量用发布产物（AOT 与 CoreCLR 分列）**：服务端以 NativeAOT 发行版验证；桌面客户端对 NativeAOT 与 CoreCLR Release 两种选定形态分别测试，Debug 结果不得冒充 Release/JIT。BenchmarkDotNet 只用于局部微基准（可用同代码跑 .NET 10 对照证明运行时收益），端到端门禁以目标场景的上线形态为准。用应用内直方图 + Linux perf / Windows ETW 定位；移动端真机记录 runtime/AOT/裁剪设置，不拿桌面结果外推。
7. **UI 节流**：状态更新以 1–2 Hz 的聚合快照送到状态层，图表只保留有界历史；窗口不可见/后台暂停采样；DNS 日志、连接表与聊天式的文本格式化不得进入数据面线程。性能 gate 会检查 UI 空闲 CPU 与后台内存。

### 5.3 .NET 11 发布、AOT 可选与移动约束

- **双轨发布与最低要求**：服务端默认 PublishAot=true，必须通过 AOT；客户端不强制 NativeAOT，桌面每 RID 在 M0 同时构建 NativeAOT 与 CoreCLR（ReadyToRun + 分层编译/动态 PGO）Release，比较启动、RSS、稳态吞吐、p99 与 Avalonia 兼容性后选定；移动端用 .NET 11 的 Android/iOS 标准发布链（CoreCLR 已取代 Mono），遵循平台的 AOT/裁剪要求。.NET 11 要求 x64 至少 x86-64-v2（R2R 目标 x86-64-v3），不能假定 AVX2/AVX-512；热点内建均运行时探测。
- **核心库必须 AOT-safe，不“禁动态代码”一刀切**：Core/Carriers/Crypto/协议热路径不依赖 Assembly.Load、Reflection.Emit、运行时代理生成；配置与 JSON 用源生成（JsonSerializerContext），平台调用用 LibraryImport，日志用源生成/轻量封装；Avalonia XAML 预编译。只为 JIT 发布的 UI 辅助库如依赖反射，必须不影响核心库，并在构建记录中明确不支持 AOT。需要反射的第三方库按“所选用发布形态”逐项验证。
- **裁剪与告警**：NativeAOT 发布（服务端及选择 AOT 的客户端）设置 PublishAot=true；这些构建的 AOT/裁剪告警按错误处理；CI 对每个 RID 的每个发布形态跑启动、握手、一次数据面的 smoke test。CoreCLR 客户端仍须 Release 构建并跑同一套功能/性能 smoke。保留符号单独发布（包体变大可接受），崩溃转储默认关；.NET 11 的 NativeAOT 优化发布（UseOptimizedPublish）仅作为构建候选项评估，不为追新破坏构建链。
- **构建矩阵**：服务端 Linux x64/arm64（NativeAOT 默认）；桌面 Win x64、macOS arm64、Linux x64/arm64 分别在其 OS/支持的构建机上产出发布形态（客户端至少一个可用形态，双形态按 M0 ADR 决定）；Android 用 net11.0-android、iOS 用 net11.0-ios 正式发布链（iOS v1.1）。Windows 需 VS Build Tools（C++ 桌面工作负载）的链接器，Linux 需 clang，macOS 需 Xcode CLT，Android 需 Android SDK/JDK；Avalonia 移动端依赖 .NET 11 移动工作负载，CI 固定版本。
- **交付形态**：服务端/CLI 为 NativeAOT 的 tsubasa-sharp 可执行文件（server/bench/doctor/status 子命令）；桌面 GUI 为 Avalonia 自包含包（AOT 或 CoreCLR/JIT，含所需运行库），不要求目标机另装 .NET 运行时；Android APK 使用 .NET 11 Android 发布链。版本、RID、构建提交和运行时形态（NativeAOT/CoreCLR）可由 --version --json 查询。
- **AOT 验证**：对选择 NativeAOT 的 RID 验证 Avalonia 渲染、字体、本地化资源、JSON 源生成、加密库与平台绑定；对选择 CoreCLR 的 RID 用相同清单做 Release 冒烟。不同运行时/AOT 形态的启动、CPU、内存与吞吐分列，不混报；不得把 Debug 结果当发布结果。

### 5.4 密码学库策略

- .NET 11 内建：AesGcm、HKDF、HMACSHA256、SHA256、RandomNumberGenerator、MLKem，以及新的 X25519DiffieHellman；在 NativeAOT（服务端/选择 AOT 的客户端）与 CoreCLR（未选 AOT 的客户端/移动）两种形态下均需做 KAT 与性能验证。.NET 11 的复合 ML-KEM/HPKE API 仍为实验性，不进入 v1.0 依赖。
- Argon2id 未内建：优先选经过审计、持续维护、可 AOT 的托管库（候选 Konscious.Security.Cryptography.Argon2；或 libsodium 的受控绑定）。若 .NET 11 内建 X25519 在某个目标 RID 上不可用或达不到性能门槛，备份候选 BouncyCastle 的 X25519；选择在 M0 ADR 里记录版本、许可证、KAT 与每连接成本。AES-GCM 的批量/多缓冲实现优先使用经审的库，只有性能闸门要求时才写与内建逐字节对拍的 SIMD 后端。
- 不自写曲线/口令哈希/AEAD 原语。只有“与内建逐字节对拍并带完整测试向量的 SIMD 加速实现”才允许进入热路径；任何优化都不得改算法、参数与线格式。
- Argon2id 只在加载配置/设定口令时派生 PSK（服务端每个口令一次），握手使用已派生的 PSK；不进入逐包或每次握手路径。单次 64 MiB 是配置期成本；多口令/启动时的派生要排队限流，匿名探测不触发 Argon2id。
- 客户端凭据不以明文进入配置界面/日志。配置备份默认加密并提示包含连接口令；提供“不含秘密的导出”用于排错。

### 5.5 平台层与 TUN/网络栈

| 平台 | 需要的系统能力 | 实现方式 | 边界/风险 |
|---|---|---|---|
| Linux | UDP socket；raw socket（fake-TCP）；nftables；TUN；路由/DNS；系统代理 | P/Invoke libc（sendmmsg/recvmmsg/recvfrom/sendto）；/dev/net/tun；netlink 配置路由与策略路由；带注释的 nftables 规则；systemd 服务与 helper；X11/Wayland 下的桌面设置 | 需要 root 或 CAP_NET_RAW/CAP_NET_ADMIN；规则/路由/DNS 必须退出或崩溃后恢复；不碰其它端口；不假定所有桌面的系统代理接口一致 |
| Windows | fake-TCP；TUN；服务；IPC；系统代理；路由/DNS | WinDivert DLL/驱动（P/Invoke 批量 API）；Wintun 或等价 TUN 驱动（M0 ADR 确定签名/许可方案）；SCM 服务、named pipe；WinINet/注册表仅改当前用户系统代理 | 需管理员安装驱动/服务；杀毒/驱动签名；fake-TCP 与 TUN 可能同时捕获，需明确包分类与防回环；卸载恢复代理/路由 |
| macOS | TUN；路由/DNS；系统代理；helper | utun + launchd 特权助手；SystemConfiguration/scutil/networksetup；Avalonia 原生菜单/托盘 | 不提供 fake-TCP；签名/公证；特权助手需最小权限与卸载；App Store 的 Network Extension 路线后置 |
| Android | VpnService TUN、路由、DNS、按应用；前台服务；系统 VPN 权限 | .NET for Android 绑定；VpnService.Builder.addAddress/addRoute/addDns/addAllowedApplication/addDisallowedApplication；VpnService.protect 保护隧道和直连 socket；前台通知与连接生命周期 | 非 root 无 raw socket → 仅 UDP 载体；用户拒绝 VPN 权限/撤销/后台限制必须有清晰状态；系统可能杀服务；不伪造连接状态 |
| iOS（v1.1） | NEPacketTunnelProvider；IPv4/IPv6 设置；DNS；Keychain/App Group；NETunnelProviderSession | .NET for iOS 绑定；Packet Tunnel extension 独立进程与宿主 App 通信 | 需付费开发者、Network Extension 资质、Xcode/真机；扩展内存限制；不含 fake-TCP；v1.0 不承诺 |

平台代码集中在 TsubasaSharp.Platform.* 与对应的 App 宿主；Core/Obfuscation/Client/Server 不出现 DllImport 或 OS 条件编译。目标是不写原生业务代码：VpnService/NetworkExtension 的入口也优先用 C# 绑定实现；系统必需的 manifest/plist/entitlement 是声明式配置，不算业务代码。若某平台只能通过极小的原生 stub 进入系统扩展，必须单独 ADR、最小化、只做桥接，不把 DNS/路由/引擎逻辑下沉到 Swift/Kotlin/C++。

**网络栈策略：不把“通用 TCP/IP 栈”作为随意重写对象。** Client.Net 定义唯一的 TUN 数据包入口、ICMP/UDP/TCP 报头解析、流五元组、DNS 对象与 ITcpTerminator 边界；DNS、分流、NAT、fake-IP、流量测量由本项目实现。TCP 终止优先评估可替换的 C# 用户态栈作为外部依赖：**VpnHood.Net.TcpStack** 是纯 C# 的先例（NuGet 最新包 9.x 目标 net11.0；声明 net10.0 的可见版本为 8.2.853，LGPL-2.1-only；只评估依赖，不复制源码，不引入其 VPN/Quic/Tunnel 引擎）。M0 必须完成以下 TUN-stack ADR：AOT/裁剪、Windows/Linux/Android 真机、峰值内存、稳定性/重传/窗口、许可证与长期维护。若候选不满足，转为自研最小 TCP 终止栈（IPv4/IPv6、TCP 状态机、窗口/重传、SACK/时间戳可分期），该工作量独立计入 M7/M8，不用“以后优化”掩盖；不引入 Go/gVisor/lwIP/C++ 网络栈。

**诱饵 TCP 栈**（仅在未认证 fake-TCP 的 look-site 路径使用）与上面的用户态 TCP 终止栈是不同的组件：前者实现 SYN/SYN-ACK、序列号与 ACK、窗口、重传/RTO、乱序缓冲、FIN/RST，只服务抗探测；后者服务真实应用连接，追求正确性与吞吐。两者可共享底层包解析/校验和工具，不允许互相偷换语义。

### 5.6 GC、内存与尾延迟

- 热路径零堆分配是第一道防线；其次用有界池和每核缓冲区，避免 LOH 与无界积累；GC 模式（工作站/服务器，按选定发布形态）由 M0 实测决定，NativeAOT 与 CoreCLR 的暂停/内存分列。.NET 11 的写屏障、依赖句柄 aging 等只在 profile 指向对应成本时评估，主线仍是消除逐包分配。
- 生命周期对象（配置、会话表、日志）可以分配，但不允许从 RX 线程的每包路径进入 GC。
- 基准记录 p50/p99/p99.9 端到端延迟、GC 次数/暂停、RSS、每核吞吐；任何“高吞吐但无界内存”的方案不算通过。
- 客户端 UI 进程与引擎服务在桌面分开；移动端同一进程也必须把 UI 调度与数据面线程分开，UI 刷新不等待数据面锁，数据面不调用 UI 线程。控制面可评估启用 .NET 11 Runtime Async（§5.8），数据面核心不使用 async/Task/await。

### 5.7 M0 闸门与退路

> 实施状态（2026-12-24）：见 §0.1。原始门槛保持不变；G0 尚未全部通过，M1 首个切片已在负责人指示下交付。

在 M0 用最短真实代码路径做三组 PoC：**(a) C# 热路径**（UDP 批量收发 + AES-GCM + FEC 条带 + fake-TCP 批量循环）；**(b) Avalonia 共享 UI 外壳**（桌面三端与 Android 构建、启动、主题/导航/状态页空壳）；**(c) TUN 栈**（至少一个桌面平台从 TUN 读 IP 包，经候选 ITcpTerminator 形成 Stream，完成握手与回显，并记录选型 ADR）。不使用 JIT 结果代替发布结果。

**G0（全部满足才进入 M1）：**
- 桌面三端与 Android 均能发布并启动 Avalonia 12 外壳（Android 用模拟器或真机）；记录启动时间、包体与所需 runtime；不要求移动端 NativeAOT。桌面客户端每 RID 的 NativeAOT 与 CoreCLR 候选至少成功构建一种并按 §5.3 记录选定形态，选定形态必须可 Release 启动并完成一次数据面 smoke。
- 单核、同一台机器、同一测试脚本下，C# 的加密+FEC 合成热循环吞吐/核达到 Go 上游同场景的 ≥110%（G0 最低线，不得按 90% 旧线验收）；同一代码分别记录 NativeAOT 与 CoreCLR 两种形态的结果，服务端 AOT 与准备交付的客户端形态均需过关。批量 I/O 的每秒包数明显高于逐包 syscall 版本（目标：在合成流上把系统调用开销降到可忽略）。
- TUN 阅读/写入/包解析正确，候选 TCP 栈或最小验证路径能完成一次真实 TCP Stream；ADR 有明确选择与未决风险。
- 稳态逐包堆分配为 0；满载 10 分钟无无界内存增长。
- 关键基准可一键复现，记录硬件、OS、.NET 版本与提交哈希。

若热路径 G0 失败：不得立刻换语言或调低门槛。先按 §5.8 逐项定位、复测并公开数据（同代码 .NET 10 对照只用于归因，不能替代端到端 A/B）；穷尽 C#/.NET 11 的算法与运行时优化仍达不到最低线时，才停实现、重新开语言选型评审并提交带数据的 ADR；唯一允许的备选是 Rust（仍满足“不用 Go/C++”），需负责人确认。若只是 Avalonia 在某个移动平台不达标，回到本节的候选表重新评估该平台的官方 MAUI/Blazor 壳（共享状态契约），不因此改变协议语言或全盘推翻客户端；若只是客户端某一运行时形态不达标，可按 §5.3 选择另一种已实测形态，但服务端 AOT 与任一承诺交付的客户端形态都不得带病放行。若 TUN 候选栈不达标，按 §5.5 转自研最小栈并重估，不降低 TUN/DNS/分流为可选项。


### 5.8 算法与 .NET 11 深度性能优化（v0.4 新增）

**先承认对手已经很强，再谈超越。** 上游不是朴素 Go 实现：它已有手写的 VAES/VPCLMULQDQ/AVX-512 AES-GCM 后端、GFNI/AVX2/SSSE3/NEON 及 Apple AMX 的 GF(256) FEC 内核、自适应条带冗余与 HARQ、丢包窗口探测、pacing 和多流复用的 streams。上游 README 甚至给出了逐 CPU 的 1 GB 加密+编码 CPU 秒表，最好的行来自带 VAES/GFNI 的机器。因此“C# 自动向量化”“换成 .NET 11 就更快”都不算论证；本节的每项都是**待 profile 验证的假设**，按 §10.2 对上游同场 A/B，没有可归因的收益就不进主线。目标门槛不是对结果的预支：若实测最高只到 100%，就如实报告并延期优化，不能把 110% 改小或拿饱和线冒充。

**优化分两档报告。** A 档“互操作基线模式”只启用上游也理解的 v2 能力；它先证明语言实现、内存模型和算法本身比上游快。B 档“优化模式”仅在双方 capability 协商后开启，对上游自动回退 A 档，两档都保留 look/FEC/pacing/重排与默认参数。任何改动不得改变密码学算法、密钥派生、nonce、帧编号、FEC 的 GF(256) 关系或现有字段语义；先用上游二进制做双向 oracle。

**O1 所有权与复制预算。** 每个数据包从池化 slab 出生，按阶段移交所有权（RX → 解密 → 重排/FEC → streams 消费），非必要不跨缓冲复制。数据包头、正文、AEAD tag、FEC 条带用分散/聚集描述处理；加密和编码尽量原地完成，只在协议要求独立 tag/修复包时分配。TCP 的 TUN 读入、用户态栈、streams 分片之间同样记录复制次数。验收不是“用了 Span”而是每个交付字节的 memcpy 次数、缓存未命中与 CPU/GB 下降；每核池、伪共享和生命周期用反汇编与周期计数检查。

**O2 批量密码学与编解码。** 先以 .NET 11 AesGcm 建基准，把独立数据包的 open/seal 暴露为批接口，摊薄调用与密钥扩展成本；在 CPU 支持时用 VAES/VPCLMULQDQ 的 256/512 位多缓冲实现（ARM64 用 AES/PMULL），逐块与内建结果和上游 KAT 对拍。批量封装只是调度，不新造 AEAD。FEC 保持 GF(256) 线性码与相同修复包，优化源缓冲视图、校验矩阵计算方案、解码早停与同代/跨代批量编码；解码热点先用 profile 证明是算术、缓存还是分支，再决定是否重写内核及使用 AVX-512/AVX2/SSSE3/NEON。批的边界不拖过必须立即发送的 deadline，批处理延迟计入 p99。

**O3 FEC、HARQ 与发送调度策略。** 不靠“少发修复包/少加密”赢得参数；对相同的修复率、交付率和 p99 约束比较线上字节。候选实验：对条带损失估计和冗余预算采用更平滑的在线估计（分突发/短窗与长窗，显式计入尾延迟），在 HARQ 已存在的前提下改进请求合并、重发抑制与源缓冲回收，避免同一损失重复修复；为多个独立流做公平的发送调度（按字节计费和 deadline，而非连接数），把 pacing 的定时唤醒合并到批量发送。先在上游默认参数上测出哪一项有浪费，再改算法；改变控制行为的实验都需对照 G1/G3、公平性和竞争流量，不改变 FEC 线格式。

**O4 内核 I/O 与零系统调用放大。** 这是 fake-TCP 追平 UDP 的关键，也可能降低 UDP 的每包成本。Linux 先做 sendmmsg/recvmmsg 的批量 UDP/fake-TCP，再评估 io_uring 多发射收发、固定/提供缓冲区和注册文件（通过 liburing 的 P/Invoke 或直接 syscall；seccomp/旧内核失败自动回退），以及 AF_PACKET TPACKET_V3 RX/TX ring 与 PACKET_VNET_HDR 的 GSO/GRO，让多条 TCP 段进一次调用。Windows 用 WinDivert 批 API、Winsock Registered I/O 或 overlapped 路径减少逐段调用；Android 用 VpnService 原生 fd 批读并避免逐包过 JNI。每种路径保留纯 syscall 回退，特征探测与错误可见；不假定内核/云厂商允许 ring 或 io_uring。

**O5 深挖 .NET 11（每项都要反汇编/计数器/端到端证据）。**
- **分层编译与动态 PGO**：保持 .NET 11 默认的分层/JIT 配置先测，用热点 profile 决定是否冷启动去优化；CoreCLR 客户端与 NativeAOT 服务端分列。不靠关闭安全缓解或异常的全 JIT 开关换分。
- **去虚、内联与边界消除**：后端选择用静态泛型特化/具体类型而非每包虚调用；数据面用 struct 枚举器与 ref struct，手动内联只给反汇编证明有收益的热函数，不用过度内联污染 icache。逐包边界检查能由局部范围证明的位置调整代码形状，保留可读性和 fuzz 测试，不用 Unsafe 绕过安全来跑分。
- **SIMD 与平台特征**：用 Vector128/256/512 与新 portable lane API，硬件内建 AES/CLMUL/GFNI 做运行时探测、静态泛型分派；x64 最低 x86-64-v2（R2R 目标 v3），不能硬编码 AVX-512。CPU 无相应特征走托管/表回退，功能结果一致；反汇编确认 JIT 没有把热循环降级。
- **Runtime Async（仅在控制面试验）**：候选在服务端/客户端控制面项目设置 <Features>runtime-async=on</Features>，只改配置加载、IPC、DNS/订阅、HTTP 控制等真实异步 I/O；用 BenchmarkDotNet/分配计数器对照普通 Task，测取消、异常与 NativeAOT 正常。目标不是把所有方法改 async；逐包路径零 async/Task 的纪律不变，若实测无赢或破坏 AOT 就关掉，不进入数据面。
- **库与密码 API**：采用 .NET 11 X25519DiffieHellman、AesGcm、MLKem 的受审路径；把手握的一次性开销与每包热路径分开测。实验性复合 ML-KEM/HPKE API 不进 v1.0；第三方 SIMD 库按许可证、维护、AOT 和 KAT 选。
- **GC/发布形态**：仅调有证据的开关：工作站/服务器 GC、GC 启动参数、R2R 与 dynamic PGO、NativeAOT 的 UseOptimizedPublish（opt-in）、裁剪/大小选项。先比 AOT/CoreCLR 的 RSS、暂停、启动和吞吐，再选每个 RID 的默认；AOT 只是省 JIT/启动的一个选项，不是性能正确性的前提。

**O6 客户端 TUN 与观测开销。** 客户端只有在同设备、同节点、同链路下不拖累载体才有意义：批读 TUN、用户态 TCP 栈到 streams 的缓冲区复用、Windows 用 overlapped/RIO、Android 少一次 fd 拷贝，一包最多跨必要边界一次；UI/日志/DNS 快照走有界聚合，不能在数据面线程上格式化、加锁或等 GC。G13（TUN ≥ SOCKS 90%）只是底线，端到端仍须达到 G1/G3 的超越门槛。TUN 栈依赖（§5.5）自身的 CPU/GB 也要计入。

**O7 优化治理与停止条件。** 每项优化建一条 docs/dev/optimize/ 记录：假设、改动、热路径证据（perf/ETW/反汇编/硬件计数器）、同机交替 A/B 至少 3 次中位数、对 p99/RSS/GC/丢包率/线上字节的影响、回滚提交。只接受可重复收益；p99、内存或抗检测退化不得被 p50 掩盖。M0 先验证 O1/O2/O4/O5 是否能让合成热循环达到 110%，M2/M3/M5 达到数据面 G1–G4；不达标按 §5.7 先穷尽优化再评审，不伪造结果。可行项才进里程碑，估计收益与实测分开写。

## 6. 系统架构与客户端设计

### 6.1 一个核心、两种宿主、五个平台壳

~~~text
                         +-------------------------------+
                         |   TsubasaSharp.App.Avalonia   |  同一套 C#/XAML 页面与设计系统
                         |  桌面壳 / Android 壳（iOS v1.1）  |
                         +---------------+---------------+
                                         | 绑定 Client.Contracts（命令 / 快照 / 事件）
                         +---------------+---------------+
                         |  TsubasaSharp.Presentation    |  ViewModel、导航、状态归并、本地化
                         +---------------+---------------+
     本机进程内（移动、系统代理）                 |  受 ACL 保护的本地 IPC（桌面 TUN）
+--------------------------------+      +------------------------------------+
|      TsubasaSharp.Client       |      | 桌面 Helper / Service（特权最小集）    |
| Client.Net：TUN、DNS、分流、流   |      | 打开 TUN/raw、应用路由与 DNS、回滚     |
| 出站适配                       |      | 以库方式承载同一 Client 引擎         |
+--------------------------------+      +------------------------------------+
               | 同一套实现                                 |
+--------------------------------v--------------------------------+
| Core / Crypto / Obfuscation / Carriers.Udp / Carriers.FakeTcp |
| Server（仅服务端角色，不进移动客户端）                             |
+---------------------------------------------------------------+
~~~

仓库建议（M0 先建最小的真实项目，不一次性铺满空项目）：

| 项目/目录 | 职责 | 约束 |
|---|---|---|
| src/TsubasaSharp.Core | 基本类型、配置模型、错误、时间、能力位、日志接口 | 无平台依赖、无 UI 依赖 |
| src/TsubasaSharp.Crypto、.Obfuscation | 密码学原语封装、KDF、AEAD 密钥环、look 模板、padding | 纯计算；KAT 与基准独立项目 |
| src/TsubasaSharp.Carriers.Udp、.FakeTcp | 两条载体的收发、批量 I/O、重排/探测报告适配、auto 判定 | 对 Client 暴露统一 Carrier 接口；UDP 内部独享 FEC 优化 |
| src/TsubasaSharp.Client | 节点/会话、streams、自动载体选择、延迟测试；Client.Net（TUN 包管线、NAT、DNS、规则） | 不含 Avalonia、不调用系统特权 API；平台能力经接口注入 |
| src/TsubasaSharp.Server | 服务端监听、协议、streams、诱饵栈、look-site 探测 | 只面向 Linux 服务端；与 Client 共用协议库 |
| src/TsubasaSharp.Client.Contracts | 运行快照、命令、错误码、配置视图；源生成 JSON | 版本化、平台中立、可测试；不含密钥明文 |
| src/TsubasaSharp.Presentation | 页面 ViewModel、导航、状态存储、轮询节流、中英文资源 | 不引用 Avalonia、不直接引用引擎；在测试里可独立驱动 |
| src/TsubasaSharp.App.Avalonia | XAML 页面、主题、控件模板、桌面/移动布局、平台壳入口 | 视图只调用 Presentation/Contracts；不碰 socket |
| src/TsubasaSharp.Platform.* | 桌面 Helper、Wintun/WinDivert/nft/TUN 适配、Android VpnService、iOS v1.1 扩展 | 最小特权；业务逻辑不写在平台适配器 |
| src/TsubasaSharp.Cli | tsubasa-sharp server/bench/doctor/status 等命令 | 与服务端/核心共用代码；不复制一份脚本实现 |
| tests/、tools/、packaging/ | 单测/互操作/基准/打包；模板与规则数据生成器 | tools 可独立于产品代码；数据生成可复现 |

- 服务端与桌面/Android 共用 Core、Crypto、协议与载体代码，但 Server 不进移动包；客户端也不打进服务端。
- 桌面普通模式（仅系统代理）可在 UI 进程内跑引擎；TUN 模式由 Helper 持有 TUN/raw 并运行引擎。两个宿主互斥，任一时刻只有一个引擎拥有网络状态，避免双监听、重复路由和指标翻倍。移动端在一个 App 进程内运行引擎与 UI，但 UI 与数据面线程隔离。
- 桌面 Helper 原则：最小权限、只暴露窄接口（启动/停止/重载已验证配置、查询状态、打开少量诊断），不提供任意命令执行、任意路由脚本或任意文件读写；IPC 端点只允许当前登录用户访问（命名管道 ACL、UDS 0600、macOS 授权）；UI 不能直接获得 root/LocalSystem 的 shell。高风险操作（安装/卸载服务、强制恢复系统网络）均要显式确认。没有 Helper 时，用户仍能使用不需要特权的系统代理模式；TUN 开关显示不可用与原因，而不是静默降级。

### 6.2 配置、状态与本地控制契约

- **配置格式**：Tsubasa-Sharp 自有的版本化 JSON（源生成序列化），不是 Clash YAML，也不尝试加载 Mihomo/sing-box 配置。配置由 Profile（节点、代理组、规则、DNS、TUN/捕获偏好、日志偏好）组成；运行模式（Rule/Global/Direct）、TUN/系统代理开关等是运行状态，不是每份 Profile 的硬编码。这是 v1.0 的范围；跨格式转换器、远程订阅、脚本覆写不承诺。
- **凭据分离**：Profile 文件只保存凭据引用，口令/PSK 进入系统安全存储（§4.2）；分享 URI 必须内嵌连接所必需的口令，因此显式提示秘密性，不自动进剪贴板历史。服务端 setup 生成分享 URI/二维码；客户端 v1.0 支持粘贴 URI 和导入本地文件（QR 扫码列为 M9 增强，不阻塞 v1.0）。
- **Profile 操作**：导入、验证、切换、复制、重命名、导出（默认去掉秘密），编辑高级规则/DNS 时先验证再应用；验证失败保留上一份运行配置并展示具体行/字段。M6 先保证节点、规则、DNS 三个核心区块可读写，高级字段不要求一次性全 UI 化。
- **命令/事件**：命令 Start、Stop、Restart、ApplyProfile(generation)、SetMode(Rule/Global/Direct)、SetCapture(Off/SystemProxy/TUN)、SelectProxy(group,node)、TestLatency、CloseConnection、FlushDns、ClearLogs、ReloadRules 等。快照包含：引擎状态与错误、当前配置 generation、捕获方式、当前模式/组/节点、载体状态、网络与 DNS/TUN 健康、最近速率点。事件带 generation 和序号；UI 丢弃过期快照；命令幂等，失败返回稳定错误码与用户可读说明。运行控制协议与隧道 wire protocol 无关，只在本机。
- **刷新与存储**：运行指标在引擎内按固定间隔聚合，Presentation 以 1–2 Hz 更新；窗口隐藏/应用退后台停止图表采样但仍保持连接；日志有环形上限，导出前按关键字/字段脱敏。用户设置、Profile 与本地备份保留在本机；无遥测、无默认云同步。v1.0 提供本地加密备份/恢复（含秘密时必须设口令），WebDAV/云同步不做。
- **并发与资源**：最大连接数、DNS 缓存条数、日志条数、每连接缓冲、UDP NAT 会话均有显式上限与淘汰策略；达到上限时新连接得到明确失败并计入 UI 诊断，不静默丢包到无界内存。关闭连接只清该应用五元组，不借口清掉 DNS 映射，等引用释放与宽限期后再回收 fake-IP。

### 6.3 客户端：共享的 Tsubasa-Sharp 界面，而不是 FlClash 皮肤

**设计目标。** 打开应用第一屏就能回答四个问题：现在是否在代理、流量走哪条载体、当前用哪个节点/规则模式、有没有异常。延续 FlClash 那种“状态优先、卡片分区、桌面侧栏/手机底栏”的信息层级，但所有页面、视觉、文案、控件和品牌均为 Tsubasa-Sharp 自有实现；不复制 FlClash 的 Flutter 代码、GPL 资源、图标、截图或品牌。视觉定位是“安静的工具”：中性色背景与分层卡片、一个主强调色、清楚的状态与数据，不用夸张渐变、动效或营销式首页。

**信息架构（v1.0）：**

| 导航 | 桌面（左侧栏） | Android（底部导航 + 页面内入口） |
|---|---|---|
| 仪表盘 | 状态主卡、Rule/Global/Direct 分段、系统代理/TUN 开关、上下行速率与总量、最近连接/命中规则 | 同一主卡与分段；系统代理能力不显示；TUN 即 VpnService 授权 |
| 节点/代理 | 节点列表、代理组、当前选择、延迟、TestLatency；只展示 Tsubasa-Sharp 节点 | 同一数据与交互，触屏行高与底部弹层 |
| 配置 | 本地 Profile 列表、导入 URI/文件、验证、编辑规则/DNS、导出；分享 URI 的二维码由服务端生成 | 同左，URI 粘贴优先，文件从系统选择器打开 |
| 连接 | 实时连接列表：进程/应用、目标、规则与命中、节点、载体、上下行、时长、关闭；可按目标/规则筛选、按流量/时长排序 | 归入 Tools；显示目标、规则、流量，按应用/进程列在权限允许时显示 |
| Tools / 设置 | 左侧栏另列 DNS、日志、设置；规则、DNS、分流与日志按页直达；托盘、快捷键、自启在设置 | 底栏 Tools 内分组进入连接、DNS、日志、规则、设置；受 Android 生命周期约束 |

- **仪表盘主卡**：大号主开关（启动/停止）、清晰状态词、当前 Profile、规则模式分段、TUN/系统代理两个互斥开关与权限提示、载体状态徽标（UDP / fake-TCP / 正在切换 / 不可用）、节点和延迟、上下行速率图（有界滚动窗口，隐藏后暂停）、当前请求数/连接数。连接状态与“TUN 已授权”分开显示；禁止只用颜色表达。
- **节点页**：组选择（手动选择组、延迟优选组、回退组三类中的 v1.0 范围）、节点卡片、延迟历史/最近一次测试、当前出口。延迟测试必须受超时、并发上限与取消控制，不阻塞数据面；不可用节点只显示超时，不显示误导性的 0 ms。
- **配置页**：Profile 卡片、当前应用勾选、导入错误定位到字段/行、秘密保护。高级规则/ DNS 使用带语法提示的文本编辑器 + “验证后应用”；第一版不追求拖拽式规则构建器。切换配置时明确是否重启引擎；无可验证配置不出现在可启动状态。
- **连接页**：虚拟化列表 + 搜索；展示每条流的规则命中与最终出站，用于解释“为什么这个站点被代理/直连”；关闭连接只对新建连接生效（不等价于封禁域名）。不实现 MITM 抓包、不展示明文内容。
- **日志/DNS 页**：级别和关键字过滤、暂停跟随、复制脱敏后文本；DNS 显示时间、类型、域名、返回、来源（fake-IP/缓存/直连上游/经隧道上游）和是否被阻断。敏感域名只留本机，默认不写磁盘，退出即清空或按用户选择的环形上限保存。
- **设置**：语言（简体中文/English）、主题（跟随系统/亮/暗）、强调色、启动行为；桌面另有托盘、快捷键（启动/停止、切换模式）、开机自启；Android 有系统 VPN 授权、按应用分流、后台/电池说明、快捷开关（若平台工作量超期，快捷磁贴列 v1.1，不阻塞其他功能）。Android TV 不承诺。
- **设计系统**：8 px 间距基线、中性表面 3 级层次、自定义圆角卡片（常规卡、内嵌行、对话框不同圆角层级，不靠一刀切的 24 px 圆角）；Windows/macOS/Linux/Android 使用系统字体与适当回退（CJK 字体必须随包或经可行方案明确确保显示），数字用等宽/表格数字避免跳动。强调色由品牌基色或用户选择生成亮/暗两套调色板并校验对比度；不宣称复制 FlClash 的 Material You/Apple 全套动效。桌面内容区自适应宽度，窄窗自动收拢侧栏；手机底部导航、单手可达的主操作、安全区内边距。动效只用于状态切换和导航，支持减少动态效果；对比度、焦点环、屏幕阅读器标签、字号缩放和 44 px 以上触控目标纳入 G14。
- **状态与错误空态**：未配置（引导导入分享 URI/文件）、权限被拒（说明怎么授权/为何需要）、UDP/网络不可用（解释运营商可能封 UDP；桌面可试 fake-TCP；Android 只能告知无可用载体，不假装已切换）、Helper 未安装、配置无效、DNS 失败、连接切换中。每页有空态，不出现“绿色=一切正常”的假象。首次启动不自动接管系统网络；用户看到说明并明确打开 TUN 后才触发权限申请。
- **本地化**：界面与错误文案从第一天走 zh-CN/en-US 资源，不在 ViewModel/引擎中拼 UI 文案；错误码稳定，日志可英文检索。用户文档双语；设计稿标注和开发文档仅中文。UI 文本切换不重启引擎。

### 6.4 TUN 数据面：全局接管，但不能形成回环

**单向不绕过的管线：**

~~~text
平台 TUN → IPv4/IPv6 头解析（校验和、分片边界）
  → 连接跟踪/五元组 → DNS 判定（53 或发往内部 DNS 地址）
  → 目标还原（fake-IP → 域名；可选 TLS SNI/HTTP Host 嗅探）→ 规则与出站选择
  → [TCP] 受控缓冲 → ITcpTerminator（C# 用户态栈）→ streams → carrier
    [UDP] 会话 NAT → 代理数据报（经 carrier）或受保护的直连 socket
    [直连 TCP] 受保护的物理 socket；[阻断] 关闭或返回不可达
  ← 返回 IP 包 → 写回 TUN
~~~

- 平台适配只负责创建接口、写 IP 包与配置路由，不做规则、不解析 DNS。Client.Net 是平台无关的；协议/载体只看套接字或流，不知道 TUN 的存在。TCP 经用户态终止后与本机 socks 模式的 Client streams 是同一条实现，不为 TUN 另写一套协议。
- **默认路由与回环保护**：TUN 拥有 IPv4 默认路由和系统 DNS（在平台允许时）；引擎自己的载体 UDP socket、fake-TCP raw 套接字、直连出站 socket、控制通道与 bootstrap DNS 必须绕过 TUN（Linux fwmark/策略路由或绑定物理接口；Windows 绑定接口/路由；macOS 相应路由绑定；Android VpnService.protect）。平台的“保护”是启动成功条件，漏掉任何一条出站路径都算阻断性缺陷（G12）。不对 CDN/本机回环/控制面流量做代理。
- **IPv6 默认关闭**：不分配 IPv6 地址、不发布 v6 路由或 DNS；解析侧过滤 AAAA 或使 AAAA 查询得到非肯定答案；TUN 如收到 v6 包则丢弃并计入原因，避免被内核/系统绕过泄露。用户显式启用 IPv6 的能力不在 v1.0（作为后续，不在文档里写“已支持”）。
- **进程标识**：桌面按 PROCESS-NAME/进程路径规则为 best-effort，受权限与短连接竞争影响，读不到就标未知、不误判成直连；Android 按应用用 VpnService 的允许/排除列表处理，排除的应用本来就不进 TUN，UI 要说明其流量不受管。iOS 无按应用分流。
- **资源与正确性**：用户态 TCP 栈负责校验、重组、窗口/重传、乱序、SACK/时间戳（按 M0 ADR 范围分期）、FIN/RST/半关闭；UDP NAT 保留报文边界并按五元组过期；TCP 流有背压、批量读/写、窗口自适应，不把每个段变成 UI 事件。ICMP 不代理；可本地返回不可达或丢弃，不宣称 ping 可穿隧道。TUN 分包/重组、超大包、畸形头均须模糊测试/性质测试。

### 6.5 DNS：解析、分流与防泄漏

- **两类解析目的**：为分流判断/直连寻找地址，以及为经代理的目标确定出口。客户端内置 DNS 调度器（Client.Net）：接受 TUN 劫持的 UDP/TCP 53，公开内部 DoH/DoT 入口只在本机/TUN 内；支持上游 UDP/TCP 53、DoH、DoT，并优先通过受保护的物理 socket 或选中载体发送。响应缓存遵循 TTL，带负缓存/上限/淘汰；设置变更清空相关缓存。
- **fake-IP（TUN 默认）**：对代理流量返回 198.18.0.0/16 内分配的假地址（范围可配置、排除本网段冲突），暂不向真实上游解析；应用连接假地址时从映射恢复原始域名，按域名规则选路并交给对应出口。直连域名仍用真实解析。映射有 TTL/引用计数/上限，重启后不保证存活；短 TTL 与连接保留宽限期减少旧地址问题。无法映射的地址按真实 IP 处理，不能假定所有流量都是假地址。
- **real-IP 模式**：DNS 先按规则和 DNS 策略查真实 A/AAAA，再按域名+IP 规则路由；适用于需要真实地址的应用与排错，仍不得在代理不可用时把命中原定代理的连接改直连。v1.0 两种模式可选；fake-IP 为 TUN 默认。
- **DNS 分流**：DNS 策略和出站规则分开但相互引用：国内/直连域名用直连 DNS；需要代理的域名通过隧道内的 DoH/DoT（经 streams 的可靠连接）或有明确代理出口的 DNS 解析；DoH/DoT 目标域名本身若有循环依赖，必须先由 bootstrap 解析其解析器地址并 pin/校验，bootstrap 只用于明确标注的直连解析器/节点地址，不能成为泄漏路径。fallback 仅在配置允许的同安全等级 DNS 间进行；原来应经代理的 DNS 失败就返回失败/阻断，不无声回退到本地直连。hosts/静态记录优先并参与规则语义；hosts 的坏配置在应用前报错。
- **53 劫持范围**：TUN 中任何发往 53 端口的明文 DNS（无论系统设置用哪台 DNS）都进入内部解析器，防止应用绕过系统 DNS；对加密 DoH/DoT（443/853）不解密、不中间人，只能按连接规则路由或直连，因此文档必须明确“不能保证所有应用所有查询都不泄漏”，不能宣称拦截一切 DNS 泄漏。直接模式的 DNS 是用户明确选择，不算泄漏但要在 UI 标出。
- **运行细节**：并行查询可合并/取消但不阻塞事件循环；解析超时/重试有界；避免 CNAME 环与无限回指；查询日志只记元数据与结果摘要，普通日志不含完整 URL；clear DNS 同时清缓存与 fake-IP 映射（活跃连接允许完成后释放）；DNS 健康与“最近一次走代理解析失败”显示在仪表盘。

### 6.6 分流、规则与出站选择

- **三种模式**：Rule 按有序规则；Global 把未保护的代理流量送往当前节点/组；Direct 所有流量直连且不做隐藏。三者都是运行模式，不是三个 Profile。Global 仍不代理回环、链路本地、控制面与载体的自保护 socket；是否将私有网段送往代理由规则/实现明确标出，默认不送。切换模式不等价于关闭引擎或撤销 TUN。
- **规则语言（自有、文本可校验）**：DOMAIN、DOMAIN-SUFFIX、DOMAIN-KEYWORD、IP-CIDR（以及可选的 IP-CIDR6 留待 v6 支持）、DST-PORT、GEOIP、GEOSITE、RULE-SET、PROCESS-NAME（桌面）、MATCH；动作 PROXY(group)/DIRECT/REJECT。RULE-SET 在 v1.0 支持本地/内置数据集，远程更新与自动订阅放 v1.1。按书写顺序首个命中生效；MATCH 必须存在且最后。选项 no-resolve 明确限制不得为评估某条 IP 规则而提前触发 DNS；遇到无法判定的条件不假装匹配。规则解析器给出行列号错误，验证后原子替换。
- **匹配材料的获取顺序**：优先可信的原始域名（fake-IP 映射、DNS 查询上下文）；其次可选嗅探 TLS SNI/HTTP Host（只读元数据、不中间人，失败不算错）；再是真实目标 IP。IP 规则不强制解析域名到死；无可用材料时跳过并记入命中诊断。关掉嗅探仍能靠 fake-IP/真实 IP 规则工作。嗅探不用于绕过用户的规则，嗅探失败时按已有 IP 规则继续。
- **DNS 与规则的关系**：DNS 策略决定“怎么解析”，出站规则决定“怎么走”；域名的规则应尽量不依赖解析成功即可决定，避免为了挑出口而先泄漏查询。geo 数据集/规则集随包交付或本地导入时带来源、版本、哈希与许可证说明；更新走 TLS 下载并校验摘要，不执行脚本或规则文件里的代码。
- **出站实现**：Proxy → Client 的共享 streams/会话层（TCP）或 UDP 数据报路径；Direct → 绑定物理网络的受保护 socket，不被 TUN 再次捕获；Reject → TCP 关闭/拒绝、UDP 丢弃，不假装超时。组只在代理节点之间选择，DIRECT/REJECT 不是“节点”，不参与延迟排序。组类型 v1.0：manual（手选）、latency（定期/手动延迟测试后选最低）、fallback（首选失败才试下一个）；嵌套组不做。延迟测试经节点做有界请求，不能作为在线唯一判定。
- **规则命中与排错**：连接表保存命中规则 ID、匹配字段、组与节点、载体；未命中直到 MATCH 也解释清楚。提供“为什么走了这条”查看，不是只显示一个最终节点。Global/Direct 的命中显示为模式结果。所有规则/组/DNS 变更不能影响已建立连接的字节流一致性，仅对新连接（或明确的重载）生效。

### 6.7 生命周期、恢复与失效安全

- 启动顺序：验证配置/秘密 → 初始化载体 socket 并保护 → 初始化 DNS/规则/栈 → 创建 TUN 并安装路由/DNS → 健康检查 → 才进入 Running。任一步失败逆序清理并明确报错；不留下半接管状态。辅助服务在修改系统路由/DNS/代理前写恢复日志（当前设置+回滚信息），正常退出、异常退出后的下次启动、系统重启时都先检查并恢复陈旧项；Helper 被杀后 TUN 随句柄关闭，但路由/DNS/系统代理仍可能残留，doctor 能检测与修复。
- 捕获方式互斥：Off、系统代理（桌面）、TUN（桌面/移动）。系统代理只影响遵守代理设置的进程，不能承诺覆盖所有流量/DNS；UI 必须显示这一边界。TUN 是默认推荐的全局模式，因此适合大多数应用；系统代理是可选项。TUN 启用时，出站决定为代理的流量若载体不可用，只能失败/阻断（fail-closed），绝不自动直连；直连规则与直连 DNS 明确允许的流量不受影响。Direct 模式是用户主动选择，不标为故障。
- 状态机至少区分：Stopped、Starting、Running、SwitchingCarrier、Blocked（代理不可用但 TUN 仍按住流量）、Stopping、Error；Running 再分别带载体健康与最近丢包/RTT。自动载体切换是“新建流走备用载体”的会话动作，不重建 TUN；切换中不并发写同一路由，不清空全部连接。手动关闭/切换 Profile 才重建 TUN；崩溃恢复不算自动重建（交由用户确认/系统授权）。
- 移动生命周期：Android 通过 VpnService 授权建立 TUN；撤销 VPN 权限/系统停服务必须回 Stopped 并显示原因，不能在通知已消失时 UI 还显示 Connected；前台服务与常驻通知、Doze/省电导致的暂停由真机验收。iOS v1.1 用 Packet Tunnel extension 的启动/停止/重连回调；内存不足被系统终止后不得自动死循环重启。
- 数据统计：上下行按实际出站/返回字节统计，区分直连/代理与载体，指标仅本机；DNS 查询数/阻断数独立；速率图历史有界。应用退出/后台暂停 UI 采样不等于停止引擎。

## 7. China profile：面向中国大陆网络的默认开箱方案

### 7.1 交付形态

服务端安装完成即得到一份 china-server 配置和分享 URI/二维码；客户端导入 URI/文件后得到一份可编辑的 china-client Profile。Profile 是显式的配置内容（JSON 可审计），不是按 IP/GPS 自动判断位置；默认值可被用户改回，不暗换。第一次启动仍由用户明确开关代理与授予 TUN 权限，安装器不偷偷接管网络。默认服务端只开 Linux；服务端与客户端的最小运行要求见 §5.3/§9。

| 维度 | china-server 默认 | china-client 默认 |
|---|---|---|
| 传输 | transport=auto：监听 UDP 443 与 fake-TCP 443；streams 开 | Windows/Linux：carrier=auto（先 UDP，实测差再 fake-TCP）；macOS/Android：仅 UDP；iOS v1.1 仅 UDP |
| 连接与 FEC | v2 默认，streams 的连接窗口与 pacing；保留 FEC/重排/包长发现 | 新流走 streams；UDP 数据报走 FEC；不强行对所有 UDP 套可靠流 |
| 伪装 | UDP look=quic + -look-site；fake-TCP look=tls + 同一合格站点；模板与站点探测一致 | 跟服务端 URI 配置，不自行覆盖；look-site 不可达时 doctor 失败并拒绝裸启动 |
| 端口 | 443（UDP 与 fake-TCP 两个不同协议）；用户可改，防火墙仅开放选定端口 | 默认 443；look 遮蔽使用对应站点 |
| 多路径 | 关闭（v1.0）；仅 UDP 具备，后续实验 | 关闭 |
| 模式 | 不适用 | Rule；初始规则表见 §7.2 |
| 捕获 | 不适用 | TUN 为默认推荐；系统代理为桌面可选项；二者互斥 |
| DNS | 不适用 | TUN 默认 fake-IP；国内直连域名走直连 DNS，代理域名经隧道用加密 DNS 解析；不允许代理 DNS 失败后直连回退；53 端口统一劫持 |
| IPv6 | 不适用 | 默认关闭，不分配/不泄漏；收到 v6 包丢弃并记原因 |
| 口令 | setup 生成 ≥32 字节高熵随机口令，写入配置 0600 与服务安全存储 | 只存系统安全存储；日志/状态/崩溃报告不出现 |
| 日志/遥测 | 默认 info 级，不记录载荷与完整目标；无遥测 | 本地有界日志；无遥测；崩溃转储默认关 |
| 自动更新 | 二进制升级由用户触发，规则/数据有校验后更新 | 安装包由用户触发；规则/数据更新校验；不静默换核心 |

- 若自动探测找不到合格 look-site，setup 不生成“裸 look”默认配置；用户要么指定可用站点重新探测，要么明确选择 obfs 并接受其能力/风险（不是静默降级保底）。UDP 443 被封但 UDP 其他端口可达时，China profile 仍是同一方案、只改端口，不假装有额外协议；端口也可由用户换。
- 桌面 Windows/Linux 的 fake-TCP 需要管理员/特权 Helper（Windows 驱动/服务签名、Linux CAP_NET_RAW/CAP_NET_ADMIN）；未安装权限组件时，auto 的可见能力降为 UDP-only，并以文字说明“未安装 fake-TCP 权限组件”，不能显示“已支持自动备线”。Linux 可由官方安装脚本安装/卸载 Helper；Windows 安装包安装服务与驱动；macOS 无 fake-TCP。
- Android 只 UDP 是物理/权限边界：非 root 无 raw socket/无法阻止内核 RST；UI 只展示 UDP 状态，不提供 fake-TCP 开关。运营商封 UDP 时 Android 给出不可用诊断与建议换网络/端口或桌面端尝试，不提供慢速 TCP/TLS 兜底。iOS v1.1 同样只 UDP。

### 7.2 默认分流与 DNS 策略（客户端）

**Rule 模式按以下顺序评估（用户可编辑、可查看最终生效版本）：**

1. 系统自保护（不经代理）：回环、控制通道、载体自身、bootstrap/直连 DNS 的必需 socket 走保护旁路；这些是内部项，不占用户可删规则。
2. 直连本地网络：私有网段、链路本地、局域网主机名、用户显式添加的本地后缀；IPv6 默认整类禁用而非直连。进程排除（Android 的按应用排除）在进入规则前生效并单独标示。
3. 用户规则：Profile 中用户新增/修改的规则，按写入顺序。
4. 国内域名/IP 直连：内置 GEOSITE CN/相关国内域名与 GEOIP CN 的默认直连集合，数据来源与版本可见；命中即 DIRECT。把“国内”一刀切会误判 CDN/海外服务，因此这些是默认策略而非不可改结论。
5. 其余（MATCH）→ 默认代理组（初始只有一个节点，自动选中该节点；后续用户可加节点/组）。

- **不默认开启广告拦截、不可配置到把未知站点默认直连。** 未知域名走最终代理，避免“漏规则=漏隐私”。REJECT 仅由用户明确规则使用。
- DNS 分流与上面一致：国内域名用直连上游策略，其余经隧道内的加密 DNS 解析；fake-IP 只对最终会代理的域名分配（解析前可用域名规则预判的部分快速返回，无法预判时仍保证不把真实查询泄漏到直连上游）。节点地址与 bootstrap 解析器在 TUN 之前解析并 pin 到受保护路径；它们不经 fake-IP，也不使用“代理 DNS”。如果代理 DNS 不可用，应显示 DNS 失败/阻断，绝不回退到直接上游。DNS 策略的具体上游地址在 setup 时填写/选择，不硬编码某一家公共 DNS；模板可直接带一个已验证的默认值，用户可替换。
- 规则集/geo 数据在安装包中可离线使用；没有首次启动联网下载才能启动的依赖。数据更新不改变已启动会话的既有规则/连接，新会话/下一轮使用新版本，失败保留旧版本并报告。

### 7.3 “开箱即用”的验收定义

安装后不需要读源码或手写几十行配置即可完成：服务端一条命令安装/启动并输出可粘贴的分享信息；桌面客户端安装、导入、勾选 TUN、批准系统权限后完成一次 HTTPS 访问；Android 导入后批准 VPN 权限即可浏览；仪表盘真实显示载体/延迟/速率，断开后流量按系统状态处理。联网失败时给出可操作诊断（例：载体不可用 → 试端口/网络；DNS 失败 → 检查上游；权限被拒 → 如何授予；look-site 探测失败 → 重新选择），而不是只显示“未知错误”。

China profile 的验证必须用捕获/路由表检查（G12）：代理流量没有出现未预期的直连 DNS、没有从 TUN 泄漏；TUN 开但代理故障时目标连接被阻断；关闭后路由/DNS/系统代理恢复。上述是工程目标与验收标准，不是对“中国所有运营商、所有时段都能穿透”的保证。运营商规则会变，任何单一 UDP/fake-TCP 方案都可能被识别或封锁；协议边界详见 §4.4，移动端限制见 §3.4 与 §7.1。


## 8. 安装、升级、运维与文档

### 8.1 交付物

| 平台/角色 | v1.0 交付物 | 实现与说明 |
|---|---|---|
| Linux 服务端 | x64/arm64 tar.gz、install.sh、systemd unit、卸载脚本、校验清单 | NativeAOT 的 tsubasa-sharp 可执行文件；setup/doctor/status；不需要安装 GUI 或 .NET 运行时 |
| Windows x64 桌面 | 签名安装器与离线 zip：Avalonia GUI、CLI、Helper 服务、Wintun/WinDivert 组件 | 客户端按 §5.3 选定 NativeAOT 或 CoreCLR 发布形态；驱动按各自许可随包或由安装器安装；安装后可通过系统代理模式启动，TUN/fake-TCP 等特权能力明确征得同意 |
| macOS 15+ arm64 桌面 | 签名并公证的 .app + .pkg/.dmg、Helper 安装项、卸载脚本 | 客户端按 §5.3 选定 NativeAOT 或 CoreCLR 发布形态；GUI 仅 UDP 载体；TUN 经 utun；无 fake-TCP；不依赖 Mac App Store 扩展即可完成 v1.0 |
| Linux 桌面 x64/arm64 | .deb 与校验过的 tar.gz（Avalonia GUI、CLI、Helper、桌面入口） | 客户端按 §5.3 选定 NativeAOT 或 CoreCLR 发布形态；依赖声明齐全；Ubuntu 24.04+/Debian 13+ 为验收基线，其它发行版可按文档从源码构建，不等于已验收 |
| Android 12+ arm64-v8a | 签名 APK（标准 .NET 11 Android 发布链；包含所需 runtime） | GUI+VpnService；UDP 载体；按应用分流；v1.0 不依赖 Google Play 上架，侧载安装文档；无 fake-TCP |
| iOS 18+ arm64 | v1.1：签名/可安装的 App + Network Extension 包；TestFlight/Ad Hoc 方式 | 需 Apple 开发者账号、Network Extension 资格、Xcode 与真机；v1.0 发布不以此为前提，未满足条件时不给出日期承诺 |
| 所有发布物 | SHA-256 清单、版本/提交、SBOM、第三方声明、用户文档与基准证据 | 开发构建可以未签名；对外发布必须通过签名/公证/Android 签名钥匙校验，证书不入库 |

- 桌面 GUI 与 Helper/服务使用同一版本的构建；不允许 GUI 更新了而 Helper 仍是旧协议。服务端与协议核心同版本发布，但允许用户只升级一端并由 capability 协商降级不支持的新功能（不破坏 v2 基础会话）。
- Windows Authenticode 与驱动签名、macOS Developer ID 与公证、Android 签名是 M8 的发布工程项；证书/资质缺失是明确的外部阻塞，测试签名包只能用于测试，不冒充正式发布。Linux 包与二进制附校验和并签署发布说明。
- 用户安装不需要安装 .NET SDK、Go、Node、Visual Studio 或 Xcode；这些只是构建依赖。iOS 的开发者签名当然需要 Apple 账号，不隐藏其门槛。

### 8.2 安装与首次打开（目标 UX，M8 验收）

- **服务端 Linux**：校验并解包 → sudo ./install.sh（安装二进制、服务与最小权限配置）→ sudo tsubasa-sharp setup server --port 443（检查可达的 look-site，探测并选择，生成 ≥32 字节随机口令，写权限 0600 配置并启动）→ 命令输出服务状态、分享 URI 和终端/PNG 二维码（PNG 权限收紧，界面提示其含秘密）→ sudo tsubasa-sharp doctor 检查监听、权限、时钟、look-site 与一次本机握手。防火墙修改只打印与所选端口对应的 ufw/firewalld/nftables 命令，未经用户确认不自动放行。
- **桌面**：运行安装器 → 启动 Tsubasa-Sharp → 首次引导选择“粘贴分享 URI/导入配置文件” → 校验并显示节点/默认捕获方式 → 打开 TUN 或系统代理开关 → 按平台获得 UAC/polkit/Helper 授权/系统提示 → 仪表盘显示真实状态。安装时如安装 Helper 或驱动，需解释为何需要并让用户选择；仅系统代理模式可不启用特权 Helper。安装器不自动开启 TUN、不自动改系统代理。
- **Android**：侧载签名 APK → 首次打开 → 导入 URI/文件 → 用户开启连接 → 系统 VpnService 授权弹窗 → 授权后服务前台通知与真实运行态；拒绝则保持 Stopped 并解释。Android 不允许/不提供 fake-TCP 选项。
- **离线/无头**：服务端脚本支持把分享信息写到显式指定的文件（权限 0600）以便安全传输；不把口令打印到通用日志。CI/自动化使用 --json 与稳定退出码；不要求交互式 TTY。
- 所有“目标命令/按钮名称”在实现后由帮助文本和用户文档固定；本计划不声称它们已存在。

### 8.3 升级、回滚、卸载与日常运维

- **服务端升级**：下载并校验新版本与签名 → 备份当前二进制与配置 → 停止服务/排空或明确告知会话会中断 → 原子替换 → 启动并做健康检查（本地握手、一次数据往返、监听/权限）→ 失败自动切回旧版本并输出失败原因。tsubasa-sharp upgrade --version 与 tsubasa-sharp rollback 为正式命令；默认不静默自动升级。配置 schema 只做有文档的向前迁移，迁移前备份，回滚时能恢复旧配置。
- **桌面/移动升级**：由用户触发安装新包；新 Helper 与 GUI 一起替换；升级前验证旧引擎已停止或可安全交接；失败保留/恢复旧版本。Android 升级沿用同一包名签名并保留用户设置（必要时迁移配置），不做应用内静默替换内核。不承诺跨签名/不同发布渠道混合升级。
- **热重载边界**：只改日志级别、非监听型设置可在不中断服务的情况下应用；改密钥、端口、载体参数、TUN 路由/DNS 必须先验证后重启或重建，不能在旧会话仍用旧密钥时悄悄换监听。改动以新 generation 标记，通知客户端刷新会话。
- **卸载**：先停引擎，按恢复日志移除 TUN、路由、DNS、系统代理、nftables 规则、systemd 服务与 Helper；询问是否保留配置/口令/日志，默认保留一份不含秘密的说明而不是静默删除。Windows 驱动/服务可能需要重启才能完全移除，卸载程序如实提示。Android 正常解除 VPN 并停止前台服务，系统卸载清数据；iOS v1.1 同样清理扩展配置。
- **故障恢复**：doctor 检查时钟偏差（握手±120 秒窗口）、端口占用、Helper/驱动状态、look-site 可达性、路由/DNS/代理残留、TUN/载体回环与基本连通性；提供修复命令但修复特权项前征得授权。运行中崩溃后由下次启动的恢复日志处理，不自动重建用户未授权的 TUN。
- **日志与存储**：明确数据目录、权限（用户数据 0600/目录 0700 或平台等价）、日志轮转和上限；默认不记录完整 URL/应用内容；卸载/重置提供清理入口；无遥测和默认崩溃上传。时间同步由系统负责，过度偏差时 UI 明确提示。

### 8.4 文档语言与目录

- **内部开发文档全部中文**：本文件为 docs/PLAN.md；实现阶段在 docs/dev/ 写 ADR、协议规范（v2 实现说明、streams 补充规范、padding 扩展、控制契约版本）、benchmark 方法/原始结果、runbook、发布检查表、UI 设计说明（设计令牌、组件状态、平台差异）与测试计划。代码注释、提交信息不强制英文；对外 API/错误码标识用英文，说明用中文。
- **用户文档中英双语**：docs/zh-CN/ 与 docs/en/ 同结构镜像：快速开始、服务端 Linux 安装、Windows/macOS/Linux 桌面安装、Android 安装与 VpnService 权限、导入与首次使用、客户端仪表盘/节点/配置/连接/DNS/日志说明、TUN/系统代理能力边界、DNS/分流规则参考、China profile 默认值、为什么不做低速兜底及移动限制、故障排查与 doctor、FAQ、威胁模型、协议概览、分享 URI、隐私、基准说明、许可证与致谢。根 README 仅作双语入口与状态，不在规划阶段虚构实现状态。
- CI 检查双语文档结构/链接与界面资源键是否缺失；发布时两种语言必须齐全，缺一不得发布。CLI 输出跟随 locale（可强制中/英），错误带稳定 code。面向用户的核心操作与错误说明必须中英一致，不只翻译菜单。
- 威胁模型公开写明 tsubasa 上游与我们的边界（合成 look 非完整 TLS/QUIC、fake-TCP 可被状态机 DPI 识别、无流量分析防护、移动无 fake-TCP、不支持真正 TLS 载体）。README 与发布说明不能用“不可检测”“任何网络都能用”作为宣传。

### 8.5 自动化与未来面板适配

tsubasa-sharp status --json、doctor --json、--check、版本化分享 URI 与二维码文本是稳定 CLI 契约；本地控制接口（Client.Contracts）版本化且只监听本机 ACL 保护的 pipe/socket/TUN 内入口。未来面板或第三方管理端通过独立适配器调用 CLI/本地 API 或生成配置后重载，不内嵌 Go 插件，不 fork sing-box/Mihomo；v1.0 不承诺任何现有面板兼容。自动化接口不能绕过 Helper 的权限校验；分享/配置输出默认脱敏。

## 9. 里程碑、工作量与退出条件

以下按 3 名资深工程师全职（协议/C# 核心、客户端引擎/网络栈、UI/平台）并尽可能并行估算；周是日历周，不是人周。**v1.0 = M0–M8 完成**，包含服务端、三桌面客户端、Android 客户端、统一 GUI、TUN/DNS/分流与发布。**M9 为 v1.1（iOS 与增强）**，不阻塞也不冒充 v1.0。若只有 2 人或无法同时覆盖 UI/网络栈，周期会明显拉长；M0 结束按真实团队与实测重估并公开变更。按当前估算是 M0–M8 累计约 44–62 周（算法与 .NET 11 深度调优给 M2/M3/M5 各加 1 周）、M9 再加 5–8 周；这只是排期假设，不是交付承诺。

| 里程碑 | 预估 | 内容 | 退出条件 |
|---|---|---|---|
| **M0** 规格、基准、C#/UI/TUN PoC | 3–4 周 | 冻结需求；ADR（Avalonia 12 与壳、加密库、运行时形态、TUN 栈依赖/自研）；补 streams 规范；netem 与上游基准；look 模板生成流程；建立 CI；C# 热路径与 §5.8 O1/O2/O4/O5 优化实验、Avalonia 桌面三端+Android 空壳、桌面 TUN→TCP→Stream 回显 spike | G0 全部通过（§5.7，合成热循环 ≥110%）；上游基线数字与同代码 .NET 10/.NET 11 对照本地复现；每 RID 运行时形态 ADR；TUN-stack ADR 有明确选择；规范 v1 评审通过 |
| **M1** 协议核心 + v2 UDP 基础互通 | 5–7 周 | 解决方案最小骨架；口令/握手/字段/密钥；数据包/帧/DATA/FRAG/KEEPALIVE；重放窗口；超时/重试；错误模型；测试 CLI | KAT 全过；与上游 UDP 基础会话双向互通（L1）；丢包/重放/错误口令测试；模糊测试无崩溃 |
| **M2** FEC、重排、包长发现与 UDP 性能 | 5–7 周 | 条带 FEC/NACK/报告；重排；包长窗口探测；单路径；UDP 批量 I/O 与缓冲区池；§5.8 O1/O2/O4 的算法与批处理调优；benchmark 报告 | G1/G4/G5 通过；协议受限 UDP goodput 相对上游几何均值 ≥110%、每个主场景 ≥100%；全矩阵 CPU 秒/GB ≤上游 90%（目标 80%）；稳态逐包分配 0 |
| **M3** streams 与本地代理引擎 | 6–8 周 | streams 线格式/条带/尾部修复/报告/pacing/窗口；§5.8 O1/O3/O5 的 streams 调优；本地 SOCKS5/HTTP 代理（主要供验证与系统代理宿主使用）；远端 DNS；小请求；断连/半关闭回归 | G3 通过：受控路径（100 Mbit/s、120 ms、5% 丢包）协议受限 streams goodput 相对上游几何均值 ≥110%、主场景 ≥100%，64 kB 响应/小请求时延不劣于上游；大文件、多并发、断连测试通过 |
| **M4** look、look-site、padding 与默认配置生成 | 5–7 周 | obfs；QUIC look；fake-TCP TLS look 的 TLS 形状与诱饵 TCP 栈；模板自行生成/校准/回归；look-site 自动探测与 UDP 回落；服务端下发 padding（P1）；setup 默认配置 | 默认抓包无明文 session id/counter（G6）；UDP look 主动探测与重放通过；G7 的 fake-TCP 部分在 M5 完成；G11 padding 开销达标；setup 可生成默认配置 |
| **M5** fake-TCP 高速化与 auto | 6–8 周 | Linux fake-TCP 服务端/客户端；Raw TCP 头与 RST 规则；批量收发/ring/GSO 逐级优化（§5.8 O4）；诱饵栈接 look-site；与真实 carrier 的 auto 判定 | fake-TCP ≥ 本项目 UDP 的 95%（目标 100%，G2），且相对上游 fake-TCP 的协议受限 goodput 几何均值 ≥110%、每个主场景 ≥100%；与上游 fake-TCP 互通（L4）；G7 全过；G8 按测量切换/回退；规则清理测试通过 |
| **M6** 客户端控制面、共享 UI 与系统代理模式 | 4–6 周 | Client.Contracts/控制协议/快照；Presentation 状态与导航；Avalonia 页面、主题与桌面/移动壳；本地 Profile/节点/组/延迟；桌面系统代理宿主；引擎到 UI 的接入 | 三桌面与 Android 的 UI 外壳可交付并运行同一套页面；系统代理模式下仪表盘/节点/配置/连接/日志真实可用；状态/错误/空态与双语资源通过；无 TUN 依赖的部分全部集成 |
| **M7** TUN、DNS、分流与桌面平台 | 6–9 周 | 用户态 TCP 栈选型落地/必要自研；UDP NAT；TUN 管线与按应用/进程规则；DNS/fake-IP/DoH/DoT；规则引擎、组与命中解释；Windows/macOS/Linux TUN 与 Helper、回环保护、恢复；设置与连接页接入真实数据 | G12 通过；桌面 TUN 吞吐/CPU/RSS 达到 G13；三桌面 TUN 开启/关闭/崩溃恢复/权限拒绝测试通过；DNS 泄漏/失败阻断测试通过 |
| **M8** Android 产品化、打包、审计与 v1.0 | 4–6 周 | Android VpnService+前台服务+按应用+UDP 载体；APK 与三桌面安装器/签名/公证；升级回滚/卸载；双语文档；长稳与真实网络测试；独立安全评审；缺陷收尾 | G9/G10/G13/G14 全过；G1–G14 全部通过；全新虚拟机与 Android 真机验收；无未关闭 P0/P1；文档、基准、许可证/第三方声明齐全 |
| **M9** iOS 与 v1.1 增强 | 5–8 周 | NEPacketTunnelProvider/Network Extension（仅 UDP、DNS/分流与共享核心）；TestFlight/真机；QR 扫码导入、远程规则集更新、IPv6 支持评估、多路径实验（按顺序择取）；Android 快捷磁贴等可选 | iOS 真机/授权验收通过才发布；任何未达质量门禁的增强不合并进“已支持”清单 |

> 实施状态（2026-12-24）：见 §0.1。M0 交付物已完成但 G0 未全通过（UDP 批量 pps、Android UI、server/CLI NativeAOT 等缺口）；M1 首个普通 v2 UDP 切片（握手、帧、重放窗口、CLI、L1 双向互通与负向测试）已完成，但 PQ/streams/FEC/carry 与后续退出项未完成。本表原始范围、预估与门槛不改。

- **关键路径**：streams 正确性/性能（M3）→ fake-TCP 追平 UDP（M5）；客户端共同依赖的 Contracts/图后收敛（M6）→ TUN/DNS/分流（M7）→ Android 与发布（M8）。UI 外壳和 TUN 栈 spike 在 M0 就验证，避免把平台问题拖到收尾才发现。DNS/规则引擎的设计与单元测试可在 M6 与 UI 并行起草，但 M7 才计入可交付 TUN 产品。
- **v1.0 不能以“后续再做”删掉**：统一 C# GUI、三桌面+Android、全局 TUN、DNS、分流、系统代理、安装/诊断、移动只 UDP 的诚实边界、性能与安全闸门。若时间/人员不足，延长 M0 后的重估周期，不能先宣布 v1.0 再补核心能力。可延期到 M9 的仅是 iOS、QR 扫码、远程 rule-set 自动更新、IPv6、多路径、Android 快捷磁贴、其它平台扩展（Windows arm64/macOS x64）。
- 首个实施动作（计划评审通过后）：开 M0，不直接堆业务功能；交付 ADR、PoC 报告、benchmark 脚本、规范草案与可启动的 Avalonia 外壳。M0 不能以“UI 演示”替代 TUN 栈 spike 和 G0 性能实测。

## 10. 测试、基准与验收

### 10.1 测试层次

- **单元/属性测试**：字段/帧编码、状态机、FEC、重排、重放窗口、配置/URI、规则匹配顺序、fake-IP 映射/过期、DNS 缓存/回指、分组选路；密码学 KAT 与上游逐字节对拍；ViewModels 用契约快照做无 UI 测试。
- **协议互操作矩阵**：我方客户端 ↔ 上游服务端、上游 yamabiko 客户端 ↔ 我方服务端；覆盖无共同版本、错误口令、重放、未知 capability、乱序/丢包；升级基线时全套重跑。上游仅作测试 oracle，不进运行时。
- **TUN 管线测试**：Client.Net 的 TUN 适配器接口用内存包注入器实现：构造 IPv4/TCP/UDP/DNS/ICMP 包，断言输出包、规则命中、DNS 映射与关闭；用户态 TCP 栈用性质测试覆盖握手/窗口/重传/SACK/时间戳/FIN/RST/乱序/背压与畸形包。测试要能脱离 root/真实网卡在 CI 运行，再由真实 TUN 冒烟补充。
- **路由/DNS 泄漏测试**：在 Linux netns、Windows/macOS 受控测试机和 Android 真机抓包/查看路由与 DNS 表：验证 TUN 开启时代理目标的 DNS 不经直连上游、代理 DNS 失败时阻断不回退、TUN 停后路由/DNS/系统代理恢复、无路由环路、保护 socket 真的绕过 TUN。设定覆盖国内/国外域名、IP 字面量、DoH、hosts、fake-IP/real-IP、IPv6 请求、被排除应用。
- **平台 CI**：每个 RID 发布并冒烟；Windows Wintun/WinDivert、Linux 大写/规则、macOS utun/Helper；Android 模拟器做构建/基本测试，真机做 VPN 权限/后台/Doze/网络切换/被杀恢复。Avalonia headless 测试页面状态与交互，真机/截图校对视觉与无障碍。AOT 警告、裁剪警告、单元测试与发布 smoke 均为门禁。
- **抓包/主动探测**：默认无明文 session id/counter；look 首包/回包与模板/真实站点校准一致；未知 QUIC、随机 UDP、陌生 SYN 回落；重放被拒；obfs 无固定前缀；look-site 不可达时拒绝配置启动。
- **模糊测试/对抗性输入**：握手、帧、FEC、obfs/look 模板解析、配置、分享 URI、规则文件、DNS 报文、TUN 包解析与用户态 TCP 栈；崩溃/超时/内存峰值纳入 CI。诱饵栈与握手滥用有限速/并发上限测试。
- **长稳与故障注入**：24–72 小时混合流量、丢包/乱序/限速切换、接口切换、Helper 被杀、DNS 上游超时、TUN 权限撤销、磁盘满/日志满；记录内存、句柄、GC 暂停、队列峰值；禁止无界增长。
- **安装/升级/卸载测试**：干净 Linux/Windows 虚拟机、macOS 测试机、Android 真机上的安装、权限拒绝、端口冲突、无 look-site、升级失败回滚、卸载/重启后残留检查。UI 错误态与恢复入口必须实际可用。
- **安全与隐私审计**：威胁模型、协议规范/实现独立走读、依赖与供应链审查、第三方声明；v1.0 前安排独立评审，公开局限。未通过安全 P0 不发布；不把未评审的自写密码学带入产品（我们不自创原语）。

### 10.2 基准方法与公平性

- **受控环境**：Linux 网络命名空间 + netem；100 Mbit/s、120 ms RTT、对称随机丢包 0/1/5/10/20/30%；另加 1 Gbit/s 回环/局域网看 CPU 上限。固定 CPU 与频率策略，记录内核、硬件、.NET 版本、Avalonia/Android 版本。每个结果至少 3 次取中位数并报方差，脚本/原始数据放 docs/dev/benchmarks/。
- **超越门槛的判定**：L 是同机、同路径、同负载、同时间段用同一测试工具测得的无隧道应用层 goodput。上游同场 goodput < 0.90 L 的场景记作“协议受限”，对 UDP、streams、fake-TCP 分别汇总；本项目/上游的逐场景 goodput 比先算几何均值，要求 ≥110%，且每个主场景单独 ≥100%。上游同场 goodput ≥ 0.90 L 的场景记作“链路饱和/接近饱和”，不要求超过物理带宽：同负载 goodput 不低于上游、CPU 秒/GB ≤上游 90%、p99 不劣化。L 的多次测量离散度超过 5% 时该场景重测或作废，不能挑对自己有利的一次。主场景清单在 M0 冻结并写入脚本，至少含 100 Mbit/s、120 ms、0/5/20% 对称随机丢包下的大流与 64 kB 小响应，以及 Gbit 局域网/回环的 CPU 上限场景；不得在结果出来后删掉不利场景。发布门槛以互操作基线模式对照上游的结果为准；优化模式只作我方两端启用扩展时的增益报告，须对照我方同一运行的基线模式，不得用扩展成绩替代或冒充对上游的比较。
- **上游参照**：用 tsubasa v310.34 / yamabiko 的 Go 官方二进制在同机、同路径、同脚本下测，仅作基准与互操作。客户端指标同时记录：本地 SOCKS5/HTTP 代理、TUN 模式、不同载体；不与不同机器/不同节点/不同时间的数字混报。
- **必须指标**：应用层 goodput、线上字节/交付字节、CPU 秒/GB、p50/p99 端到端延迟、握手耗时、auto 切换耗时、RSS、GC 暂停、每交付字节的复制/系统调用次数、包长分布、TUN 额外开销；UI 另测空闲 CPU、后台内存、首屏时间与状态刷新延迟。移动端记录具体设备、温度/省电模式与网络制式。每个主场景同时报与上游的比值、CPU 秒/GB 比及逐场景 result table，不能只报几何均值。
- **公平性规则**：同一节点、同一服务器、同一链路、同一并发/请求大小；不以关闭 FEC/pacing/look 后的数字冒充默认配置；不把 loopback 数字冒充公网；不以一次最好结果越过门禁；失败或倒退也保留。
- **真实网络**：用自己控制的 VPS，在至少 2 个中国大陆运营商方向 × 2 个境外位置做长稳；记录时间、路径、丢包/限速上下文；仅在获授权网络使用。结果不做普遍性承诺，运营商封锁变化单列为观察而非偷偷改验收口径。

### 10.3 验收闸门（目标值）

除另有说明外，与上游的性能比较一律指互操作基线模式；优化模式的成绩单列，不代替基线。

| 编号 | 项目 | 场景 | 门槛 |
|---|---|---|---|
| G0 | C# 基础与客户端可行性 | M0 PoC（§5.7） | 热路径吞吐/核 ≥ Go 上游合成基准 110%；稳态逐包零分配；服务端 NativeAOT 与客户端选定运行时形态（§5.3）的 Release 通过；三桌面+Android Avalonia 外壳构建启动；TUN→TCP 栈→Stream 回显与 ADR 完成 |
| G1 | UDP goodput | 100 Mbit/s、120 ms、0/5/20% 丢包，同场对照上游与无隧道 L | 协议受限场景相对上游 goodput 几何均值 ≥110%、每个主场景 ≥100%；饱和场景同负载 goodput 不低于上游且 CPU 秒/GB ≤上游 90%、p99 不劣化（§10.2）；低于时不得发布或改口径 |
| G2 | fake-TCP goodput | 同机/同路径，对照本项目 UDP 与上游 fake-TCP | ≥ 本项目 UDP 的 95%（目标 100%）；相对上游 fake-TCP 在协议受限场景 goodput 几何均值 ≥110%、每个主场景 ≥100%；上游实测约 50%，差距必须被真正缩小 |
| G3 | streams | 上游受控路径与小请求 | 协议受限场景相对上游 streams goodput 几何均值 ≥110%、每个主场景 ≥100%；64 kB 响应/小请求时延不劣于上游；饱和场景按 §10.2； |
| G4 | CPU 效率 | 同硬件、同场景 | 全矩阵 CPU 秒/GB ≤ 上游 90%（目标 ≤80%）；饱和场景同样适用；不得以少发 FEC、关 look/pacing 或降低可靠性换取；不达则 profile 后优化或延期 |
| G5 | 分配与内存 | 稳态热路径、10 分钟满载 | 逐包堆分配 0；RSS 有界且无持续增长 |
| G6 | 默认隐私 | 默认 China profile 抓包 | 无明文 session id/counter；默认没有裸 UDP/fake-TCP 配置 |
| G7 | 主动探测/重放 | 错口令、随机 SYN、随机 QUIC、重复握手 | 不泄露本协议响应；UDP/QUIC 与 fake-TCP 均回落到真实站点；重放被拒 |
| G8 | 自动选路 | 人为限制 UDP、完全阻断 UDP、恢复 | 按实测在两条载体间切换/回退，无慢路径；状态可见；不支持的平台不假切换 |
| G9 | 安装体验 | 干净 Linux 服务端与 Windows/macOS/Linux 桌面、Android 真机 | 一键安装/权限说明、doctor 全绿、卸载干净、升级失败自动回滚、文档步骤可复现 |
| G10 | 跨平台与发布 | v1.0 RID/平台矩阵（不含 iOS） | 三桌面与 Android 发布物能启动并完成基本流量；服务端 NativeAOT，桌面每个 RID 选定 NativeAOT 或 CoreCLR Release 形态（§5.3），Android 标准 .NET 11 发布；Windows fake-TCP 通过；macOS/Android 的 UDP-only 边界在构建与文档中一致 |
| G11 | padding 与抗检测开销 | 默认档、长流与短流 | 不造成不可接受的吞吐回退；字节开销在档位预算内；可被服务端关闭/更新 |
| G12 | TUN/DNS/分流正确性 | 桌面与 Android 真机注入/抓包 | 无未授权 DNS 泄漏与路由环；代理不可用时 fail-closed；规则、fake-IP/real-IP、hosts、IPv6 默认关闭、回环保护、恢复/卸载后系统状态正确；直连规则仍可用 |
| G13 | 客户端性能 | 同设备/同节点/同链路，TUN 对比系统代理模式 | 桌面 TUN goodput ≥ SOCKS 模式的 90%，p99 延迟不劣化到不可用；CPU/GB 与 RSS 记录且有界；Android UDP 实测并设为回归基线；无越界内存/UI 卡顿 |
| G14 | UI/UX 与移动生命周期 | 三桌面+Android、亮/暗、中/英、真机 | 首次引导/权限拒绝/错误空态完整；TUN/载体/连接状态不误导；键盘/触控/对比度检查通过；Android 授权、前台/后台、Doze、撤销 VPN、被杀后状态正确；无假 Connected |

> 实施状态（2026-12-24）：G0 尚未全部通过；已通过项与缺口见 §0.1 和 [M0 收尾报告](dev/m0-report.md)。G1–G14 的目标不变，均未完成（M1 首个切片仅覆盖部分 G7 重放/错口令语义，不能当作 G7 通过）。

### 10.4 发布规则

- 每个 gate 结论写入发布说明；未过 gate 不用“beta 也行”或改口径绕过。缺陷分级：P0 安全/崩溃/数据损坏，P1 主线功能/性能门禁。
- v1.0 发布门：G0–G14 全部通过；无未关闭 P0/P1；平台安装/卸载验收、真实网络测试、双语用户文档与第三方声明齐全；基准原始数据可查；v1.0 平台矩阵不含 iOS，iOS 不以未完成状态出现在下载页。
- v1.1 发布门另行列出：iOS 真机/权限/生命周期、所选增强与回归结果；只有实际做到的项目才能写进已支持列表。

## 11. 风险与缓解

| 风险 | 影响 | 缓解/触发条件 |
|---|---|---|
| C#/.NET 11 的 GC、逐包开销或算法优化达不到 G0–G4 的超越门槛 | 主语言方案失败或目标延期 | 上游已有 VAES/GFNI/AMX 等；M0 做零分配 PoC、§5.8 O1–O5 与同代码 .NET 10/.NET 11 归因；未达先穷尽优化并按 §5.7 评审（唯一备选 Rust 需负责人确认），不降低门槛或伪造数字 |
| fake-TCP 批量 I/O/内核开销仍到不了自身 UDP 95% / 上游 110% | “TCP 也高速”落空 | 先 profile 再试 sendmmsg/recvmmsg → io_uring → AF_PACKET ring → VNET_HDR/GSO → 批量 ACK 与发送调度（§5.8 O4）；仍不行就如实报告上限并延迟发布，不写虚假达标 |
| streams 层规范缺失/上游行为复杂 | M3 延期、互操作失败 | 先写中文规范与黑盒测试；规范与实现分开评审；按交付字节/小请求对齐 |
| **客户端范围扩大：UI、平台、Android 与 TUN 同时做** | M6–M8 延期或质量下降 | M0 即验证 Avalonia 四平台外壳与 TUN 栈；Presentation 无 UI 可测；分阶段可运行（系统代理先于 TUN）；3 人估算、M0 重估；只延后 M9 增强，不悄悄缩减 v1.0 能力 |
| **Avalonia 在 Android 的成熟度/性能低于桌面** | 移动 UI 体验或稳定性不达标 | G0 真实构建启动；移动标准发布链；M6 页面与 G14 真机门禁；如只此平台不达标，按 §5.7 单独评估官方 MAUI/Blazor 壳，保留共享 Contracts/Presentation，不推翻协议与桌面方案；不先承诺不稳定的实验性手机 NativeAOT |
| **AOT 或 CoreCLR 的库兼容/性能不达标** | 阻塞基础功能或某个 RID 发布 | 核心库避免运行时反射/动态代码，配置/JSON 源生成；逐 RID Release 发布+KAT；客户端可按 §5.3 选另一种已测形态；服务端 AOT 不可绕过；不为 AOT 砍掉移动端标准发布链 |
| **用户态 TCP 栈工作量/候选库不达预期** | TUN 阻塞 v1.0 | M0 完成 VpnHood.Net.TcpStack（net11.0 可用版本或维护者新版本；旧 net10 包仅作兼容备选）ADR 与真实回显；不达则转自研最小 TCP 栈并重估；DNS/规则/NAT 始终自有；不引入 Go/gVisor/C++ |
| **Windows 驱动/杀毒/Authenticode、macOS Helper/公证、Android 签名缺失** | 无法正式交付或权限被拒 | M8 前完成签名资质与驱动兼容测试；Linux 先通；对用户清楚解释权限；测试签名不冒充正式；G9/G14 拦截 |
| **TUN 路由/DNS 泄漏、回环或退出残留** | 隐私/断网事故 | 专用 TUN 环回保护套接字；恢复日志与 doctor；G12 路由表/抓包/崩溃恢复；fail-closed 测试 |
| **Android 生命周期/省电/厂商限制造成假连接** | 用户体验/误导 | 前台服务、系统回调、真机 Doze/杀进程/撤销测试（G14）；状态来自实际引擎而非 UI 意图；只承诺 Android 12+ |
| **Android 仅 UDP，运营商封 UDP 即不可用** | 移动用户失望 | 产品边界明确写进首页诊断与文档；不提供慢速 fake TCP/真实 TCP；不做 root 绕过；桌面可试 fake-TCP，移动提示无可用载体 |
| **Avalonia 视觉达不到 FlClash 级完成度** | 产品吸引力不足 | 自定义设计系统与关键页面规范；参考信息架构而非照搬；G14 真机对照、空态/权限/错误完整；多轮可用性测试，不交付只有演示页 |
| look 被状态机 DPI 识别或被封锁规则更新击穿 | 封锁；用户失望 | 不承诺不可检测；look+look-site、模板季度演练、主动探测测试、诊断提示换端口/网络/协议；不克隆 REALITY |
| look-site 失效或选错 | 默认配置不可用 | setup 强校验；doctor 重探测；候选池；失败明确报错（不默默裸跑）；用户可显式选 obfs 或换站点 |
| 无真实 TLS/TCP 慢速兜底后被封 | 用户认为无路可走 | 这是负责人明确取舍；文档解释并建议换节点/端口/网络或其它工具；不在 v1.0 偷偷加回慢速载体 |
| 协议安全评审不足（上游握手未经外审） | 安全误判 | 继承并公开威胁模型；v1.0 前独立评审；保守表述；禁止“不可检测”营销 |
| 为跑分做的优化破坏互操作、抗检测或尾延迟 | 产品不合格或被更容易识别 | 优化分 A/B 双档、上游双向 oracle、同场 A/B；默认保留 look/FEC/pacing/重排；G1–G7 回归与回滚提交（§5.8 O7）；失败不进主线 |
| 团队规模/时间估算乐观 | 交付延期或减质 | M0 后重估；3 人基准（2 人约增 40–60% 或调整范围）；M9 增强可砍，v1.0 质量门禁不可砍 |
| 上游变更/基线漂移 | 互操作回归 | 固定 commit；升级与全套回归；测试 oracle 只用于开发 |
| 许可/来源争议 | 发布受阻 | 全部业务代码独立重写；不复制 anytls-go/FlClash/GPL 源码；依赖声明与来源记录；项目 AGPL-3.0-only；上游/参考致谢 |
| 未认证流量滥用（诱饵栈/握手 DoS） | 资源耗尽 | 限速、连接/握手并发上限、诱饵栈超时/配额、真实站点吸收；资源指标与告警测试 |
| 范围蔓延到多协议的“全能代理” | 失去主线与质量 | v1.0 只吸收 FlClash 信息架构与常见基础能力；不兼容其它协议/Clash 配置/脚本/云同步；新能力走评审并放后续版本 |

## 12. 决策、假设与仍需实验的问题

### 已决（不再留给负责人拍板）

- **D1 语言与发布**：C# 15 / .NET 11 为唯一主线；服务端默认且必须通过 NativeAOT；桌面客户端不强制 AOT，每个 RID 在 M0 对 NativeAOT 与 CoreCLR + ReadyToRun/JIT 双构建后选定并记录；Android/iOS 使用标准 .NET 11 移动发布链（CoreCLR 取代 Mono），不承诺移动 NativeAOT；不写 Go/C++ 业务代码；Rust 仅在穷尽 C#/.NET 11 优化仍达不到 G0 最低线且负责人确认时作为唯一备选重新评审。
- **D2 许可与版权**：Tsubasa-Sharp 原创部分 Copyright (C) 2026 Aloento；AGPL-3.0-only、非商业；第三方依赖与数据按实际声明与致谢，不以“不考虑许可”为由复制别人的源码。
- **D3 载体**：UDP + fake-TCP 两条；不做真 TCP/TLS 载体、不包装 AnyTLS/VLESS/REALITY；auto 只在二者之间；不做低速兜底。移动平台不支持 fake-TCP 时仅 UDP。
- **D4 协议**：基于 tsubasa v2（808c8d6 / v310.34），与上游双向互操作是硬约束；优化分互操作基线与优化模式，不破坏 v2；streams 层补规范；新增能力走 capability；不自创密码学原语。
- **D5 外部协议与内核**：不实现/不兼容 AnyTLS、VLESS、REALITY；只吸收公开概念（§4.5）；不 fork sing-box/Mihomo/FlClash；不内嵌其它内核。
- **D6 平台**：v1.0 服务端 Linux x64/arm64；客户端三桌面（Win x64、macOS arm64、Linux x64/arm64）+ Android 12+ arm64-v8a；iOS 18+ 为 v1.1 条件交付；Windows arm64/macOS x64 后续。
- **D7 客户端 UI**：选 Avalonia 12 的 C#/XAML 共享界面覆盖全部 v1.0 客户端；不以 MAUI Blazor 为桌面主线（无官方 Linux）；不建立第二套 JS/Flutter UI；遵循 §6.3 的信息架构与自有视觉系统。
- **D8 客户端范围**：v1.0 包含统一 GUI、全局 TUN、DNS、分流、规则/组、系统代理（桌面）、连接/日志/DNS 可见性、安装/诊断；TUN/规则不再后置为 v1.1；Android 在 v1.0，按应用分流，仅 UDP。
- **D9 TUN 栈**：M0 评估 VpnHood.Net.TcpStack 作为外部依赖候选；不复制、不接入其 VPN/Quic/Tunnel 引擎，不保证采用；不满足则自研最小用户态 TCP 栈；DNS/fake-IP/NAT/规则/嗅探自有；不引入 Go/gVisor/lwIP/C++ 栈。
- **D10 配置与灵感边界**：自有版本化 JSON，不兼容 Clash YAML、远程订阅/脚本；远程 rule-set 更新放 v1.1。FlClash 仅作信息架构/体验参考，不复用 GPL 代码/资源；不宣称兼容任何现有面板；v1.0 不承诺具体管理面板。
- **D11 默认值**：China profile 为默认；Rule 模式、TUN 默认推荐、fake-IP、IPv6 关、UDP+fake-TCP auto（仅支持的平台）、look 开、look-site 必需、口令随机生成、零遥测、隐藏明文头。
- **D12 文档**：内部开发文档全中文；用户文档中英文结构镜像；缺一不发布；计划名与项目名固定 Tsubasa-Sharp。
- **D13 传播口径**：尽力抗检测，不承诺不可检测；失败就建议换端口/网络/工具；基准数字有原始数据；本地测试不等于中国全网验证。
- **D14 性能与优化**：协议受限场景（上游 <0.90L）UDP/streams/fake-TCP 对上游 goodput 几何均值 ≥110%、每个主场景 ≥100%、全矩阵 CPU 秒/GB ≤上游 90%（目标 80%）、p99 不劣化；饱和场景不越过物理上限，按同负载 goodput 不低于上游、CPU 秒/GB ≤90%、p99 不劣化验收。G0 合成热循环 ≥110% 且稳态逐包分配 0；fake-TCP ≥本项目 UDP 95%（目标 100%）且相对上游满足 110% 档；互操作基线模式必须首先达标。用 §5.8 的算法与 .NET 11 调优，有证据才采用，不以关闭安全/抗检测/可靠性或改口径换分，门槛未达不发布。

### 前提假设

- 负责人是非商业自用/小圈子使用；项目不建设商业分发与 SLA。
- v1.0 排期按 3 名资深工程师全职、M0 后复估；2 人团队需接受更长周期或明确推迟 M9/增强，不把估算当承诺。
- 有 Linux VPS 与受控测试机/Android 真机用于基准、安装与真机验收；测试只用自己拥有/获授权的网络。iOS 需要 Apple 开发者账号、Network Extension 资格、Xcode 与真机，可能成为 v1.1 外部阻塞。
- 团队有 C# 高性能网络/Avalonia 经验或可在 M0 补齐；Windows/macOS 证书与驱动签名可得。

### 需要实验回答（不是待用户决策）

- G0–G4 的超越门槛是否可达；O1–O7 哪些项有可归因的收益；.NET 11 的 AesGcm/X25519DiffieHellman/MLKem 在 AOT/CoreCLR 的 KAT 与性能；Runtime Async 在控制面是否有实测收益；每 RID 选 NativeAOT 还是 CoreCLR。
- VpnHood.Net.TcpStack（net11.0 的 9.x 或维护者新版本；旧 net10 包只作兼容备选）的 AOT、裁剪、平台、内存、性能与许可兼容性；不达标的自研最小栈范围与工期。
- fake-TCP 的最高可达吞吐与必须的 I/O 路径（sendmmsg/recvmmsg、AF_PACKET ring、VNET_HDR/GSO）；默认 padding 档字节预算/回退阈值与模板刷新节奏。
- Avalonia 12 在 Android 真机上的启动、滚动、内存与主题表现；移动标准发布链的最终包体/最低版本。
- DNS 上游协议（DoH/DoT）与 bootstrap/fallback 组合在典型网络下的时延/成功率；fake-IP TTL/宽限期的兼容性。
- 平台 helper/driver 的具体实现选择（Wintun vs 等价、Windows 服务模式、macOS Helper）与签名成本；外部独立评审发现的问题。
- 真实中国大陆运营商下 UDP/fake-TCP 的长期可用性与封锁变化；这些是实测问题，不是 v1.0 功能可选开关。

## 13. 参考与来源

- tsubasa：<https://github.com/AFK-in-RL/tsubasa>；基线 commit 808c8d6，release v310.34。关键文档：README.md、PROTOCOL.md、docs/how-it-works.md、THREAT-MODEL.md；关键代码位置：relay/stream.go、relay/relay.go、relay/packetio.go、relay/look.go、relay/faketcp_wire.go、internal/mimic/、internal/faketcp/、internal/fec/、internal/vaes/、cmd/tsubasa-tun/modeflags.go。性能对照须遵循其 Encryption、FEC、streams 与 CPU 表实测口径。
- yamabiko：<https://github.com/AFK-in-RL/yamabiko>，commit ea74a17（streams 客户端 oracle）。
- AnyTLS 公开协议文档：<https://github.com/anytls/anytls-go/blob/main/docs/protocol.md>（只读概念；仓库无 LICENSE，不复制源码）。
- Xray-core 与 xtls/reality：<https://github.com/XTLS/Xray-core>、<https://github.com/xtls/reality>（只读参考，不采用代码）。
- FlClash：<https://github.com/concord-net/FlClash>（旧路径 chen08209/FlClash 重定向至此；GPL-3.0；只研究其公开的信息架构与截图，不复用代码/资源/品牌）。
- Avalonia UI：<https://avaloniaui.net/>、<https://docs.avaloniaui.net/docs/guides/platforms/>、<https://github.com/AvaloniaUI/Avalonia>（MIT；v12 官方支持 Windows/macOS/Linux/Android/iOS；文档 2026-12 查阅）。
- .NET MAUI 支持平台：<https://learn.microsoft.com/en-us/dotnet/maui/supported-platforms>；Blazor Hybrid：<https://learn.microsoft.com/en-us/aspnet/core/blazor/hybrid/>（官方宿主与平台边界，CN 文档 2026-12 查阅；用于否定“MAUI 官方覆盖 Linux”的假设）。
- .NET 11（2026-11-10 GA）：<https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/overview>、<https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime>、<https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/sdk>；发布公告：<https://devblogs.microsoft.com/dotnet/announcing-dotnet-11/>；性能改进：<https://devblogs.microsoft.com/dotnet/performance-improvements-in-net-11/>；C# 15：<https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15>；移动 CoreCLR：<https://learn.microsoft.com/en-us/dotnet/core/compatibility/maui/11/mobile-runtime-replacement>；NativeAOT 部署：<https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/>；MLKem API：<https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.mlkem?view=net-11.0>（以上 2026-12 查阅）。
- VpnHood 与 VpnHood.Net.TcpStack：<https://github.com/vpnhood/VpnHood>、<https://www.nuget.org/packages/VpnHood.Net.TcpStack>（仅作为 C# 用户态 TCP 栈/M0 外部依赖候选；NuGet 版本/目标框架与许可证以调研时页面为准：最新 9.x 目标 net11.0，8.2.853 为 net10.0；LGPL-2.1-only）。
- 调研用本地只读克隆：C:/CaChe/tsubasa-ref、C:/CaChe/yamabiko-ref、C:/CaChe/anytls-ref、C:/CaChe/xray-ref、C:/CaChe/xtls-reality-ref。这些是调研材料，不是本项目代码。

---

## 附录 A：术语

- **streams**：客户端终止应用的 TCP 连接后，在隧道内自行做可靠传输的字节流层；FEC 条带、投递率 pacing、窗口与重传策略是其核心，与“载体”不是一回事。
- **UDP 载体 / fake-TCP 载体**：同一套 v2 数据包的两条外层路径；fake-TCP 只是把数据报套上 TCP 头，没有内核 TCP 的重传/流控；它不是内核 TCP 连接。
- **look / obfs**：look 模仿 Chrome QUIC/TLS 的开场与部分形状；obfs 只去掉固定字节并让每包随机化，不模仿协议。两者都掩盖默认明文头，但不是独立的保密层。
- **look-site**：服务端替未认证探针访问的真实站点；UDP 是真实 HTTP/3 站点转发，fake-TCP 经诱饵 TCP 栈。
- **诱饵 TCP 栈 / TUN 用户态 TCP 栈**：前者只负责用真实 TCP 语义接待未认证探针并接到 look-site；后者接收本机应用经 TUN 送来的 TCP，完成正确可靠传输后交给 streams。二者在代码与测试上分开。
- **FEC / reorder / size discovery / pacing**：前向纠错；乱序重排；探测路径丢弃的包长窗口并 padding/splitting；按实测投递率发送。
- **auto**：只在 UDP 与 fake-TCP 之间按应用交付字节和 RTT 选优的客户端“载体”策略；不包含外部协议或慢速回退。与代理组的选择/延迟测试是不同概念。
- **TUN / VpnService / utun / Wintun**：虚拟网卡机制。TUN 模式把系统的 IP 流量送进 Client.Net；Android 通过 VpnService 获得类似入口，macOS 用 utun，Windows 用 Wintun 或等价驱动。TUN 是本地捕获方式，不是隧道载体。
- **系统代理模式**：设置 OS/桌面代理指向本地客户端；只影响遵守系统代理的应用，不捕获任意 IP 流量与 DNS。与 TUN 互斥（本计划 v1.0）。
- **DNS / fake-IP / real-IP**：DNS 子系统负责解析、分流与防泄漏；fake-IP 对代理目标先返回 198.18.0.0/16 的映射地址，连接时还原域名；real-IP 解析真实地址后按域名+IP 规则选路。
- **bootstrap DNS**：为解析代理节点/DoH 服务器本身地址而设的受保护引导解析，只用于显式标注的直连目标；不是代理失败时的直连回退。
- **规则分流**：Rule 模式按顺序规则把目标分到 PROXY/DIRECT/REJECT；Global/Direct 是运行模式。GEOIP/GEOSITE/RULE-SET 是规则数据，不是新的协议。
- **Helper / Service**：桌面上被最小授权、持有 TUN/raw 特权的组件；只做权限受限的操作，通过 ACL 保护的本地 IPC 被非特权 Avalonia GUI 控制。
- **fail-closed**：TUN 模式下已判定应代理的流量在代理不可用时被阻断，而不是直连泄漏；Direct 规则/模式是用户明确选择，不属于故障。
- **AOT / NativeAOT**：提前编译为原生代码。服务端默认 .NET NativeAOT；桌面客户端每个 RID 可选 NativeAOT 或 CoreCLR + ReadyToRun/JIT；Android/iOS 使用 .NET 11 标准移动发布链（并非承诺 NativeAOT）。
- **互操作基线模式 / 优化模式**：前者只用上游也理解的 v2 能力，是性能比较的主证据；后者是双方 capability 协商后才启用的优化，对上游回退前者。
- **L / 协议受限 / 链路饱和**：L 是同路径无隧道的应用层 goodput；上游同场 goodput <0.90L 为协议受限，≥0.90L 为链路饱和/接近饱和。两者按 §10.2 使用不同验收口径。
- **Runtime Async**：.NET 11 的运行时异步机制，net11.0 项目需显式设置 <Features>runtime-async=on</Features>；仅在控制面试用，逐包数据面不使用 async/Task。
- **goodput**：应用层实际交付的有效吞吐，区别于线上原始字节率或名义带宽。

## 附录 B：本版（v0.4）相对上一稿（v0.3）的硬变更

- 语言与运行时：从 C# 14 / .NET 10 升到 **C# 15 / .NET 11（GA）**；服务端继续默认 NativeAOT 且必须通过 AOT；**客户端不强制 NativeAOT**，桌面每个 RID 在 M0 双构建 NativeAOT 与 CoreCLR + ReadyToRun/JIT 后选定，移动端用 .NET 11 标准发布链（CoreCLR 取代 Mono）；版本输出记录 runtime 形态。x64 最低 x86-64-v2、R2R 目标 x86-64-v3，SIMD 运行时探测。
- 性能目标由“追平（≥95%）”改为“必须超越上游”：新增 §5.8 算法与 .NET 11 深度调优，协议受限场景（上游 <0.90L）UDP/streams/fake-TCP 对上游 goodput 几何均值 ≥110%、单主场景 ≥100%、全矩阵 CPU 秒/GB ≤上游 90%（目标 80%）、p99 不劣化；链路饱和场景不越过物理上限，按同负载不降速、CPU/GB ≤90%、p99 不劣化验收。G0 合成热循环 90% → 110%，G2 自身 UDP 90% → 95%（目标 100%）并增加相对上游 fake-TCP ≥110%，G1/G3/G4 同步收紧；M2/M3/M5 各加 1 周，v1.0 估算 41–59 → 44–62 周。
- 新增 §5.8 O1–O7：所有权/复制预算、批量密码学与 FEC、FEC/HARQ/发送调度、sendmmsg/recvmmsg→io_uring/AF_PACKET/VNET_HDR、WinDivert 批/RIO、.NET 11 调优（动态 PGO、去虚/边界消除、SIMD 静态分派、仅控制面评估 Runtime Async、NativeAOT 共享分派/UseOptimizedPublish、X25519DiffieHellman/AesGcm/MLKem、GC/发布形态）、客户端 TUN 与优化治理。明确上游已有 VAES/GFNI/AMX 等；每个候选优化须有 profile、反汇编、同场 A/B 和回滚记录，不得关 look/FEC/pacing 或牺牲可靠性换分，未达不发布。
- **与上游 tsubasa v2 双向互操作成为硬约束**（L1–L4 双方客户端/服务端均须通过）；新增“互操作基线模式”与“优化模式”分档报告；新增能力仅 capability 协商，对上游回退基线，不要求上游升级；每夜以上游 release v310.34 / yamabiko ea74a17 官方二进制为 oracle。
- 版权明确归 **Aloento**（计划头、LICENSE、README 写 Copyright (C) 2026 Aloento），许可仍 AGPL-3.0-only、非商业；上游名称与版权归原作者。
- 新增 D14（性能与优化口径），更新 D1/D2/D4、§5.4、§5.6、§9、§10.2–10.3、§11、§12 待验问题、§13 来源与附录 A 术语；保留 v0.3 的客户端范围、Avalonia、TUN/DNS/分流与平台矩阵。

（完）
