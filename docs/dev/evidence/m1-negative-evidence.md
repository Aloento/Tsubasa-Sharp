# M1 端到端负向回归证据（丢包重试、回放、错误口令）

- 日期：2026-12-24（Europe/Paris）；Windows / PowerShell 7 / .NET 11；本地 IPv4 loopback。
- 这是对 [M1 协议核心交付记录](m1-protocol-core.md) 的补测。没有修改 CLI 或 Protocol 产品代码，没有添加测试项目或编辑 `TsubasaSharp.slnx`；没有 git commit/push。
- 测试使用缓存的上游 Go oracle 二进制 `artifacts/m1/upstream/tsubasa-client.exe`、`tsubasa-server.exe` 和 [udp-echo.ps1](../../../scripts/interop/udp-echo.ps1) 回显 fixture。上游副本只作行为 oracle。

## 文件

| 作用 | 路径 |
|---|---|
| 四项负向场景脚本 | [run-m1-negative.ps1](../../../scripts/interop/run-m1-negative.ps1) |
| 本机故障注入 UDP 代理启动器 | [m1-fault-proxy.ps1](../../../scripts/interop/m1-fault-proxy.ps1) |
| 代理实现（运行期由 `Add-Type` 编译，不解密流量） | [m1-fault-proxy.cs](../../../scripts/interop/m1-fault-proxy.cs) |
| 完整原始运行输出（PASS/FAIL 与每条断言） | `m1-negative-run.log` |
| 各进程 stdout/stderr 原始日志 | 同目录 `m1-negative-{loss-client,loss-server,wrong-password-client,wrong-password-server}-*.log` |

代理支持两类故障：`-DropFirstInit` / `-DropFirstResponse` 各丢弃一个握手数据报；控制口接收 `replay-client` / `replay-server` 时，将捕获的完整加密数据报从**同一方向的原有源 UDP 端口**重发给目标，另支持 `capture-next-client` 在需要时重新捕获下一条客户端 DATA。它只按长度、方向及握手状态做转发/丢弃/计数，不接触密钥或明文。

## 命令与总结果

在 `<repo>` 根目录执行（默认先构建 CLI Release，再运行四个场景）：

```powershell
pwsh -NoProfile -File scripts/interop/run-m1-negative.ps1 *>&1 | Tee-Object -FilePath docs/dev/evidence/m1-negative-run.log
```

- 退出码：**0**。
- 末行：`M1_NEGATIVE_RESULT PASS scenarios=4 checks=41 elapsed_ms=19339`（含约 3.6 秒 CLI Release 构建，41 条断言全部 PASS）。清理：`M1_NEGATIVE_CLEANUP_OK all tracked processes exited`。
- 加 `-SkipBuild` 的相同运行也为 `PASS scenarios=4 checks=41`，约 15.3 秒（未重新构建）。两种运行总耗时均远低于 90 秒目标。
- 如缺少上游二进制，脚本会从 `benchmarks/tmp/tsubasa-oracle` 构建到 `artifacts/m1/upstream`；如缺少上游源码则报错退出，不下载依赖。所有启动的进程记录在追踪表，场景结束与脚本 `finally` 均调用 `Stop-Process -Force` 并等待退出；没有遗留本次测试进程。

## 场景 A：我方 client 握手丢首个 init 和 response，随后验证客户端侧回放拒绝

拓扑：`应用 UDP 探针 -> 我方 client -> 故障代理 -> 上游 Go server -> UDP echo fixture`。代理参数 `-DropFirstInit -DropFirstResponse`。我方 client 使用 `--password <正确口令>`。首个应用数据报在握手未完成时只发送一次，由我方 client 的 outbound 队列在会话建立后发出。

断言与证据（见 A 客户端日志、A 代理日志、A 回显日志）：

- 代理 `initDropped=1`、`responseDropped=1`；转发成功的 init 为 `2` 个且临时公钥指纹不同（`distinctForwardedInits=2`），证明经历了新握手重试而不是复用同一 init。
- 我方 client 日志出现 2 条 `handshake attempt N ... no usable response within ...; retrying with a fresh init`，最终 `client: established ...` 恰好 1 次；首个回显在 911 ms 内完成。
- 代理捕获到了双向加密 DATA（各 97 字节；最小回显请求线长 90 字节）；上游 echo fixture 恰有 1 条请求记录。
- **客户端侧回放**：代理执行 `replay-server`，把我方 client 刚刚已成功处理的加密响应 DATA 原样从原代理端口重发给 client。随后 700 ms 内应用 UDP 探针没有收到任何数据报（`no app datagram for 700 ms after replay`）；客户端仍存活、无 `error:` 日志、established 仍为 1，回放没有引起重连或新会话。
- 回放之后用同一应用 socket 发送一个不同载荷，23 ms 内收到回显；总请求数变 2，`clientPackets=2 serverPackets=2`，证明会话没有因回放被破坏、新计数器正常前进。
- 结论边界：这是由**我方 client** 的会话 `Session.Open` 在认证和数据报新鲜度检查处拒绝已经消费过的 DATA；客户端日志不另行打印 replay 行（`TunnelDatagramReceiver.TryAccept` 静默返回 false），因此证据是“无第二次应用投递 + 会话仍可用”，不是应用层日志出现拒绝原因。

## 场景 B：上游 client 对我方 server 握手丢首个 init 和 response，随后验证服务端侧回放拒绝

拓扑：`上游 Go client -> 故障代理 -> 我方 server -> UDP echo fixture`。我方 `server --password <正确口令>`；上游 Go client 带 `-window none -calibrate=false -pmtu=false -fec=false -reorder=false -keepalive 0 -paths 1 -obfs=false -password <正确口令> -v`。代理同样 `-DropFirstInit -DropFirstResponse`。

断言与证据（见 B 服务端日志、B 上游客户端日志、B 代理日志、B 回显日志）：

- 代理 `initDropped=1`、`responseDropped=1`，`forwardedInits=2`、`distinctForwardedInits=2`；上游 client 最终 `tunnel up, session ...` 恰好 1 次。
- 我方 server 日志有 **2 条** `session <sid> established peer=...`：第一条对应上游第 2 次 init 已被我方接受，但代理按计划丢弃了该响应，客户端未得到密钥；第二条是上游第 3 次新 init 在恢复后的成功会话。第一个是响应丢失导致的孤儿会话（基线服务端没有空闲清理，属已知限制），不是同一 init 被接受两次；上游 client 仍只建立一个有效会话。
- 第一次回显 17 ms 完成，echo fixture 请求数 0 -> 1。随后控制代理 `capture-next-client` 重新武装捕获；上游 client 第二次回显 21 ms 完成，捕获到的客户端 DATA 为 107 字节（最小回显请求线长 90），echo fixture 请求数 1 -> 2。
- **服务端侧回放**：代理执行 `replay-client`，把这条代表第二次回显请求的加密 DATA 从原代理源端口原样重发给我方 server。随后 700 ms 内应用探针无任何回显（`stray=False`），echo fixture 请求数保持 **2**（无新增上游请求），我方 server 的 established 数保持 **2**（无新会话）、进程存活、日志无 `error:`。
- 回放后第三个不同载荷的回显 25 ms 完成，echo fixture 请求数变为 **3**；`clientPackets=18 serverPackets=3 replayClient=1 replayServer=0`，证明被拒绝的回放未破坏正常路径。
- 结论边界：这是由**我方 server** 的 `Session.Open` 在 AEAD 认证成功后的 `(phase=0, path=0)` 重放窗口拒绝重复 DATA；服务端静默丢弃无效数据报，因此没有专门的 replay 日志行，证据是上游回显请求数和应用投递均没有增加、且后续合法流量仍可收发。代理回放的是已认证的原始密文（不是伪造或新计数器包）。

## 场景 C：错误口令，我方 client -> 上游 Go server

拓扑：`应用 UDP 探针 -> 我方 client -> 上游 Go server -> echo fixture`。上游 server 用正确口令；我方 client 用错误口令 `<test-password>`。发送一次应用数据报后最多等待约 1.5 秒（等 client 记录到第 2 次重试并再收 200 ms）。

断言（见 C 客户端日志、C 上游 server 日志、C 回显日志）：

- 我方 client 有 `handshake attempt 2 ... no usable response within 500 ms; retrying with a fresh init`（第 2 次重试仍在继续）；无 `established`，无 `error:`，进程存活。
- 应用探针没有收到回显；echo fixture 请求数 0；上游 server 日志无 `session ... up for`。客户端口令不匹配表现为“无可信响应并重试”，没有交付应用数据或建立可用会话。

## 场景 D：错误口令，上游 Go client -> 我方 server

拓扑：`应用 UDP 探针 -> 上游 Go client -> 我方 server -> echo fixture`。我方 server 配置错误口令 `<test-password>`；上游 Go client 用正确口令（与 C 对称地让“我方组件”持错误口令）。发送一次应用数据报后等待 1600 ms + 200 ms 探测回显窗口。

断言（见 D 我方 server 日志、D 上游 client 日志、D 回显日志）：

- 我方 server 有 `ready listen=...`，但无 `session <sid> established` 行、无 `error:`，进程存活。
- 上游 Go client 无 `tunnel up, session`，应用探针无回显，echo fixture 请求数 0；双方进程均仍存活但未建立会话。

## 断言统计与限制

| 场景 | 断言数 | 结果 |
|---|---:|---|
| A（握手丢包容错 + 我方客户端回放拒绝） | 13 | PASS |
| B（握手丢包容错 + 我方服务端回放拒绝） | 16 | PASS |
| C（我方 client 错误口令） | 6 | PASS |
| D（我方 server 错误口令） | 6 | PASS |
| 合计 | 41 | PASS，exit 0 |

以上逐条 `ASSERT PASS` 计数直接提取自 `m1-negative-run.log`：13 + 16 + 6 + 6 = 41，与末行 `checks=41` 一致。

限制与未声称的能力：

- **仅握手丢包重试，不是数据面可靠性**：代理只丢第一个握手 init 和第一个握手 response。M1 baseline 没有 DATA 重传/FEC/NACK，未测试会话建立后的丢包、乱序或拥塞恢复，也不声称可靠投递。
- 回放只覆盖重复已消费的 DATA（客户端方向和服务器方向各一个原始密文）；没有覆盖未来计数器、篡改后重放（库单测覆盖 AEAD 篡改）、多路径/phase1 端到端或长期重放窗口边界（8128 边界在单测）。
- 场景 B 中代理丢弃已到达我方 server 的握手响应会产生一个孤儿会话（server 不清理无客户端密钥的会话）；`-DropFirstResponse` 代理自身只有 1 个上游目标，不模拟多客户端并发。
- 只在本地 IPv4 loopback、Windows/PowerShell 7、缓存 Go oracle 二进制上验证；不是 CI 单元测试（不依赖 Go 工具链的测试仍为 Protocol 单测）。脚本没有在 Linux/CI 上执行验证。
- 场景 C/D 的等待是有界短窗口；断言针对等待窗口内的日志与回显，不等待完整 5 秒握手超时。
- 清理是对本次启动的进程强制终止并等待退出，不测试 Ctrl+C 的优雅退出路径。
