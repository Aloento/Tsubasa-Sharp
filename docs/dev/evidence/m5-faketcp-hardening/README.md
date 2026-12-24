# M5 fake-TCP 加固切片证据（portable + E1 raw）

记录时间：2026-12-24（Europe/Paris；portable 日志约 19:23，E1 raw 结果 19:40–19:42 补充）。捕获时位于历史重写前的清理中间提交 `1f65765`；本轮新增、最终随清理后的新根提交发布的 4 个源/测试文件：

- `src/TsubasaSharp.FakeTcp/ReliableTcpEndpoint.cs`
- `src/TsubasaSharp.FakeTcp/ReliableTcpOptions.cs`
- `tests/TsubasaSharp.FakeTcp.Tests/ReliableTcpTests.cs`
- `tests/TsubasaSharp.FakeTcp.Tests/ReliableTcpConcurrencyTests.cs`

本工作流未 commit/push，也未修改 docs/PLAN、README、旧 scripts 或已有证据文件。

## 文件

| 文件 | 内容 |
|---|---|
| `faketcp-tests.log` | `dotnet test tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj -c Release --no-build --nologo --logger "console;verbosity=detailed"` 的完整控制台日志副本；**83 通过 / 0 失败 / 0 跳过**；含并发仿真输出 `flows=16 completed=16 max_rounds=114 total_rounds=778 retransmissions=427 duplicates=295 out_of_order=219` |
| `full-tests.log` | `dotnet test TsubasaSharp.slnx -c Release --nologo -v:minimal` 的完整控制台日志副本；10 个测试程序集共 **617 通过 / 0 失败 / 0 跳过** |
| `e1-raw-run.log` | E1 上真实 raw socket 多流丢包恢复 harness 的运行日志（主机名替换为 `<e1-host>`）；**RAW-RELIABLE PASS**，含前后 iptables/nft 对比与清理核实 |
| `e1-post-verify.log` | harness 结束后的独立 SSH 复核：`/tmp/tsubasa-m5hardening` 不存在、无 tag 规则/表、无相关进程、iptables/nft 基线不变 |

说明：从 `artifacts/ops/m5-hardening/` 的原始日志复制时，把本机仓库绝对路径替换为 `<repo>`；测试结论未改动。原始未脱敏日志仍留在 gitignored 的 `artifacts/ops/m5-hardening/`。

## 复现命令（本地 .NET SDK 11.0.101）

```powershell
dotnet test tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj -c Release --nologo
dotnet test TsubasaSharp.slnx -c Release --nologo -v:minimal
```

## Linux raw-socket / E1 状态（已运行，通过）

- 时间/环境：2026-12-24T18:40:32Z 开始，E1（SSH 目标脱敏，不在仓库记录），Linux `7.0.0-1013-oracle` x86_64，uid 0（root，CAP_NET_RAW + CAP_NET_ADMIN），loopback。获得 lead 明确 free 后一次性运行；未使用 E2。
- harness（gitignored，非产品 API）：`artifacts/ops/m5-hardening/raw-harness/`，self-contained single-file publish 到 `artifacts/ops/m5-hardening/publish/linux-x64/TsubasaSharp.FakeTcp.Tests`（约 40 MB，sha256 `6d45725245e4848a9ef04e9a18ce80dfcff225537170b2b97eb916b9cca161df`）；runner `run-e1-raw.ps1` + `remote-run-e1-raw.sh`。
- 工作负载：4 条并发流，服务端 raw socket 端口 46321，客户端 raw socket 端口 46322..46325；每流 8 个 datagram，基准 512 字节（实际 512..556 字节，步长 11），合计 32 个 datagram / 17,099 字节；RTO 100ms→400ms。
- 丢包注入：每流在 harness 接收回调调用 `OnPacket` 前丢 1 个首 SYN-ACK、1 个纯第三握手 ACK、1 个首数据段（`harness_dropped syn_ack=4 handshake_ack=4 first_data=4`）；这是 harness 级注入，不是内核 qdisc/netem 丢包。
- 实测结果：`RAW-RELIABLE PASS`；`flows=4 datagrams_per_flow=8 verified_datagrams=32 verified_bytes=17099 server_echoed_datagrams=32 server_echoed_bytes=17099 all_closed_with_empty_buffers=True completed=True`；每条流 `sent=8 received=8/8 state=Closed retransmissions=2 duplicates=0 out_of_order=0 sent_segments=10 acks_sent=10`；合计 `client_retransmissions=8 server_retransmissions=0 client_duplicates=0 server_duplicates=0 client_out_of_order=0 server_out_of_order=28`；`cleanup=ok HARNESS_EXIT=0`。
- `all_closed_with_empty_buffers` 的断言范围：客户端 pending send / receive buffer / delivery queue / outgoing queue 为空；服务端 peer 断言 pending send 与 receive buffer 为空（未单独断言其 delivery/outgoing 队列）；两端 `Closed` 且非 RST。
- 清理核实：运行前后 `iptables -S OUTPUT`（2 条基线规则）与 `nft list tables`（4 张既有表）完全一致；18:40:35Z runner 报告 `TEMP_REMOVE=OK`、`tagged_iptables_count=0`、`tagged_nft_count=0`、无相关进程；18:40:49Z 独立 SSH 再次确认 `TEMP_DIR_ABSENT`、无 `/tmp/tsubasa-m5*`、无 tag 规则/表、无 `M5ReliableRawHarness`/`tsubasa-server`/`udp_echo` 进程。仅使用了 `/tmp/tsubasa-m5hardening`，已删除。
- 发布状态：E1 运行与日志捕获时为旧清理中间提交 `1f65765`；4 个加固源/测试文件与 spec/benchmark/本证据最终随清理后的新根提交发布，旧 SHA 仅开发过程标识。未修改 docs/PLAN、README、旧 scripts 或已有证据文件。
- 脱敏：仅把 `e1-raw-run.log` 中主机名替换为 `<e1-host>`；原始 gitignored 日志留在 `artifacts/ops/m5-hardening/e1-raw-run.log` 与 `e1-raw-post-verify.log`。
- 限制：仅 E1 loopback + 临时 harness 的一次 4 流 × 8 datagram 结果；丢包在 harness 接收路径而非内核；不含上游互通、跨主机、真实网络、其它尺寸、吞吐或长时间稳定性；未接入生产 `FakeTcpConnection`。**不构成完整 M5、L4、G2、G7 或 G8 通过证据**。
