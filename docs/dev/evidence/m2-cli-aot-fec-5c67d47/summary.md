# CLI NativeAOT + outer FEC 冒烟成功证据（含 M2/M3/M4 新库依赖的 CLI，run 51598277640）

- 工作流：[m1-cli-nativeaot.yml](../../../../.github/workflows/m1-cli-nativeaot.yml)（`M1 CLI NativeAOT smoke`）；发布参数 `-p:PublishAot=true -p:SelfContained=true`，使用默认指令集（不是 benchmark 的 `IlcInstructionSet=native`）。
- 真实 CI run：[`51598277640`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51598277640)，`push` 到 `main`，commit `5c67d475c21766d5a5f57a055698884c9fe75f03`（`5c67d47`，`feat(cli): wire HARQ, SOCKS5 relay and obfs; archive M2/M3/M4 evidence`），时间 2026-12-24T13:49:40Z–13:50:55Z。run 为 `completed` / `success`；Windows job `159480378231`（13:49:44Z–13:50:54Z）与 Linux job `159480378694`（13:49:48Z–13:50:31Z）均 success。完整元数据与各步骤状态见 [run.json](run.json)。这是前一次 [FEC 冒烟 run 51591601424 @ 5a70c6f](../m2-cli-aot-fec/summary.md) 之后，CLI 加入 HARQ/NACK、Streams、SOCKS5、Obfs 依赖后的最新冒烟记录。
- 冒烟步骤调用 [run-m1-cli-aot-smoke.ps1](../../../../scripts/interop/run-m1-cli-aot-smoke.ps1)，workflow 传入 `-FecRepairs 2 -FecGeneration 4 -FecPayloadBytes 5120`。冒烟只读取已发布的目录，不重新构建。

| RID | 运行环境 / SDK | NativeAOT 二进制 | 大小（字节） | SHA-256 | `--help` | 非 FEC 基线回显 | Outer-FEC 回显 | 证据 |
| --- | --- | --- | ---: | --- | --- | --- | --- | --- |
| `win-x64` | Microsoft Windows 10.0.26100；.NET SDK 11.0.101 | `TsubasaSharp.Cli.exe`（PE） | 3,537,920 | `d8d7593f9279761bc51f8f924d3cef335c86ca9acd6b24ed5fb1098c06c51c9f` | PASS，exit 0，2584 B stdout，含 FEC 选项 | PASS：1024/1024 B 逐字节一致；1 次发送；1323 ms；`fec=off` | PASS：5120/5120 B 逐字节一致；1 次发送；1148 ms；`repairs=2, gen=4` | [windows-x64/summary.md](windows-x64/summary.md) |
| `linux-x64` | Ubuntu 26.04.1 LTS；.NET SDK 11.0.101 | `TsubasaSharp.Cli`（ELF） | 3,705,448 | `c67666e34e6965bfb396658a8f5ed6d216859c055a9af26336caed442a03cf48` | PASS，exit 0，2547 B stdout，含 FEC 选项 | PASS：1024/1024 B 逐字节一致；1 次发送；1093 ms；`fec=off` | PASS：5120/5120 B 逐字节一致；1 次发送；1070 ms；`repairs=2, gen=4` | [linux-x64/summary.md](linux-x64/summary.md) |

每个 RID 目录包含 `windows-x64/summary.json` / `linux-x64/summary.json`（`status=PASS`、`stage=complete`、`error=null`、`nativeOutput=true`、`binaryFormat=PE/ELF`）、`windows-x64/publish-files.txt` / `linux-x64/publish-files.txt`（发布目录文件大小与哈希）、`runner.txt`、`dotnet-info.txt` 与各 14 个原始日志 `logs/`（help、基线 echo/server/client、FEC fec-echo/fec-server/fec-client 的 stdout/stderr）。二进制大小与 SHA-256 取自 `summary.json`。下载的原始 artifact 保留在 gitignored `artifacts/m1-cli-aot-51598277640/`（含 `publish/` 二进制与调试文件）；本目录按前一次证据先例只收录元数据与日志。

## 实际验证内容与限制

- NativeAOT 发布目录无托管 `TsubasaSharp.Cli.dll` / `runtimeconfig.json`，脚本的 native-only 守卫通过（`nativeOutput=true`，`binaryFormat=PE/ELF`）。
- 基线（不启用 FEC）：发布后的 NativeAOT CLI 以 client/server 角色经 server 到 UDP echo 返回，1024 B 载荷 1 次发送后逐字节一致，双方 ready 为 `capabilities=0x0 fec=off` 且均有 `established`。
- Outer FEC（双向）：client 与 server 都以 `--fec-repairs 2 --fec-gen 4` 启动（capabilities 保持 0），5120 B 载荷 1 次发送后 5120/5120 B 逐字节一致；双方 ready 日志显示 `capabilities=0x0 fec=gen=4,repairs=2`，`clientReadyFec` / `serverReadyFec` 均为 true。
- **仅无损 loopback 的短时 UDP 冒烟，且只调用 `--help`、`client`、`server`**：不注入丢包/重排/重复，不验证 FEC 恢复路径、repair 实际数量或 HARQ；**没有执行 `socks5`/`relay` 子命令，也没有加 `--obfs`/`--harq`**。它只证明这些新库已被链接进 NativeAOT CLI 且基线/FEC 冒烟仍通过，不等于 HARQ/NACK、Streams、SOCKS5、Obfs 或产品服务/TUN 集成的 AOT 功能验证，也不是性能、吞吐或长稳结果。
- 矩阵仅 `win-x64` 与 `linux-x64`；不替代 Release CoreCLR 全量 197 项测试或 benchmark app 的 NativeAOT/CoreCLR 对照；本机 Windows AOT 发布仍受 MSVC/Windows SDK 缺失阻塞。

重新下载 artifact：

```bash
gh run download 51598277640 --repo Aloento/Tsubasa-Sharp --dir artifacts/m1-cli-aot-51598277640
```
