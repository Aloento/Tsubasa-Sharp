# CLI NativeAOT：基线/FEC + M3 relay+socks5 + M4 obfs TLS 真实 CI 证据（run 51607268171）

- 工作流：[m1-cli-nativeaot.yml](../../../../.github/workflows/m1-cli-nativeaot.yml)（`M1 CLI NativeAOT smoke`）；发布 `-p:PublishAot=true -p:SelfContained=true`，默认指令集。
- 真实 CI run：[`51607268171`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51607268171)，push 到 `main`，commit `28ef5f18be0d66bd5ee499115c91556c51959637`（`28ef5f1`，`test(cli): smoke NativeAOT relay and SOCKS5 with and without obfs`）。Windows job `159510421217` success（1m14s），Linux job `159510421617` success（56s）；完整元数据见 [run.json](run.json)。同一 commit 的全量测试 CI run `51607268246` 也 success（Windows + Ubuntu）。
- 本地 CoreCLR 编排预检（隔离 HEAD `bbf5198` 单文件发布）见 [aot-m3m4-local-coreclr-bbf5198](../aot-m3m4-local-coreclr-bbf5198/README.md)：2/2 阶段、8/8 检查通过，仅作预检，不当作 NativeAOT 证据。

| RID | 环境 / SDK | NativeAOT 二进制（字节 / SHA-256） | --help + 基线/FEC | M3 relay+socks5 | M4 relay+socks5 + --obfs --obfs-prefix tls | 证据 |
| --- | --- | --- | --- | --- | --- | --- |
| `win-x64` | Microsoft Windows 10.0.26100；.NET SDK 11.0.101 | `TsubasaSharp.Cli.exe` PE，3,537,920 B，`3bba303a0644edfa8ef1338faf00937a8d76cf473817aa1449275fd19ca75ade` | --help exit 0 2584 B（FEC、M3/M4 选项存在）；1024/1024 B 基线 PASS；5120/5120 B outer-FEC gen=4 repairs=2 PASS | PASS：4/4 回显（1/1024/65536/131072 B），197,633 B，`obfs=off` | PASS：4/4 回显，197,633 B，relay 与 socks5 日志均为 `TlsRecord` | [windows summary](m1-cli-aot-windows-x64/summary.md)、m3m4 summary |
| `linux-x64` | Ubuntu 26.04.1 LTS；.NET SDK 11.0.101 | `TsubasaSharp.Cli` ELF，3,705,448 B，`fecb659d365ad3105bd3289956b16ff0e3670c2c6ff3d1005379cbbdd0a625f6` | --help exit 0 2547 B（FEC、M3/M4 选项存在）；1024/1024 B 基线 PASS；5120/5120 B outer-FEC gen=4 repairs=2 PASS | PASS：4/4 回显（1/1024/65536/131072 B），197,633 B | PASS：4/4 回显，197,633 B | [linux summary](m1-cli-aot-linux-x64/summary.md)、m3m4 summary |

每个 RID 目录含 `summary.json`、`summary.md`、`m3m4-summary.json`、`publish-files.txt`、`runner.txt`、`dotnet-info.txt` 与原始日志 `logs/`（help、基线 echo/server/client、FEC fec-echo/fec-server/fec-client、proxy-smoke 以及 `logs/m3m4/` 下 M3/M4 的 relay/socks5 日志）。原始 artifact 二进制保留在 gitignored `artifacts/aot-m3m4-28ef5f1/`；本目录按先例只保存元数据与日志（61 文件）。

## 实际验证与限制

- NativeAOT 发布的原生 CLI 真实执行了：`--help`；client/server 的普通 v2 UDP 1024 B 回显（capabilities=0、fec=off）；outer-FEC gen=4 repairs=2 的 5120 B 回显；以及两次本地回环 TCP 经 SOCKS5 代理：一次纯 M3 `relay`+`socks5`（TSMS/1 + v2 UDP，caps=0x8），一次两端 `--obfs --obfs-prefix tls`（M4）。每次各 1/1024/65536/131072 B 四个载荷，逐字节回显与 SHA-256 校验通过，共 8/8 检查、395,266 B。日志为 `obfs=off` 与 `obfs=TlsRecord`。
- M3/M4 阶段由 Python 标准库脚本 [m3-cli-aot-smoke.py](../../../../scripts/interop/m3-cli-aot-smoke.py) 编排：只绑定 127.0.0.1，启动本地 TCP echo 目标与原生 CLI `relay`/`socks5`，退出清理；两个 RID 的 `cleanup.allStopped` 均 true。它仅覆盖 **Windows/Linux x64 NativeAOT** 下的当前 TSMS/1 自研流切片，**不是上游 streams**，没有 G3 互通/性能，不代表完整 M3/M4；obfs 阶段是外层 TLS record 前缀混淆，不是 QUIC look。
- 仍是短时无损 loopback：不注入丢包/乱序/重复，不测 HARQ/NACK、reorder、FEC 恢复路径、吞吐、CPU、内存分配或长稳；不覆盖 Android/macOS、真实 TUN 或产品服务化；默认指令集发布，不是 benchmark 的 `IlcInstructionSet=native`。

重新下载 artifact：

```bash
gh run download 51607268171 --repo Aloento/Tsubasa-Sharp --dir artifacts/aot-m3m4-28ef5f1
```
