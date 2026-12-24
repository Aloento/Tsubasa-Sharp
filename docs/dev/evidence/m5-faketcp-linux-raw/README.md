# M5 fake-TCP — E1 真实运行证据

所有文件均为本轮从 Windows 工作机记录/抓取的原始输出（路径：`docs/dev/evidence/m5-faketcp-linux-raw/`）。

| 文件 | 内容 / 如何解读 |
|---|---|
| `e1-environment.txt` | 运行前 E1 环境与基线（iptables/nft/临时目录/进程）。 |
| `portable-tests.log` | 最终 portable 测试输出：通过 62，失败 0，跳过 0，98 ms。 |
| `self-echo-pass.log` | **E1 真实 raw socket 自环 PASS**：FakeTcpListener.Bind(45123) + FakeTcpConnection.Dial(127.0.0.1:45124→45123) + 8 个 payload（1/37/137/1200/1400/1460/8192/65495）逐一 echo 成功，`SELF-ECHO PASS payload_count=8 listener_echoed=8 cleanup=ok`。运行命令：`sudo -n /tmp/tsubasa-m5-harness/M5FakeTcpHarness self-echo --port 45123 --client-port 45124`。 |
| `upstream-interop-attempt4-wire-watch.log` | **历史失败尝试**：旧 harness 未封装 tunnel DATA 帧，握手成功但数据未被转发。wire 上 SYN/SYN-ACK/ACK、C# 握手 init 270B、server 应答 284B、C# 数据 76B 后无回包；退出码 1。保留用于对照根因。 |
| `upstream-interop-framed-attempt.log` | **upstream 互通 PASS（当前）**：harness 用 `TunnelFrameCodec.BuildData` 封装并解析回包；E1 真实 raw fake-TCP，四个尺寸 8/17/300/1150 全部 `frame_error=None status=Ok equal=true`，`UPSTREAM INTEROP PASS payload_count=4`、`HARNESS_EXIT=0`；server `session up`、UDP echo 收到四尺寸；退出清理后 `/tmp/tsubasa-m5-framed` 不存在、OUTPUT 规则为基线、无相关进程。范围为单向 C# client → upstream fake-TCP server → UDP echo 的 loopback 单流；不是完整 L4/G2/G7/G8 通过。 |
| `python-cbpf-probe.txt` | 诊断期间的 Python raw socket 对照：无 BPF 时能收到自己的 SYN 与内核 RST|ACK；附加与 C# 相同的 8 指令 cBPF（dst port）后只收到匹配 SYN。用于证明 E1 支持 raw socket + cBPF（52 字节 SYN 也能回环）。 |
| `cleanup-verification.txt` | 最终 E1 清理核验（2026-12-24T16:58:36Z）：`rm -rf /tmp/tsubasa-m5-*` 后无 /tmp/tsubasa-m5-*；iptables OUTPUT 回到基线且全表无 `tsubasa-faketcp-rst-drop`；nft tables 与基线一致且无 `tsubasa_faketcp`；无 M5 相关进程。 |

## 溯源与哈希

- E1 自环通过和 upstream 尝试使用的是同一份 linux-x64 单文件发布包 `benchmarks/tmp/m5/publish/linux-x64/M5FakeTcpHarness`，42,933,518 字节，sha256 `fa0156b73b2e7fe6ef526d1819b57f9582ed5a6e22bb359ae7bc24ef59d155e6`。它在修正 `Libc.IP_HDRINCL=3` 之后发布并上传；默认不输出诊断 trace。
- 在那之后、最终交付前，源码中去掉了仅由环境变量开启的临时 trace（`M5_FAKETCP_DEBUG` / `M5_FAKETCP_NO_BPF`），并在 `FakeTcpConnection`/`FakeTcpListener` 暴露 `ReceiveError`、Dial 轮询时快失败，另加了 Linux ABI 常量回归测试。最终源码通过 62/62 portable 测试；自环证据来自上一份发布包（逻辑相同）。
- framed 互通使用最终清理后源码重新发布的 `benchmarks/tmp/m5/publish-framed/linux-x64/M5FakeTcpHarness`（42,934,026 字节，sha256 `EE66127A3279BF0F73548A3D00F4720BAA673ABB81E1317909A87B436F4C954B`），附加了 harness 侧的 DATA 帧封装与解析；由 `scripts/interop/m5-faketcp/run-e1-framed-interop.ps1` 在 E1 上以 root 运行，upstream server 二进制哈希与上条相同。运行后的清理结果为 `CLEANUP_DONE`（见日志）。
- KAT JSON sha256 `3440d93f96a8e1396b2e884667c414d4b11b0f071392073051ffae4feaac05b6`。
- upstream server 二进制 sha256 `cffc0a8fa95903982b3328edbc089c9c64a71757ea666820bd5e074634a3144f`（11039778 字节 ELF；来自 upstream 808c8d6 的临时副本构建，artifacts/m5/upstream-linux 被 gitignore）。
- E1 调试期间的中间日志（误用 IP_HDRINCL=2 时的 trace、NO_BPF 噪音日志、被 timeout 强杀后的规则状态等）未保留在仓库中；关键结论写在 `docs/dev/specs/m5-faketcp-slice-zh.md`。其中一次 `timeout` 强杀留下的 45123/45124 两条规则已用精确 `iptables -w -D OUTPUT -p tcp --sport <port> --tcp-flags RST RST -m comment --comment tsubasa-faketcp-rst-drop -j DROP` 删除，最后一次运行后又核对为基线。
- E1 上只使用 `/tmp/tsubasa-m5-*` 临时文件；最终清理后全部不存在。E2 未触碰。

