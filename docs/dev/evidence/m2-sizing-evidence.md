# M2 重排与包长切片验收证据

- 时间：2026-12-24（Europe/Paris）
- 仓库：`<repo>`；当前 HEAD `e430cdfd560eed817fd7d727599d6289a685c8e5`；本切片改动尚未提交。
- 上游只读参考：`C:/CaChe/tsubasa-ref`，commit `808c8d6`；仅读取 `sizing/sizing.go`、`sizing/sizing_test.go`、`internal/reorder/reorder.go`、`internal/frame/frame.go`、`internal/frame/control_test.go`、`internal/calib/calib.go`、`link/link.go`、`link/fields.go` 等，未复制上游源码进仓库。
- 设计说明：[m2-reorder-sizing-slice-zh.md](../specs/m2-reorder-sizing-slice-zh.md)。

## 1. 改动文件（仅本任务写范围）

新增产品库：`src/TsubasaSharp.Protocol/ReorderBuffer.cs`、`PacketSizing.cs`、`SizeProbeCodec.cs`、`SizeDiscovery.cs`。

新增 CLI：`src/TsubasaSharp.Cli/ReorderConfig.cs`；修改 CLI：`CommandLine.cs`、`Program.cs`、`TunnelDatagram.cs`、`ClientRuntime.cs`、`ServerPeer.cs`、`ServerRuntime.cs`。

新增测试：`tests/TsubasaSharp.Protocol.Tests/ReorderBufferTests.cs`、`CliReorderIntegrationTests.cs`、`CliReorderOptionTests.cs`、`PacketSizingTests.cs`、`SizeProbeCodecTests.cs`、`SizeDiscoveryTests.cs`。

新增脚本/证据：`scripts/interop/m2-reorder-proxy.cs`、`m2-reorder-proxy.ps1`、`m2-reorder-run.py`、`run-m2-reorder.ps1`；`docs/dev/evidence/m2-reorder-*`（runner 生成）、`m2-sizing-evidence.md`（本文件）、`m2-sizing-tests.log`、`m2-reorder-build.log`、`m2-reorder-tests.log`；`docs/dev/specs/m2-reorder-sizing-slice-zh.md`。未修改 slnx、Directory.*、报告/PLAN/README，未 commit/push。

## 2. 实测命令与结果

环境：`DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`，dotnet 为 `%USERPROFILE%/.dotnet/dotnet.exe`。

| 命令 | 结果 | 日志 |
|---|---|---|
| `dotnet build src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj -c Release --nologo -v minimal --no-restore` | **通过**：0 warning / 0 error | `m2-reorder-build.log` |
| `dotnet test TsubasaSharp.slnx -c Release --nologo -v minimal --no-restore` | **通过**：253 passed / 0 failed / 0 skipped；Obfs 24、Protocol 121、Streams 26、Crypto 38、Socks5 44（旧 197 + 新增 56） | `m2-reorder-tests.log` |
| `dotnet test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj -c Release --nologo -v minimal --no-restore --filter 'FullyQualifiedName~PacketSizing|FullyQualifiedName~SizeProbeCodec|FullyQualifiedName~SizeDiscovery'` | **通过**：27 passed / 0 failed（PacketSizing 13、SizeProbeCodec 7、SizeDiscovery 7） | `m2-sizing-tests.log` |
| `dotnet test ... --filter 'FullyQualifiedName~Reorder'`（重排 29 条：ReorderBuffer 15、CliReorderIntegration 4、CliReorderOption 10）与 sizing 过滤合并的那次定向运行 | **通过**：56 passed / 0 failed / 0 skipped | 无独立日志；全量 Protocol 121 条已覆盖 |
| `./scripts/interop/run-m2-reorder.ps1 -Timeout 20` | **通过**：5 scenarios / **30 checks** / cleanupFailures=0 | [m2-reorder-evidence.md](m2-reorder-evidence.md)、`m2-reorder-run.log` |

重排 loopback 结果（Release CoreCLR；代理显式把同一方向 3 个数据报按到达序 hold，再以 `order=1..2,0` 释放；每个场景 stats `batches=1 heldPackets=3 releasedPackets=3 held=0`，hold/release 字节多重集一致，echo 3×160 B）：

| 场景 | 拓扑/方向 | 接收侧重排 | 应用回显索引 |
|---|---|---|---|
| r1 | 我方 client → 我方 server / c2s | 两端 on | [0,1,2] |
| r2 | 我方 client → 我方 server / c2s | 两端 off（旧基线） | [1,2,0] |
| r3 | 上游 client → 我方 server / c2s | 我方 server on | [0,1,2] |
| r4 | 我方 client → 上游 server / s2c | 我方 client on | [0,1,2] |
| r5 | 我方 client → 上游 server / s2c | 我方 client off（旧基线） | [1,2,0] |

r1/r2 hold 字节为 3×213；r3 为 3×221；r4/r5 为 [218,213,213]。r1/r2 同时开启我方 FEC gen=4 repairs=1 + HARQ；r3/r4/r5 同时开启上游 FEC gen=4 + HARQ；代理按 ≥80 B 才进批次，80 B 以下控制/ACK 立即转发。原始日志和 30 条断言见 [m2-reorder-evidence.md](m2-reorder-evidence.md)。先前两次失败运行是 harness 缺陷（第一个数据报触发我方 client 懒握手；warmup 与测量用了不同应用 UDP socket，导致第二次握手被代理扣住）而非产品失败；修复为复用同一应用 socket，并已保留 `hold/release 字节多重集` 断言防止再次把握手当业务。

## 3. KAT 向量（均为测试断言）

### 3.1 PacketSizing 计划

规范参数：`Overhead=28, DataHeader=3, FragHeader=9, MaxWire=1452, Window=[312,532]`（与上游 `sizing_test.go` 相同，头长用合成值而非线上 7/13）。

| appBytes | Policy | 期望 chunks `(Off,Len,Frag,PadTo)` | 线长 |
|---|---|---|---|
| 100 | Auto | `(0,100,false,103)` | 131 |
| 500 | Auto | `(0,500,false,505)` | 533 |
| 2000 | Auto | `(0,1415,true,1424)`, `(1415,585,true,594)` | 1452, 622 |
| 500 | Split | `(0,500,true,509)` | 537 |
| 0 | Split | `(0,0,true,73)`，使用 `Window=[30,100]` | 101 |

另覆盖：无窗口 `MaxWire=1400` 的 2000 B 拆为 `(0,1363,true,1372)` 与 `(1363,637,true,646)`；`PadUp` 在窗口触顶时抛错而 `Auto` 拆到窗口下方；`Validate` 拒绝 `MaxWire=65508`、`MaxWire=37`（`<=28+9`）、窗口 `[10,1452]`；负 payload 抛 `ArgumentOutOfRangeException`。

### 3.2 SizeProbeCodec 字节向量

- PROBEREQ：`generation=0xDEADBEEF`，specs `[(128,3),(600,2),(1400,1)]`，`padTo=60` → 60 B，前缀 `04 DE AD BE EF 03 00 80 03 02 58 02 05 78 01`，其余全 0；可往返解析。对应上游 `internal/frame/control_test.go`。
- PROBE：`generation=42`，`size=533`，`padTo=505` → 505 B，前缀 `05 00 00 00 2A 02 15`，其余全 0；可往返解析。`BuildProbe(1,1,1)` 仍为 7 B。
- SIZES 字段：`Version=1, Window=(312,532), MaxWire=1452` → 10 B `11 08 00 01 01 38 02 14 05 AC`；`Version=0x1234, Window=(-5,70000), MaxWire=0` 编码为 `11 08 12 34 00 00 FF FF 00 00`（Lo/Hi clamp u16）；10 B 后可跟后续 field，`consumed=10`；错误 tag/len/截断拒绝。
- 255 specs 往返；PROBEREQ 声明数量多于实有字节、PROBE 非 0x05 type、短头均解析失败不抛异常。

### 3.3 SizeDiscoveryTracker 状态转移

- 配置上限 1452、下限 48、repeat 3；`BuildRequest` 把尺寸夹到 `[MinWire,MaxWire]`、去重升序，保留 `(size,3)`；空输入回退 `MinWire`。
- `128 pass, 256 fail, 512 pass, 1452 fail` → `Window=(129,256)`、`MaxWire=512`（配置上限 fail 且有高于窗口的 pass 512）；之后 `1452 pass` 才能使窗口清空（加宽）并恢复 `MaxWire=1452`。
- `64,128` 等全部报告尺寸 pass → 窗口清空为无窗口；只有配置上限本身 pass 才恢复曾降低的 `MaxWire`。
- 仅 fail 无 pass，或只有 drop→pass 没有 pass→fail → 返回 false 且不改状态；重复尺寸的 arrival 合并后决定 pass；`Requested`/`Arrived` 越界抛 `ArgumentOutOfRangeException`。

## 4. 已知缺陷、未完成与未测

- **sizing 未接线**：`PacketSizing`/`SizeProbeCodec`/`SizeDiscoveryTracker` 没有被 CLI 或数据面调用；没有发送 PROBE/PROBEREQ、处理 SIZES 字段、按计划拆分/填充、或据此协商。CLI 仍无 `--sizing` 开关；本次只有库和单测。
- **不是完整 calib**：`SizeDiscoveryTracker` 是保守的粗粒度状态机，没有上游 `Calibrator` 的定时器/采样/随机间隔、canary、统计重试（maxAsk=16、8 次/24 轮等）、上下沿二分或 `discoverMTU`。探测结果只有 `Arrived>0` 即 pass，可能比完整校准器更粗/更保守；未与上游 calib 做差分或模糊测试。
- **重排默认关闭且无协商**：上游默认开启，本切片保持旧行为可复现，显式 `--reorder` 才启用；`capabilities` 仍 0，接收侧重排需在对端自身开关。线格式不变。
- **CLI 未调用 Reset**：`ReorderBuffer.Reset()` 已实现并有单测，但 CLI 当前没有重握手路径调用它；跨重握手复用同一 receiver 会保留旧 head，需未来接线。
- **e2e 未覆盖**：只测 3 包单方向回环（CoreCLR Release），FEC/HARQ 在路径上但未丢包；未在 e2e 覆盖 ring 溢出、AcceptLate、hold 到期、modulo 2^32 回绕、Reset（这些由确定性的 15 条 ReorderBuffer 单测与 4 条 CLI 接收器集成单测覆盖）。未跑 NativeAOT、真实跨机网络或 E1/E2（仅本地回环，未触碰远程）。
- **未实现**：自适应冗余、数据面批处理/缓冲池不在本切片。
- 未找到上游存在字面“3x”包长放大限制；“3×”只在 look 的 QUIC 反放大中出现。本实现遵循 `Repeat` 默认 3、链路 MTU 默认 1452、UDP payload 硬上限 65507，没有自行添加 3× 规则。
