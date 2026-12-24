# M3 上游 streams 互通证据备注（中文）

日期：2026-12-24。上游快照：`C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`。

## 测试命令与真实结果

- `dotnet build src/TsubasaSharp.UpstreamStreams/TsubasaSharp.UpstreamStreams.csproj -c Release --nologo -v minimal` → 成功，0 警告 / 0 错误；见 `m3-upstream-build-release.log`。
- `dotnet test tests/TsubasaSharp.UpstreamStreams.Tests/TsubasaSharp.UpstreamStreams.Tests.csproj -c Release --nologo -v minimal` → 22 通过、0 失败、0 跳过；见 `m3-upstream-dotnet-test-release.log`。
- `docs/dev/evidence/m3-upstream-kat-generator-regen.log`：在只读上游目录用 `go test -overlay <temp overlay.json> ./internal/stream -run TestGenerateM3StreamKAT -count=1 -v` 重新生成 KAT 到临时路径。检查产物与 `tests/TsubasaSharp.UpstreamStreams.Tests/Vectors/m3-streams-kat.json` 在忽略 `generatedAtUtc` 后逐内容相等（PowerShell 结构化比较，`True`）：18 uvarints、19 frames、9 packets、2 quirks、18 rejects。
- `scripts/interop/m3-upstream-run.ps1 -PayloadBytes {4096,131072,1048576}` → 均 `INTEROP PASS`，`EXIT=0`；见 `m3-upstream-interop-4096.log`、`m3-upstream-interop-131072.log`、`m3-upstream-interop-1048576.log` 与 `docs/dev/benchmarks/m3-upstream/README.md`。
  实际调用链：C# harness（既有 `TsubasaSharp.Protocol` 握手/会话 + 新库 `TsubasaSharp.UpstreamStreams`）→ 上游 Go `relay.NewServer`（`Config.Streams=true`，本地 TCP echo 为目标）→ 回显 → 原路返回。

## 关键发现：仅 stream TALLY 不够，隧道链路报告字段是必需条件

harness 修复前，4 KiB 回显已经通过，但 128 KiB 在 20 s 读超时（`TaskCanceledException`，EXIT=1）。临时 overlay（只在诊断构建中出现，已删除，不在仓库）在上游 Go 进程内读到以下状态：

    stats={Cwnd:46464 Inflight:45907 Streams:1 Stripes:1 StripePackets:32 DeliveredBytes:0 SentBytes:44537 SentPackets:42 ...}
    conn: pn=32 unacked=0 listed=0 connSent=44043 connPeerMax=33554432 far={largest:32 settled:33 next:33} ...

含义：我们发出的 report-only TALLY 已被上游 stream 层正确处理（`far.settled=33`、`next=33`、`unacked=0`），但上游隧道链路路径估计器没有收到任何链路级交付报告，`DeliveredBytes=0`、`Inflight` 不下降、`Cwnd` 不增长；它停在约 44 KiB 后不再发 STREAM 数据。这不是本库 TALLY 编码问题。

修复只在测试 harness 中：`scripts/interop/m3-upstream-client/Program.cs` 的 `LinkReports` 对每个由 `session.Open` 接纳的入站数据报统计（按 path）最新计数器、包数、线字节数、到达时刻，并在每个发出的隧道明文帧后附带上游 `FieldReport` 字段（tag `0x01`，37 字节值，全大端：`path u8 | ctr u64 | packets u64 | bytes u64 | recvAt u64 | hold u32`）。明文通过 `TunnelFrameCodec.JoinFields` 追加字段并置 fields 标志，再经既有 `Session.Send` 加密。它属于上游 `internal/frame/frame.go:40-123` 与 `link/fields.go:122-176,427-464` 的隧道层协议，不进入 `TsubasaSharp.UpstreamStreams` 产品库。

修复后相同场景立即通过：128 KiB 与 1 MiB 均逐字节一致（见 benchmark 记录）。**集成提醒**：未来 CLI/转发层接入本库时，必须同时实现隧道链路的 `FieldReport`（或等价的上游 link 报告）；只复用握手 `Session` + stream TALLY 会在超过约一个 cwnd 的响应上停滞。

## 未测 / 未声称

- 未测丢包、乱序、时延、跨主机、大文件/长时间稳定性；本次全部为本机 loopback 无丢包环境。
- 未测上游客户端连接本库的服务器角色互通（服务端路径只跑了单元测试）。
- Go harness 直接调用上游 `relay` 包（`Config.Streams=true`、自定义 `Dial` 以允许 loopback 目标，`TsubasaSharp` 测试用）。`cmd/tsubasa-server` 没有 `-streams` 开关，因此没有用上游 CLI 二进制来开 relay；`tsubasa-tun` 的 `-streams` 不属于本次实测范围。上游 relay 默认可能禁止 loopback 目标，harness 的 `Dial` 明确允许了本机 echo 地址。
- 无性能基准声明；elapsed_ms 是单次 loopback 功能测量，仅用于证明端到端进度与完成。
