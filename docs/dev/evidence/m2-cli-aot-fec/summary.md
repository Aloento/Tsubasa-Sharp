# CLI NativeAOT + outer FEC 冒烟成功证据（Windows/Linux x64）

- 工作流：[m1-cli-nativeaot.yml](../../../../.github/workflows/m1-cli-nativeaot.yml)（`M1 CLI NativeAOT smoke`）；发布参数 `-p:PublishAot=true -p:SelfContained=true`，使用默认指令集（不是 benchmark 的 `IlcInstructionSet=native`）。
- 真实 CI run：[`51591601424`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51591601424)，`push` 到 `main`，commit `5a70c6fc8d41d24c2a02a58219be84c3984ae99a`（`5a70c6f`，`ci: cover outer FEC in CLI NativeAOT smoke`），时间 2026-12-24T13:08:55Z–13:10:13Z。run 为 `completed` / `success`；Windows job `159458074342` 与 Linux job `159458074840` 均 success，冒烟步骤与上传步骤均 success。完整元数据与各步骤状态见 [run.json](run.json)。
- 冒烟步骤调用 [run-m1-cli-aot-smoke.ps1](../../../../scripts/interop/run-m1-cli-aot-smoke.ps1)，workflow 传入 `-FecRepairs 2 -FecGeneration 4 -FecPayloadBytes 5120`。冒烟只读取已发布的目录，不重新构建。

| RID | 运行环境 / SDK | NativeAOT 二进制 | 大小（字节） | SHA-256 | `--help` | 非 FEC 基线回显 | Outer-FEC 回显 | 证据 |
| --- | --- | --- | ---: | --- | --- | --- | --- | --- |
| `win-x64` | Microsoft Windows 10.0.26100；.NET SDK 11.0.101 | `TsubasaSharp.Cli.exe`（PE） | 3,052,032 | `e359c1c7e9cac5ddc01524bb17f186c8837cdd8cb78b338078ab436758434835` | exit 0；1514 B stdout；含 FEC 选项 | PASS：1024/1024 B 逐字节一致；1 次发送；1769 ms；`fec=off` | PASS：5120/5120 B 逐字节一致；1 次发送；1756 ms；`repairs=2, gen=4` | [windows-x64/summary.md](windows-x64/summary.md) |
| `linux-x64` | Ubuntu 26.04.1 LTS；.NET SDK 11.0.101 | `TsubasaSharp.Cli`（ELF） | 3,268,920 | `d25003144cd2d60ba1bf91544cc19d197e577c4966726b5ef9e639ced610cd79` | exit 0；1490 B stdout；含 FEC 选项 | PASS：1024/1024 B 逐字节一致；1 次发送；1019 ms；`fec=off` | PASS：5120/5120 B 逐字节一致；1 次发送；986 ms；`repairs=2, gen=4` | [linux-x64/summary.md](linux-x64/summary.md) |

每个 RID 目录还包含 `windows-x64/summary.json` / `linux-x64/summary.json`（`status=PASS`、`stage=complete`、`error=null`、`nativeOutput=true`、`binaryFormat=PE/ELF`）、`windows-x64/publish-files.txt` / `linux-x64/publish-files.txt`（发布目录每个文件的大小与 SHA-256，且均无 `TsubasaSharp.Cli.dll` 或 `TsubasaSharp.Cli.runtimeconfig.json`）、`windows-x64/runner.txt`、`windows-x64/dotnet-info.txt`、`linux-x64/runner.txt`、`linux-x64/dotnet-info.txt`，以及各 14 个原始日志组成的 `logs/`（help、基线 echo/server/client、FEC fec-echo/fec-server/fec-client 的 stdout/stderr）。两个 RID 的 `binarySha256` 与下载产物 `publish/` 中对应二进制重新计算的值一致。下载的原始 artifact 保留在 gitignored `artifacts/m1-cli-aot-51591601424/`（含 `publish/` 二进制）；本目录按 m1 证据先例只收录元数据与日志。

## 实际验证内容

- **NativeAOT 发布目录与二进制**：两个 RID 都只有一个 CLI 可执行文件（Windows PE `TsubasaSharp.Cli.exe`，Linux ELF `TsubasaSharp.Cli`）加 NativeAOT 的调试/原生辅助文件（Windows 包含 `libIPSec_MB.dll`、许可文件与 PDB；Linux 为 `.dbg` 与 PDB），没有托管 `TsubasaSharp.Cli.dll` / `runtimeconfig.json`。脚本的 native-only 守卫通过，`summary.json` 为 `nativeOutput=true`、`binaryFormat=PE/ELF`。
- **基线（不启用 FEC）**：发布后的 NativeAOT CLI 以 client/server 角色经 server 到 UDP echo 再返回，1024 B 载荷 1 次发送后 1024/1024 B 逐字节一致；双方 ready 日志为 `capabilities=0x0 fec=off`，双方均有 `established`。Windows 日志：`client.err.log`、`server.err.log`；Linux 日志：`client.err.log`、`server.err.log`。
- **Outer FEC（双向）**：client 与 server 都以 `--fec-repairs 2 --fec-gen 4` 启动（capabilities 保持 0）；5120 B 载荷经同一回显路径返回 5120/5120 B 逐字节一致。双方 ready 日志都显示 `capabilities=0x0 fec=gen=4,repairs=2`，client 的 `established` 行带 `caps=0x0`，server 记录同一 sid 的 `session ... established`。由于两端都启用 FEC，client→server 与 server→client 两个隧道方向都覆盖。Windows 原始日志：`fec-client.err.log`、`fec-server.err.log`；Linux 原始日志：`fec-client.err.log`、`fec-server.err.log`。
- **`--help`**：两个 RID 均 exit 0，stdout 包含 `--fec-repairs` 与 `--fec-gen`（`help.fecOptionsPresent=true`）；原始 stdout 见 `windows-x64/logs/help.stdout.log` 与 `linux-x64/logs/help.stdout.log`。
- **分片与代际（由源码常量推导，不是日志计数）**：outer FEC 下 FRAG 预算为 1144 B，5120 B 载荷 = `ceil(5120 / 1144) = 5` 个 FEC FRAG 源符号/方向；`gen=4` 时前 4 个源闭合一个完整代（2 个 repair），余下 1 个源由 20 ms 定时器 flush 成不完整代（1 个 repair），即每方向跨 2 个代。CLI 日志没有代/repair 计数，冒烟也不抓包，因此脚本实际断言的是配置/ready/established 日志、capabilities=0x0 和逐字节回显；无损 loopback 上不应出现也不存在 `fec recovered symbols=` 行（两个 RID 日志已核对）。

## 范围与限制

- **仅无损 loopback 的短时 UDP 冒烟**：确认 NativeAOT CLI（Windows/Linux x64）在启用 outer FEC 时能建立会话并逐字节回显一个 5120 B 载荷（另有 1024 B 非 FEC 基线）。loopback 不丢包，不注入丢包/重排/重复，不验证 FEC 恢复路径、repair 实际发送/恢复数或 HARQ 行为。
- **不是 HARQ harness**：未运行 HARQ、流式或代理 harness，不含 HARQ 反馈/重传/恢复统计；也不覆盖 TUN、SOCKS5、update 等外部集成，不含长稳、吞吐/延迟基准，也不是 Avalonia 外壳的 NativeAOT。
- **矩阵只有两个 x64 平台**：`win-x64` 与 `linux-x64`；每个 job 只跑一次短时回显（脚本整体耗时 3.99 s / 2.73 s），不替代完整单元/互操作测试套件或 benchmark 的 NativeAOT/CoreCLR 对照。
- **产物留存与说明**：GitHub artifacts `m1-cli-aot-windows-x64` / `m1-cli-aot-linux-x64` 保留 7 天，其本地下载副本在 gitignored `artifacts/m1-cli-aot-51591601424/`；本目录只保存元数据与日志，二进制大小与哈希见上表及 `publish-files.txt`。运行期间有 Node.js 20 actions 弃用 annotation（checkout/setup-dotnet/upload-artifact @v4 被转到 Node.js 24），不阻塞，两个 job 均成功。

重新下载 artifact：

```bash
gh run download 51591601424 --repo Aloento/Tsubasa-Sharp --dir artifacts/m1-cli-aot-51591601424
```
