# CLI NativeAOT 冒烟成功证据（Windows/Linux x64）

- 工作流：`M1 CLI NativeAOT smoke`（[.github/workflows/m1-cli-nativeaot.yml](../../../../.github/workflows/m1-cli-nativeaot.yml)）
- 成功 run：`51485260649`，commit `456f2fc75d37d51d740e604d2a7f5aebb705cc2b`，Windows 与 Linux 两个 job 均 success；完整 run 元数据见 [run.json](run.json)。
- 同一 push 的普通 CI run `51485260867` 在 windows-latest + ubuntu-latest 全量构建/测试成功（93 项）。

| RID | 原生二进制 | 大小（字节） | SHA-256 | `--help` | 回环 UDP 冒烟 | 证据 |
| --- | --- | ---: | --- | --- | --- | --- |
| `win-x64` | `TsubasaSharp.Cli.exe` (PE) | 3,052,032 | `9f477fc6ddf3e9c9b76a1d8b495316520ea139ce6d9515e32ae14e9f85c7ab4a` | exit 0，1514 B stdout | PASS，1024/1024 字节逐字节回显 | [windows-x64/summary.md](windows-x64/summary.md) |
| `linux-x64` | `TsubasaSharp.Cli` (ELF) | 3,268,920 | `8cfeaa0b9fc0bc0920a938dde1610e9faf50d42f57bb39b3ff4b5ed125aaf155` | exit 0，1490 B stdout | PASS，1024/1024 字节逐字节回显 | [linux-x64/summary.md](linux-x64/summary.md) |

每个 RID 目录还包含 `summary.json`、`runner.txt`、`dotnet-info.txt`、`publish-files.txt` 与 `logs/`（client/server/echo/help 原始日志）。发布使用默认指令集（不是 benchmark 的 `IlcInstructionSet=native`），`-p:PublishAot=true -p:SelfContained=true`。

## 范围与限制

这是独立 CLI（含 `server` 子命令）的短时 NativeAOT 冒烟：仅 `--help` 与 1024 B loopback UDP 回声，不执行单元/互操作套件、FEC/丢包恢复、性能、长稳或产品服务/TUN 集成；只覆盖 Windows/Linux x64。它不等于 Avalonia 外壳 AOT，也不替换 benchmark 的 NativeAOT/CoreCLR 对照。

## 早先失败尝试（保留为回归证据）

- [attempt1（run 51484029916，Windows 失败）](../m1-cli-aot-attempt1/summary.md)：服务器收到 `SocketException(10054)` 退出；首轮修复 `9a2ba31` 捕获 Windows 瞬态 UDP reset，但 Linux 仍失败。
- [attempt2 Linux（run 51484636614）](../m1-cli-aot-attempt2-linux/summary.md)：0/1024 回显、78 次发送并反复重建会话。根因是 `ea006cd` 引入的 `FlushLoopAsync` 在 FEC 关闭时立即完成，被 `Task.WhenAny` 当成隧道结束。`456f2fc` 修复为等待取消，并新增 2 项 `CliSessionLifetimeTests` 回归测试；随后 run `51485260649` 在 Windows 与 Linux 均通过。详见 [M2 报告](../../m2-report.md) §3.5。
