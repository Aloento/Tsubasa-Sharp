# M3 上游 streams 回显互通功能测量

日期：2026-12-24。环境：Windows 10 x64 本机 loopback，.NET 11 Release，上游 `C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`，Go relay 由 `scripts/interop/m3-upstream-relay/main.go` 构建。

这些是**单次功能测量**，不是统计基准，不构成性能或丢包场景结论。命令：`./scripts/interop/m3-upstream-run.ps1 -PayloadBytes <N>`；每个 N 的完整输出见 `docs/dev/evidence/m3-upstream-interop-<N>.log`。

| payload 字节 | echoed 字节 | equal | elapsed_ms | SHA-256（与发送载荷相同） |
|---:|---:|:---:|---:|---|
| 4096 | 4096 | True | 15 | `d74d106d72241d1bbd46a4aa45b5f4f75beadfb8d96c592a8a8f7b91488ea029` |
| 131072 | 131072 | True | 21 | `92962c2193b40587e11ce6b5bd36e2fe8ae5a23923618f38a4e513cbc6de31eb` |
| 1048576 | 1048576 | True | 54 | `6078837668115dc3f7b2b24c8a8978ec534583fadd5c80b77c95a00d0cf51433` |

说明：

- 载荷是确定性字节序列，`Program.cs` 比较字节并输出 SHA-256；全部 `INTEROP PASS (C# UpstreamStreams <-> upstream relay streams <-> TCP echo)`，EXIT=0。
- 相同场景在 harness 未附带隧道链路层 `FieldReport` 时曾失败（128 KiB 20 s 读超时）；根因和修复记录见 `docs/dev/evidence/m3-upstream-interop-notes-zh.md`。
- 无丢包/时延/吞吐统计；不应将 elapsed_ms 外推为网络性能。
