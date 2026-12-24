# M5 fake-TCP 加固切片基准与验证结果

记录时间：2026-12-24（Europe/Paris，portable 结果于 19:23 左右采样；E1 raw 结果于 19:40–19:42 补充）。捕获时位于历史重写前的清理中间提交 `1f65765`；加固源文件/测试与文档最终随清理后的新根提交发布（旧 SHA 仅开发过程标识）。

## 1. Portable 测试

环境：Windows 本地，.NET SDK 11.0.101（`net11.0`，C#15），Release。命令：

```powershell
dotnet test tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj -c Release --nologo
dotnet test TsubasaSharp.slnx -c Release --nologo -v:minimal
```

结果：

- `TsubasaSharp.FakeTcp.Tests`：**83 通过 / 0 失败 / 0 跳过**（原 62 项 + 新增 21 项）。其中 `ReliableTcpTests` 20 项，`ReliableTcpConcurrencyTests` 1 项。
- 整个 `TsubasaSharp.slnx`：**617 通过 / 0 失败 / 0 跳过**（10 个测试程序集；原 596 项保持通过 + 新增 21 项）。

| 测试程序集 | 通过数 |
|---|---:|
| TsubasaSharp.FakeTcp.Tests | 83 |
| TsubasaSharp.Protocol.Tests | 124 |
| TsubasaSharp.Look.Tests | 117 |
| TsubasaSharp.Config.Tests | 94 |
| TsubasaSharp.Carrier.Tests | 45 |
| TsubasaSharp.Socks5.Tests | 44 |
| TsubasaSharp.Crypto.Tests | 38 |
| TsubasaSharp.Streams.Tests | 26 |
| TsubasaSharp.Obfs.Tests | 24 |
| TsubasaSharp.UpstreamStreams.Tests | 22 |
| **合计** | **617** |

## 2. 并发丢包仿真（portable，确定性）

测试：`ReliableTcpConcurrencyTests.ConcurrentLossyFlows_CompleteExactlyOnce_AndReleaseResources`。

模型：

- 16 个 flow 在 `Task.Run` 并发执行，共用服务端端口 `45230`，客户端端口 `41000..41015`；每流 seed = `0x51A7 + flow * 104729`，虚拟时钟步长 5ms；
- 每流双向各 12 个 datagram，长度 1–300 字节（每流每方向长度分布由 seed 决定），`ReliableTcpOptions`：发送缓存 4096B/64 段、接收重组 4096B/64 段、交付队列 64、发件队列 256、RTO 20ms→200ms；
- 每个发出的包独立复制判定：20% 概率产生第二份副本；每份副本独立 28% 丢失；存活副本延迟 1–4 个 tick（5–20ms），因此会重排；
- 每个端点每 tick 调用 `OnTick(now)` 并排空 `TryDequeueOutgoing`；所有数据收发完毕后两端按 FIN 流程关闭；最多 20000 tick（100s 虚拟时间）必须完成，assert 数据逐字节一致且只交付一次；
- 断言每个 flow：两端 `Closed`、非 RST、`PendingSendBytes/Segments==0`、`ReceiveBufferedBytes/Segments==0`、`QueuedDatagrams==0`、`OutgoingPackets==0`、`DeliveredDatagrams` 等于应交付数量；任务用 30s 墙钟上限防卡死。

实测输出（测试 `ITestOutputHelper` 输出，已保存到证据日志）：

```text
flows=16 completed=16 max_rounds=114 total_rounds=778 retransmissions=427 duplicates=295 out_of_order=219
```

即 16/16 流完成，最慢 114 tick（约 570ms 虚拟时间），合计 778 tick；共 427 次 RTO 重传、295 个重复段、219 个乱序段，全部流数据完整、缓存归零，无死锁。

## 3. 关键确定性测试点

| 主题 | 代表测试（`ReliableTcpTests`） |
|---|---|
| 握手与旧 Endpoint 字节一致 | `Handshake_MatchesLegacyEndpointWireBytes_AndEstablishes` |
| RTO 重传、退避与上限 | `Rto_RetransmitsDroppedData_WithNewIpId_ThenAckCompletes`, `Rto_BacksOffExponentially_AndCapsAtMaxRto` |
| 乱序、重复、丢包×重排 | `OutOfOrder_AndDuplicate_AreReassembledAndAckedCumulatively`, `Duplicate_IsDeliveredOnce_AndAckedAgain`, `LossReorderDuplicate_DeterministicRecovery_DeliversEverythingExactlyOnce` |
| 发送/接收缓存边界 | `SendBuffer_IsBoundedByBytesAndSegments_AndRecoversAfterAck`, `ReceiveReassembly_HonorsCountOrByteBound_AndRecoversByRetransmission` |
| 交付队列边界 | `DeliveryQueue_IsBounded_AndPumpingResumesOnDuplicateAck` |
| RST 行为 | `Rst_ExpectedCloses_InWindowProbeGetsAck_OutsideIgnored_AndResetPacketIsBuilt` |
| FIN 半关闭/重传/顺序 | `Fin_GracefulClose_AllowsHalfCloseData_AndReachesClosedOnBothSides`, `Fin_BeforeMissingData_IsHeldUntilTheGapFills`, `Fin_LostFinRetransmits_AndGracefullyClosedPeerReacksDuplicateFin` |
| 序号回绕 | `SequenceNumbers_WrapAcrossDataAndFin_WithOutOfOrderRecovery` |
| SYN/SYN-ACK 重传 | `Syn_AndSynAck_AreRetransmittedOnRto`, `LostThirdHandshakeAck_IsRecoveredFromEstablishedClientOnRetransmittedSynAck` |
| 生命周期/错误输入 | `Options_AreValidated`, `Lifecycle_Guards_AndMalformedOrForeignPacketsAreIgnored` |

## 4. Linux raw-socket / E1（已通过，范围有限）

**E1 真机 raw harness 通过**：2026-12-24T18:40:32Z 开始，E1（SSH 目标脱敏，不在仓库记录），Linux `7.0.0-1013-oracle` x86_64，root（CAP_NET_RAW + CAP_NET_ADMIN），loopback `127.0.0.1`。临时 harness（gitignored，非产品 API）：

- 源：`artifacts/ops/m5-hardening/raw-harness/`（同一个 `ReliableTcpEndpoint` + 内部 `RawTcpSocket`）；已 self-contained single-file publish：`artifacts/ops/m5-hardening/publish/linux-x64/TsubasaSharp.FakeTcp.Tests`（约 40 MB，sha256 `6d45725245e4848a9ef04e9a18ce80dfcff225537170b2b97eb916b9cca161df`）；runner：`artifacts/ops/m5-hardening/run-e1-raw.ps1` + `remote-run-e1-raw.sh`（gitignored）；
- 配置：4 个 flow，1 个服务端 raw socket 端口 46321 + 4 个客户端 raw socket 46322..46325；每流 8 个 datagram，基准 512 字节（实际长度 512..556 字节，步长 11），共 32 个 datagram / 17,099 字节；RTO 100ms→400ms；
- 丢包注入是 harness 在接收回调调用 `OnPacket` 前丢弃：每流首 SYN-ACK、首个纯第三握手 ACK、首个首数据段各 1 个（`harness_dropped syn_ack=4 handshake_ack=4 first_data=4`），**不是内核 qdisc/netem 丢包**；
- 实测：`RAW-RELIABLE PASS`；`flows=4 datagrams_per_flow=8 verified_datagrams=32 verified_bytes=17099 server_echoed_datagrams=32 server_echoed_bytes=17099 all_closed_with_empty_buffers=True completed=True`；每条流 `sent=8 received=8/8 state=Closed retransmissions=2 duplicates=0 out_of_order=0 sent_segments=10 acks_sent=10`；合计 `client_retransmissions=8 server_retransmissions=0 client_duplicates=0 server_duplicates=0 client_out_of_order=0 server_out_of_order=28`；`cleanup=ok HARNESS_EXIT=0`；
- `all_closed_with_empty_buffers` 对客户端断言 pending send、receive buffer、delivery queue、outgoing queue 为空；对服务端 peer 只断言 pending send 与 receive buffer（未单独断言其 delivery/outgoing 队列）；两端均 `Closed` 且非 RST；
- 清理：`iptables -S OUTPUT` 与 `nft list tables` 运行前后完全一致（2 条 OUTPUT 规则、4 张既有表）；`TEMP_REMOVE=OK`，tagged iptables/nft 计数 0，无相关进程。独立 SSH 复核（18:40:49Z）再次确认 `TEMP_DIR_ABSENT`、无 `tsubasa-faketcp-rst-drop`、无 `tsubasa_faketcp_*`、无相关进程、iptables/nft 与基线一致；完整日志见 `docs/dev/evidence/m5-faketcp-hardening/e1-raw-run.log` 与 `e1-post-verify.log`；
- 限制：仅 E1 loopback + 临时 harness；丢包位于 harness 接收路径而非内核；不含上游互通、跨主机、真实网络、其它 payload 尺寸、吞吐/长时间稳定性；未接入生产 `FakeTcpConnection`；**不构成完整 M5、L4、G2、G7 或 G8 通过结论**。

