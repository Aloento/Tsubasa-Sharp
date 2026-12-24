# M2 第一片：外层 FEC 编解码与 CLI 互通证据

状态：**已实现并验证的范围有限**（2026-12-24）。本文件只证明 v2 明文 UDP、`capabilities=0` 下的外层 FEC 编解码与点对点互通；不代表 M2 全部完成，也不表示 G1/G4/G5 通过。上游参照：`C:/CaChe/tsubasa-ref` 提交 `808c8d6b231d4e1fc29f75843717d72ce63227ff`（只读）。

## 1. 实现范围

- `TunnelFrame` / `TunnelFrameCodec`：增加 FECDATA (`0x07`)、FECREPAIR (`0x08`)、NACK (`0x0D`) 的字段与编解码；保留字段和 want-report 标志通过 `JoinFields` 处理。NACK 仅提供线格式编解码，**尚未有发送/响应运行时**。
- `FecStripeDecoder`（`src/TsubasaSharp.Crypto/Fec/FecStripeDecoder.cs`）：按 generation 缓存外部源符号与修复方程，按显式 seed 生成与上游一致的 xorshift 系数，高斯消元恢复缺失源；去重 seed、限制每代 `k+8` 个方程、按打开顺序淘汰、已解/已淘汰代不再交付。公开 API：`AddSource(uint,int,ReadOnlySpan<byte>)`、`AddRepair(uint,int,int,uint,ReadOnlySpan<byte>)`、`OpenGenerations`、`OldestGeneration`、`Clear`。返回记录 `FecRecoveredSymbol(Generation, SourceIndex, Payload, Reconstructed)`。
- `OuterFecSender` / `OuterFecReceiver`（`src/TsubasaSharp.Protocol/OuterFec.cs`）：把 DATA/FRAG 内层帧包装为 FECDATA；满 `--fec-gen` 或 `Flush()` 时生成设定数量的 FECREPAIR，系数使用 `FecStripeEncoder.RepairSeed(gen, r)`；解码侧把 FECDATA/FECREPAIR 交给 decoder，并将恢复出的内层 DATA/FRAG 交给分片重组。非线程安全，由会话单接收循环调用。
- CLI：`client` / `server` 新增 `--fec[=N]`、`--fec-repairs N`、`--fec-gen N`。默认关闭（`repairs=0`），`capabilities` 仍为 `0x0`。开启时数据帧预算缩为 1150 字节、分片载荷 1144 字节，最大内层 1157 字节：FECDATA 密文数据报 1192 字节、最大 FECREPAIR 密文数据报 1200 字节；每 20 ms 定时 flush 未满代。收发日志会记录 `fec recovered symbols=N`。
- 只实现 v2 明文 UDP 的外层 FEC；**不是** streams 的混合 FEC，也未实现 HARQ/NACK 重传、重排缓冲、包大小探测、自适应冗余、PQ、carry 或 QUIC/obfs。FEC 仅向前纠错，丢失超过修复能力时仍会丢包，没有应用层重传。

## 2. 与上游的 KAT 和测试（Release，全绿）

本地命令（PowerShell）：

```powershell
%USERPROFILE%/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo
%USERPROFILE%/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build --nologo --verbosity minimal
```

结果：**93 / 93 通过**（0 失败、0 跳过），0 警告、0 错误。其中 `TsubasaSharp.Crypto.Tests` 38 项、`TsubasaSharp.Protocol.Tests` 55 项；M2 新增 27 项：`FecDecoderTests` 11、`FecFrameTests` 7、`OuterFecTests` 7，以及 FEC flusher 会话生命周期回归修复后新增的 `CliSessionLifetimeTests` 2 项。M1 原有 66 项（Crypto 27 + Protocol 39）继续通过。最终代码为 `456f2fc`；完整范围与回归见 [M2 报告](../m2-report.md)。

### 2.1 解码 oracle 向量

`tests/TsubasaSharp.Crypto.Tests/Vectors/fec-decoder-kat.json`（283,584 字节，schema 1）由上游 `fec.NewEncoder/NewDecoder` 在临时副本生成。覆盖 5 个场景：

1. `varied-lengths-losses-1-2-3`：不同长度与 1/2/3 个丢失；
2. `all-sources-lost-k-repairs`：k=8 全部源被丢弃、仅修复恢复全部；
3. `mixed-order-duplicates`：FECDATA/FECREPAIR 混合顺序与重复注入；
4. `multiple-generations-interleaved`：多代交错及未关闭代；
5. `k-256-varied-lengths-partial-loss`：k=256、不同长度、24 个丢失。

`FecDecoderTests.UpstreamOracleVectors_ReplayExactlyWithoutDuplicateEmissions` 逐步重放并比对上游交付的源序号与负载；最终一次通过。其余 10 项覆盖：已有编码器丢失模式往返、空负载源即时交付、秩不足不提前求解、seed 去重与 `k+8` 上限、源/修复尺寸不一致拒绝、畸形输入不建代、FIFO 淘汰与已解/已淘汰代静默、连续淘汰不泄漏旧代、构造参数校验、调用方缓冲拷贝与显式 seed。

已知边界（来自 oracle 产生过程与测试）：

- 基线 xorshift 系数关于 32 位 seed 线性，至多约 33 个独立方程；因此 k=256 且全部源丢失不能用该基线系数恢复，KAT 仅覆盖 k=256 的部分丢失（最多可恢复约 33 个）与 k=8 的全部丢失。这是沿用上游基线 FEC 的固有限制，改为其他系数族会破坏线兼容。
- 上游 decoder 对“直接收到的空负载源”以 nil 处理并延迟求解；C# 实现把空负载视为已到达符号并可立即交付（回归测试 `ReceivedEmptyPayload_IsPresentAndDoesNotNeedAnExtraRepair`）。上游 KAT 的时序场景避免直接收到空符号；丢失空负载仍覆盖。记录为兼容性差异，M2 CLI 实际转发空应用数据报时可能观察到该差异。
- `AddRepair` 的 `repairIndex` 只是元数据（上游线格式没有修复序号，以 seed 区分修复）；`OuterFecReceiver` 校验 `FecE == Data.Length` 后传入 0。
- 解码器只保留 32 代、依打开顺序淘汰；不支持 HARQ 短缺报告、统计计数接口、年龄过期或持久化。

生成命令（在临时上游副本中执行；本仓库不包含上游源码）：将 `benchmarks/oracle-upstream/m2/fec_decoder_kat_test.go` 复制到临时副本 `internal/fec/`，设置 `FEC_DECODER_KAT_OUT=<repo>/tests/TsubasaSharp.Crypto.Tests/Vectors/fec-decoder-kat.json`，运行 `go test ./internal/fec -run "^TestGenerateFecDecoderKAT$" -count=1 -v`。

### 2.2 帧格式 oracle 向量

`tests/TsubasaSharp.Protocol.Tests/Vectors/m2-fec-frames-kat.json` 含 15 个上游 `internal/frame` 导出的构造结果：4 个 FECDATA、5 个 FECREPAIR、6 个 NACK；`FecFrameTests` 7 项做逐字节比对，并验证字段/report 标志往返、补齐、截断/畸形帧不抛异常、NACK 零项/重复/255 上限。生成方式：将 `benchmarks/oracle-upstream/m2/m2_fec_frame_kat_generator_test.go` 复制到临时副本 `internal/frame/`，设置 `M2_FEC_FRAME_KAT_OUT` 后运行 `go test ./internal/frame -run TestGenerateM2FecFrameKAT -count=1 -v`。

### 2.3 外层 FEC 集成测试

`OuterFecTests` 7 项：MTU 预算（内层 1157 / DATA 载荷 1150 / FRAG 载荷 1144 / 源密文帧 1192 / 修复密文帧 1200）；满负载 1157 字节经丢源后由修复恢复；满代丢 1 源恢复；未满代 Flush 丢 2 源恢复；两个满代倒序/重复注入共恢复 2 源且不重复交付；非法外层帧忽略与空 Flush；修复数大于源数时只发有效修复。

## 3. 与上游 CLI 的端到端互通

脚本：`scripts/interop/run-m2-fec-interop.ps1`（本地回环，用已完成端口的 `pwsh` 启动子进程，finally 清理）。最终代码 `456f2fc` 上重新运行并刷新日志（我方 CLI DLL SHA-256 `D7707185E37B4CE8616D6E6146D08EE7CDF95DBC738118928E2BB03149BD46FE`）；运行日志：`m2-fec-interop-run.log`，双方向对端日志在 `m2-fec-logs/`。

- 场景 A：我方 `client --fec-repairs 1 --fec-gen 4` → 上游 `tsubasa-server -fec -fec-gen 16 -fec-min 1 -harq=false -window none` → UDP echo；6 个尺寸 1、64、1100、1300、3000、9000 字节全部一次尝试通过。上游日志 `fec=true`。
- 场景 B：上游 `tsubasa-client -fec=true -fec-gen 16 -fec-min 1 -harq=false -window none ...` → 我方 `server --fec-repairs 1 --fec-gen 4` → UDP echo；同 6 个尺寸全部一次通过，上游日志 `fec=true`。

注意：该脚本的本地回环通常不丢包，只证明双方接受并正确处理启用 FEC 后的线格式、代关闭/Flush、收发路径与应用数据报往返；**实际“丢失源后由对方使用 FECREPAIR 恢复”的注入实验**见独立证据 [m2-fec-loss-evidence.md](m2-fec-loss-evidence.md)：4 条方向/场景全部 PASS（4 场景 / 23 条检查，退出时进程清理完成），覆盖我方 client/server 与上游 server/client 之间精确丢弃一个源数据报后由修复恢复并得到一次精确回显。日志 `m2-fec-loss-run.log` 与逐场景证据同目录；该实验由最终代码 `456f2fc` 产生，只丢一个源、HARQ 关闭、本地回环，具体见证与限制见该文件。

## 4. 明确未完成 / 未声明

- 未实现 HARQ NACK 运行时、重排缓冲（reorder）、包大小窗口探测、自适应冗余；未做 CLI 的 0 分配或吞吐基准，FEC 解码路径与 CLI 仍有堆分配。NACK 目前仅编解码，不是可工作的重传机制。
- 未实现 streams 及其混合系数 FEC；未启用 caps 的 stream/datagram 位。
- 未新增 M2 的 G1（受限 UDP goodput 对上游几何平均 ≥110%）、G4（CPU s/GB ≤90%）或 G5 性能结果。M0 的 UDP 批量 I/O pps 负结果、Android UI 缺失、真实产品服务器/客户端 AOT 仍按 M0 报告与计划单独跟踪。
- 上述本地互通、注入实验与负向复测仅在 Windows 回环、本机 .NET 11.0.1 / CoreCLR 上完成；未在 E1/E2 上做 M2 网络测试（本轮无远端改动）。独立 CLI NativeAOT 冒烟由 GitHub Actions 在 Windows/Linux x64 通过（run `51485260649`，[证据](m1-cli-aot-456f2fc/summary.md)）；它不是上述 FEC 互通的 AOT 复测，也不是数据面吞吐或 0 分配证据。
