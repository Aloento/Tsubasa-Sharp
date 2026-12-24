# Tsubasa-Sharp M3 报告：本地 SOCKS5/TSMS 代理与上游 streams 首片

> **2026-12-24 v19 更新（最新；以下 v10–v14 测试/CI 数字为历史）**：v19 未新增 M3 功能，共享运行时切换为 AWS-LC 原生 AEAD（`7d87540`）、增加受限基础 UDP 零分配 fast path（`2fbbc03`）；当前 HEAD `eef41c1`，本地 Release **638 passed**（Crypto 51 + Protocol 132，其余见 §3.1），构建 0 警告/错误；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认 v14 历史 CI `51646942315`（`3cb0cd3`，617 项）成功。CLI NativeAOT 最新 run `51671182857`（`b0995b3`，Windows/Linux x64）覆盖本切片 `relay`+`socks5` 与 obfs 的短时无损 loopback（[摘要](evidence/aot-m3m4-b0995b3/summary.md)）；仍不覆盖上游 streams、丢包/乱序、性能或产品服务，**G3/G4/G5 未通过，G0 仍未全部通过**。v19 正式公开链路报告待归档；详见 [原生 AEAD 矩阵 ADR](adr/native-aead-matrix.md)。

| 项 | 内容 |
| --- | --- |
| 日期 | 2026-12-24（Europe/Paris） |
| 状态 | **v19 当前：M3 本地 SOCKS5/TSMS 切片与上游 streams 首片已落地并验证；本地 TSMS/1 不兼容上游，上游 streams 首片仅最小单流功能互通；v19 未新增 M3 功能；G3/G4/G5 未通过，M0 G0 仍未全部通过** |
| 设计基线 | [docs/PLAN.md](../PLAN.md) v0.4 + §0.1 实施进度；门槛未降低 |
| 代码提交 | `00c1f0d`（Streams/SOCKS5、FEC HARQ）、`5c67d47`（CLI 接线与证据）、`c0b02dd`（SOCKS5 测试兼容修复）；v10 上游 streams `c47c1b5`、AOT 证据 `28ef5f1`/`2b67087`；v12 `88cfd13`；v14 `3cb0cd3`；v19 共享运行时 `2fbbc03`（基础 fast path）、`7d87540`（AWS-LC）、`e45d355`（原生矩阵）；AOT 证据 `b0995b3`，当前 HEAD `eef41c1`；v19 全量 CI run `51678599292`（`eef41c1`）success（最近已确认 `51646942315` @`3cb0cd3`，617 项） |
| 上游参考（只读） | `C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`；本地 TSMS/1 **没有**与上游 streams 互通；v10 的上游 streams 首片见 §2.2、§3.5 |
| 关联 | [Streams 规格](specs/m3-local-streams-slice-zh.md) · [SOCKS5 规格](specs/m3-socks5-slice-zh.md) · [代理证据](evidence/m3-proxy-slice.md) · [原始结果](benchmarks/m3-proxy/result.json) · [上游 streams 规范](specs/m3-upstream-streams-slice-zh.md) · [上游互通说明](evidence/m3-upstream-interop-notes-zh.md) · [上游互通基准目录](benchmarks/m3-upstream/README.md) · [原生 AEAD 矩阵](adr/native-aead-matrix.md) · [CLI AOT 当前证据](evidence/aot-m3m4-b0995b3/summary.md) · [M4 报告](m4-report.md) · [M2 报告](m2-report.md) · [M0 报告](m0-report.md) · [M5 报告](m5-report.md) |

## 1. 结论

本轮补齐了一个**可以实际运行、可以自动化验证的本地代理闭环**：

```text
本地 TCP 应用 → socks5 CLI（RFC 1928 无认证 CONNECT）→ TsubasaSharp.Streams (TSMS/1)
  → v2 Session (X25519/HKDF + AES-256-GCM, CapStream=0x8) → UDP
  → relay CLI → 解密 STREAM 帧 → 目标 TCP 连接（域名在出口解析）→ 原路返回
```

- 本地 TSMS/1 切片单元/集成测试：**Socks5.Tests 44 + Streams.Tests 26 = 70 项通过**；上游 streams 首片另有 **UpstreamStreams.Tests 22 项**（10 Go-oracle 字节 KAT + 12 状态机）。v19 全解决方案现在 **638 项** Release 测试通过（0 警告/0 错误；见 §3.1），v19 全量 CI run `51678599292`（`eef41c1`）success。
- 真实回环端到端 harness：`M3_PROXY_RESULT PASS checks=12 passed=12`，覆盖 1 B、1 KiB、64 KiB、1 MiB 回显、域名目标、半关闭、8 路并发、拒绝连接后的恢复、客户端 RST 后的恢复。原始结果见 [benchmarks/m3-proxy/result.json](benchmarks/m3-proxy/result.json)，日志见 `evidence/m3-proxy-logs/`。
- Release 全解决方案测试日志：`m2-m3-m4-tests.log`；构建日志：`m2-m3-m4-build.log`。
- CLI NativeAOT 工作流 `M1 CLI NativeAOT smoke` 最新 run **`51671182857`（`b0995b3`，Windows/Linux x64 两 job success；细项与二进制来自 [归档 Linux 摘要](evidence/aot-m3m4-b0995b3/summary.md)）**：Linux 原生 CLI 在本地 TSMS/1 上执行 `relay`+`socks5` 与 `--obfs --obfs-prefix tls`，各 4 档（1/1024/65536/131072 B）无损回环，摘要记录 2/2 stages、8/8 checks、395,266 B、`allStopped=true`，并含 `--help`、1024 B 基线、FEC 5120 B。历史 `51631027362` @`88cfd13`（[记录](evidence/v12-ci-51631027362-aot.json)）、`51607268171` @`28ef5f1`；更早 `51598277640`（`5c67d47`）不含 `socks5`/`relay`。AOT 冒烟仍**不覆盖上游 streams 路径、丢包/乱序、HARQ、性能或产品服务**；v19 AWS-LC 库级矩阵不等同于 CLI AOT 性能/后端专项。
- **CI 状态**：v19 全量 CI run `51678599292`（`eef41c1`）success；最近已确认全量 run **[`51646942315`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51646942315)（`3cb0cd3`，617 项）** 在 Windows+Ubuntu 成功（[记录](evidence/v13-ci-root-3cb0cd3.json)）；更早 `51631027395`（`88cfd13`，596 项）、`51616294806`（`c47c1b5`，486 项）为历史。历史 run `51599216589`（`c0b02dd`，197 项）先修复 Linux 上 SOCKS5 abortive Dispose 的 `ECONNRESET` 与 EOF 测试预期差异；run `51598277652` 的失败细节保留在 §3.4。

**明确不能声称：**

- 本地 TSMS/1 切片不是上游 streams 兼容实现；v10 新增的上游 streams 首片仅是最小 codec/单流功能互通，不是完整 M3，也**没有** streams FEC/REPAIR、pacing、拥塞控制/自适应窗口或上游产品级行为。**G3 未通过，G4/G5 也没有 M3 数据**。
- 本地 TSMS/1 没有分支/分段（branch/stripe）、混合 FEC、尾部修复、接收报告/TALLY、pacing、RTT/带宽估计、拥塞控制、上游自适应窗口或连接级多流信用；上游 streams 首片只有基本 STREAM 线格式与最小 StreamConnection/StreamChannel，未实现其 FEC/REPAIR 生成/恢复、pacing/CC、多流产品路径，详见 §2.2、§4。
- 没有 HTTP 代理、远程 DNS 服务、系统代理、连接池或性能基准；回环 harness 的 `bytes_in/bytes_out=2,325,505` 只是测试字节数，不是吞吐。
- 本地 TSMS/1 的功能 harness 只在 Windows 10 x64 + .NET 11.0.1 Release CoreCLR 回环跑过；AOT 新冒烟覆盖 Windows/Linux x64 的 `relay`+`socks5` 短时无损本地回环，但没有 Linux CoreCLR 功能 harness、macOS/Android、弱网/netem、跨主机、长稳或性能验证；上游 streams 首片也未做 AOT 或 server 角色验证。

## 2. 实现范围

| 模块 | 实现 | 主要边界 |
| --- | --- | --- |
| `src/TsubasaSharp.Streams`（新增） | `StreamMux`/`MuxStream` 在调用者提供的不可靠数据报回调上多路复用双向字节流；客户端奇 ID、服务端偶 ID，`uint` 递增 2 不复用；每流每方向 64 位 **chunk 序号**；OPEN/OPEN_ACK/OPEN_REJECT/DATA/ACK/RESET 六类包；累计 `ackSeq` + `releasedSeq` + 至多 32 个 SACK 范围；固定窗口与发送缓冲背压；单定时器 RTO 指数退避；半关闭 FIN 与对端 EOF、RESET/Dispose | 自研 **PROVISIONAL TSMS/1**，与上游 streams 完全不兼容；无 FEC、无拥塞控制/RTT 估计/pacing/自适应窗口/keepalive；历史记忆 256，OPEN 目标 host≤255 字节 UTF-8；流层自身不认证、不加密，必须依赖外层 v2 AEAD；不负责 DNS、TCP 拨号或策略 |
| `src/TsubasaSharp.Socks5`（新增） | RFC 1928 无认证 `CONNECT` 代理服务器；IPv4、IPv6、域名三种 ATYP；目标域名交上层由 `relay` 解析；`ISocks5Connection` 抽象连接；握手超时/取消、REP 错误映射；半关闭、RST/异常断开传播与清理 | 无 USER/PASS、无 BIND、无 UDP ASSOCIATE；拒接/建连错误统一为 REP `0x01`；无连接数上限/空闲超时；仅测试用实现，不承诺生产代理安全策略 |
| `src/TsubasaSharp.Cli/StreamRelayRuntime.cs`（新增） | `socks5`、`relay` 两个子命令：`socks5 --listen HOST:PORT --server HOST:PORT --password PW [--obfs ...]`；`relay --listen HOST:PORT --password PW [--obfs ...]`。双方握手声明 `CapStream=0x8`，仅建 stream 能力；STREAM 外层帧 `0x0F | u16be len | u32be token=0 | TSMS/1 packet`；`relay` 按会话把 STREAM 载荷交给 `StreamMux(Server)`，对每个 OPEN 建立 TCP 连接，对端拒绝映射为 `OPEN_REJECT`，接受后泵送双向字节 | 临时帧头与 `token=0`，无正式 streams token/UDP/多 session 语义；仅 IPv4/IPv6 显式地址与域名经 relay 解析；未做生产级目标白名单、限额或超时治理 |
| CLI 参数与流程 | `Program.cs`/`CommandLine.cs` 增加 `relay`、`socks5` 命令与参数校验；`TunnelPeer`/`relay` 握手重试、连接生命周期、`ConnectionReset` 容错；`FlushLoopAsync` 仅取消时结束 | 默认 `--fec` 关闭；M3 代理可与 M4 `--obfs` 叠加（见 M4 报告），但不能与上游 streams 互通 |

流层规范见 [m3-local-streams-slice-zh.md](specs/m3-local-streams-slice-zh.md)；SOCKS5 规格见 [m3-socks5-slice-zh.md](specs/m3-socks5-slice-zh.md)。两者都是本项目原创临时设计，不复制上游源码。

### 2.1 本轮发现并修复的真实缺陷

1. **SOCKS5 进程启动后立即退出**（集成缺陷）：初版 `RunSocks5Async` 把 `Socks5Server.StartAsync` 返回的任务当作整个服务生命周期，而该 API 的约定是“accept loop 已启动即返回”。修复为 `await listener.StartAsync(token); await receiveLoop;`，让隧道接收循环决定生命周期；首次 harness 失败后修复，随后 12/12。
2. **TSMS/1 丢失释放 ACK 时满窗口永久停滞**（流层活性缺陷）：当 `ackSeq`/SACK 已确认所有块为 PeerReceived 但应用读取后的 `releasedSeq` ACK 丢失，发送端因 `PeerReceived` 抑制重传而 `WriteAsync` 永久挂起。修复在 `MuxStream.RetransmitDueLocked`：当发送侧所有已启动块均已 PeerReceived、且窗口满仍有排队数据（或存在写等待者）时，在 RTO 后重发最老 in-flight 块作为探测，触发对端 ACK 释放窗口。新增 `LostReleaseAckWithFullWindowRecoversByProbe` 回归（先失败后通过）。
3. **入站 OPEN `port==0` 未被拒绝**：`StreamMux` 解析 OPEN 原先只检查 host；已增加 `port == 0` 拒绝，并加入畸形 OPEN 向量。其他调试失败为测试辅助选项/计数问题，不是产品缺陷。

### 2.2 上游 streams 首片（v10，`c47c1b5`）

新增 `src/TsubasaSharp.UpstreamStreams`（13 个源文件）：uvarint、STREAM 外层/tunnel 帧、`STREAM`/`MAXDATA`/`RESET`/`OPEN`/`PING`/`REPAIR`/`ACKFREQ`/`DATAGRAM`/`MEMBER`/`TALLY`/`WINDOWS`/`GONE` 编解码，以及最小 `StreamConnection`/`StreamChannel`（ARQ 与流控）。复用既有 Protocol 握手/Session 作为外层加密与传输。

| 项 | 结果 | 边界 |
| --- | --- | --- |
| 测试与 KAT | **22 passed** = 10 Go-oracle 字节 KAT + 12 状态机；KAT 重生成（18 uvarints、19 frames、9 packets、2 quirks、18 rejects）忽略时间戳后一致；测试日志、KAT 重生成日志 | 不代表完整上游 streams 行为；不支持丢包/重排/时延/跨主机/长稳/AOT |
| 临时 Go harness 互通 | 现有 C# 握手/Session + `UpstreamStreams` ↔ 临时 Go harness `relay.NewServer(Config.Streams=true)` ↔ TCP echo；**4096 / 131072 / 1048576 B 全部逐字节一致**，见 §3.5 | 上游 harness 直接调用 relay 包并自定义 loopback Dial；不是 `tsubasa-server`/CLI/TUN 的 `-streams` 产品路径，未测上游 client→我方 server 角色 |
| `FieldReport` 依赖 | 上游路径估计需要隧道明文字段 `FieldReport` tag `0x01`，值 37 B 大端：`path u8 | ctr u64 | packets u64 | bytes u64 | recvAt u64 | hold u32`，由 `TunnelFrameCodec.JoinFields` 附到每个发出帧 | **仅测试 harness 的 `LinkReports` 发送**；产品库/CLI 没有。缺它时 upstream 收到 TALLY 但 `DeliveredBytes=0`、`Cwnd=46464`、`Inflight≈45907`，约 32 包/CWND 后停滞；后续 CLI/产品接线必须实现该报告或等价机制 |
| 未实现 | FEC/REPAIR 生成与恢复（REPAIR 等仅解析）、MEMBER/DATAGRAM/ACKFREQ/PING 仅解析、无 pacing/拥塞控制、固定 200 ms Tick、逐包 TALLY 仅报告、无自适应接收窗口/统计/半关闭读取、未接 CLI/SOCKS5/TUN | 不改变 `G3` 结论；完整说明见 [上游 streams 规范](specs/m3-upstream-streams-slice-zh.md)、[互通说明](evidence/m3-upstream-interop-notes-zh.md) |

## 3. 验证结果

### 3.1 构建与测试

- `dotnet build TsubasaSharp.slnx -c Release`：成功，**0 个警告 / 0 个错误**（`TreatWarningsAsErrors=true`）。
- `dotnet test TsubasaSharp.slnx -c Release --no-build --logger 'console;verbosity=normal'`：v19 当前 **638 passed / 0 failed / 0 skipped**（Crypto 51、Protocol 132、Socks5 44、Obfs 24、Streams 26、Config 94、Look 117、UpstreamStreams 22、Carrier 45、FakeTcp 83）；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认全量 CI `51646942315`（`3cb0cd3`，617 项）通过。本报告的 TSMS/SOCKS5 切片交付时为 197 项，是历史快照；v19 的 Protocol 132 含基础 fast path 8 项，Crypto 51 含 AWS-LC 验证。
- Streams.Tests 26 项 = `StreamMuxTests` 13 + `StreamReliabilityTests` 13：包含无丢包双向 1 MiB+ 字节精确、种子 10% 丢包 + 5% 重复 + 0..20 ms 延迟下 96 KiB/80 KiB 双向完成、24 条并发交错流、背压窗口恢复、丢失释放 ACK 探测、写/读/Open 取消、RESET/Dispose、400 轮种子 fuzz + 畸形/截断/未知/超大包后仍可用、未知流 DATA 回 RESET(UnknownStream) 等。测试使用内存数据报模拟器，不直接走真实 UDP。
- Socks5.Tests 44 项：无认证 CONNECT（IPv4/IPv6/domain）、无本地 DNS、最大 255 字节域名、握手超时、畸形/截断请求、拒绝/一般失败映射、半关闭、RST、取消、Dispose、连接器非 Socket 异常映射、生命周期等。
- 测试原始日志：`m2-m3-m4-tests.log`；流层测试证据详见 [Streams 规格 §8](specs/m3-local-streams-slice-zh.md#8-测试证据2026-12-24windows-本机release)。

### 3.2 回环端到端 harness

脚本：[run-m3-proxy.ps1](../../scripts/interop/run-m3-proxy.ps1) 调用 [m3-proxy-harness.py](../../scripts/interop/m3-proxy-harness.py)。执行：`pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild`。结果为 `M3_PROXY_RESULT PASS checks=12 passed=12`（CoreCLR Release CLI，本机 loopback，两个独立 CLI 进程 + 本地 echo 目标）。

| 断言 | 观察结果 |
| --- | --- |
| IPv4 echo 1 B、1 KiB、64 KiB、1 MiB | 逐字节精确、只回显一次 |
| 域名 `localhost` 8 KiB | RELAY 解析并连接成功；SOCKS5 侧未本地解析 |
| 半关闭模式 128 KiB | 客户端 `shutdown(SHUT_WR)` 后仍收到完整回显，连接干净结束 |
| 8 路并发各 128 KiB | 全部逐字节精确，无串流/丢失 |
| 连接已关闭端口 | SOCKS5 返回 `REP=0x01`；随后 2 KiB echo 正常 |
| 客户端 RST 后 | relay 记录流 reset 并清理；随后 4 KiB echo 正常 |
| 结束状态 | relay 与 socks5 进程仍存活，harness 记录 `errors=[]`，清理全部进程 |

harness 汇总 `connections=17`、`bytes_in=bytes_out=2325505`；这些是测试流量累计值，不是吞吐或 CPU 基准。原始结果与逐项断言：[benchmarks/m3-proxy/result.json](benchmarks/m3-proxy/result.json)；证据说明：[m3-proxy-slice.md](evidence/m3-proxy-slice.md)；进程日志：`evidence/m3-proxy-logs/`（`socks5.err.log` 有 `caps=0x8`/`version=2`/established，`relay.err.log` 有 accepted/closed、Refused、reset 后恢复）。

### 3.3 与 M4 obfs 叠加

同一 harness 加 `-Obfs -ObfsPrefix tls`（CLI 两端 `--obfs --obfs-prefix tls`）再次 **PASS 12/12**，结果 [benchmarks/m4-obfs/proxy-result.json](benchmarks/m4-obfs/proxy-result.json)，日志 `evidence/m4-obfs-proxy-logs/`。这证明可选外层 obfs 与本地流代理可组合；详见 [M4 报告](m4-report.md)。

### 3.4 终态复跑与 CI

- 上述 harness 在提交 `5c67d47` 上复跑通过（刷新了 `m3-proxy-logs`、`m4-obfs-proxy-logs` 与结果 JSON；提交后的证据刷新见后续 docs/evidence 提交）。
- **CI 历史失败与修复**：run `51598277652`（`5c67d47`）仅 Ubuntu 上 `LifecycleTests.DisposeCancelsActiveRelayAndDisposesRemote` 失败：客户端向活跃 relay 写入未读字节后 `host.DisposeAsync()` 中止连接，Linux 以 TCP RST 关闭（`SocketError.ConnectionReset`），测试仅接受 EOF；Windows 返回 EOF。`c0b02dd` 仅让测试预期接受 EOF 或 `ConnectionReset`，产品 `DisposeAsync` 语义不变。随后 CI run `51599216589`（`c0b02dd`，197 项）成功。**v19 全量 CI run `51678599292`（`eef41c1`）success**；最近已确认全量 CI **[`51646942315`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51646942315)**（`3cb0cd3`，617 项）在 Windows+Ubuntu 成功，更早 `51631027395`（`88cfd13`，596 项）为历史（[ci.yml](../../.github/workflows/ci.yml)）。AOT smoke 最新 run **`51671182857`（`b0995b3`）** 在 Windows/Linux x64 成功（[证据](evidence/aot-m3m4-b0995b3/summary.md)），仍覆盖本地 TSMS/1 `relay`+`socks5` 与 obfs TLS 路径；历史 `51631027362` @`88cfd13`。M5 FakeTcp 不在该冒烟内。CI 只编译/测试与 CLI 冒烟，不运行代理 harness。

### 3.5 上游 streams 首片功能互通（v10）

脚本 [m3-upstream-run.ps1](../../scripts/interop/m3-upstream-run.ps1)（`-PayloadBytes N`）：C# harness 使用既有 Protocol 握手（`version=2 negotiated=0x8`）/Session 与 `UpstreamStreams`，连接临时 Go 上游 streams relay，再把流交给 TCP echo。结果如下（全部 `equal=True`、退出码 0）：

| 载荷 B | 回显 B | 单次耗时 ms（仅功能计时） | 日志 |
| ---: | ---: | ---: | --- |
| 4,096 | 4,096 | 15 | interop-4096 |
| 131,072 | 131,072 | 21 | interop-131072 |
| 1,048,576 | 1,048,576 | 54 | interop-1048576 |

- 这些 `elapsed_ms` 是单次功能测量的日志字段，不是统计基准或 goodput 数据；[上游互通基准目录](benchmarks/m3-upstream/README.md) 明确不作性能结论。
- 关键发现：没有 `FieldReport` tag `0x01` 时，128 KiB 探测在约 1 个 CWND 后停滞（20 s `TaskCanceledException`）；TALLY 已被接收但 `DeliveredBytes=0`。修复**只在测试 harness** 增加 `LinkReports`（收集入站 datagram 的 ctr/packets/bytes/arrival 并附到后续帧），未加入产品库/CLI。详见 [interop 说明](evidence/m3-upstream-interop-notes-zh.md)。
- 构建/测试：`dotnet build` 0 警告/0 错误、22 项测试通过（构建日志、测试日志）。未验证丢包、重排、延迟、大文件、跨主机、长稳、上游 server 角色或 NativeAOT；不代表上游 streams 数据面/性能完成。

## 4. 未完成 / 不宣称

1. **本地 TSMS/1 不是上游 streams**：本地代理仍不能连接上游 streams 端点，TSMS/1 是临时设计（PROVISIONAL）。上游 streams 首片见 §2.2/§3.5，仅基本线格式与最小单流功能互通，不是完整 M3，也不是已接入代理产品的实现。
2. **不是完整 M3**：上游 streams 首片只有基本 STREAM 编解码与最小 StreamConnection/StreamChannel ARQ/流控；缺 streams FEC/REPAIR 的生成与恢复、pacing/拥塞控制、逐流统计、多流/自适应接收窗口、PTO 与上游兼容的 `FieldReport` 产品路径，且未接 CLI/SOCKS5/TUN。本地 TSMS/1 路径还缺 HTTP CONNECT 代理、远程 DNS 服务、系统代理/连接池；未做上游 streams 丢包/乱序/弱网/多流验证。
3. **SOCKS5 范围有限**：仅无认证 CONNECT；无 USER/PASS、BIND、UDP ASSOCIATE；错误统一 REP 0x01；无连接数上限/空闲超时。
4. **性能/平台**：没有 M3 goodput/CPU/分配/弱网数据（E2 netem 仅是普通 v2 UDP 基线，见 [M2 报告](m2-report.md) §3.8），不证明 G3/G4/G5。本地 TSMS/1 的 CoreCLR harness 只在 Windows 10 x64 回环跑过；AOT 最新 `51671182857` @`b0995b3` 覆盖 Windows/Linux x64 本地 `relay`+`socks5`（TSMS/1，4 档无损）；上游 streams 路径未 AOT，且未验证 Linux CoreCLR harness、macOS/Android、跨主机或长稳。v19 后端切换 AWS-LC 与基础 fast path 不增加 M3 功能；AWS-LC 库的 Android/iOS 资产未打包/未验证，不作为 M3 平台通过。
5. 流层安全依赖外层 v2 AEAD；`relay` 会拨号 STREAM OPEN 指定的任意目标，仅作测试 CLI，生产前必须加目标策略/限额（未在 M3 第一片实现）。

## 5. 复现

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'; $env:DOTNET_NOLOGO='1'
%USERPROFILE%/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo
%USERPROFILE%/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build --nologo

# M3 SOCKS5 → v2 UDP → relay → TCP echo 回环（自动起停所有本地进程）
pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1

# 同一 harness 叠加 obfs（TLS record 前缀）
pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild -Obfs -ObfsPrefix tls `
  -LogDirectory docs/dev/evidence/m4-obfs-proxy-logs -Output docs/dev/benchmarks/m4-obfs/proxy-result.json

# v10 上游 streams 首片功能互通（需要临时 Go harness 与上游 streams relay；默认 4096 B，可 -PayloadBytes）
pwsh -NoProfile -File scripts/interop/m3-upstream-run.ps1 -PayloadBytes 4096
pwsh -NoProfile -File scripts/interop/m3-upstream-run.ps1 -PayloadBytes 1048576
```

手动运行（需要自己准备 echo 目标/客户端；relay 与 socks5 分别占一个终端）：

```powershell
%USERPROFILE%/.dotnet/dotnet.exe src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll relay --listen 127.0.0.1:15310 --password <test-password>
%USERPROFILE%/.dotnet/dotnet.exe src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll socks5 --listen 127.0.0.1:1080 --server 127.0.0.1:15310 --password <test-password>
# 然后让支持 SOCKS5 无认证的客户端连接 127.0.0.1:1080；域名由 relay 解析
```

本地 Windows x64：.NET SDK 11.0.101 / runtime 11.0.1，CoreCLR Release。上游 Go 二进制仅在 gitignored 的 `artifacts/m1/upstream` 用于 M2/M4 互通；M3 上游 streams 首片使用临时 Go harness 与只读上游副本（见 [互通说明](evidence/m3-upstream-interop-notes-zh.md)），不签入仓库。
