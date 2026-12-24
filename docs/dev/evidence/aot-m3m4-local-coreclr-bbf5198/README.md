# M3/M4 CLI NativeAOT 冒烟扩展 — 本地 CoreCLR 预检证据

本目录记录的是 **本地 CoreCLR 预检**，不是 NativeAOT CI 结果。Windows/Linux NativeAOT 的真实运行仍为“未测”，需等待 lead 提交并推送后由 `.github/workflows/m1-cli-nativeaot.yml` 在 GitHub Actions 上执行。

## 结论

- 本地 Windows 10 x64（.NET SDK 11.0.101）用隔离的 HEAD `bbf5198` 快照发布 CoreCLR 单文件 CLI（`PublishSingleFile=true`、`PublishAot=false`），完整运行 `scripts/interop/run-m1-cli-aot-smoke.ps1 -ProxySmoke`：退出码 0、`status=PASS`、总耗时 9.89 秒。
- 原有 `--help`、baseline UDP 1024B、outer-FEC（`repairs=2`、`gen=4`、5120B）全部继续通过；新增 M3/M4 两阶段各 4 个载荷全部逐字节回显一致（SHA-256 相同），合计 8/8 次、395,266 字节。
- Python 编译、PowerShell AST、PyYAML 语义检查、`git diff --check`、actionlint（`go run`）全部通过。
- **未验证项**：`win-x64` / `linux-x64` 的 NativeAOT 发布与真实 CI 冒烟；Linux 上任何运行。本归档不构成 NativeAOT 通过证据。

## 归档内容

| 路径 | 内容 |
|---|---|
| `local-coreclr-windows-x64/summary.json` | 外层 PowerShell 脚本写出的 `summary.json`（保留原有字段，新增 `m3m4`） |
| [local-coreclr-windows-x64/summary.md](local-coreclr-windows-x64/summary.md) | job summary Markdown（含 M3/M4 每阶段结果） |
| `local-coreclr-windows-x64/m3m4-summary.json` | `m3-cli-aot-smoke.py` 的详细阶段/检查/清理摘要 |
| `local-coreclr-windows-x64/logs/` | `--help`、baseline/FEC、proxy-smoke 与 M3/M4 阶段 CLI 的 stdout/stderr 日志 |
| `local-coreclr-windows-x64/publish-files.txt` | 试运行单文件发布产物的大小与 SHA-256 |
| `static-checks.txt` | 静态检查命令及实际输出记录 |

## 本地实测（CoreCLR 单文件，非 NativeAOT）

- 基线快照：`git archive HEAD`（HEAD = `bbf5198`），再把本次改动的 `.github/workflows/m1-cli-nativeaot.yml`、`scripts/interop/run-m1-cli-aot-smoke.ps1`、`scripts/interop/m3-cli-aot-smoke.py` 复制进快照。
- 使用隔离快照的原因：15:27–15:29 期间其他 agent 正在编辑 `src/TsubasaSharp.Cli/TunnelDatagram.cs`，工作区 CLI 编译报 CS1525 等错误；该文件不在本任务范围，我未修改它，并已报告 lead。
- 发布命令（实际执行，路径以 `<snapshot>` 代指隔离快照）：

```powershell
& '%USERPROFILE%/.dotnet/dotnet.exe' publish <snapshot>/src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishAot=false -p:DebugType=none -o artifacts/local-m3m4-trial/coreclr-singlefile-head/publish --nologo --verbosity minimal
```

- 发布结果：exit 0，产出单文件 `TsubasaSharp.Cli.exe`（85,010,270 字节，SHA-256 `e74f602236393394b183d031156f2463634365491ff2f6ec412028c706cb1a66`）以及两个 LICENSE 文件。SDK 给出 `NETSDK1236` warning（单文件捆绑排除了 `native/win-x64/libIPSec_MB.dll`）；该 trial 仍完整通过。此 warning 属 CoreCLR 单文件试验，不代表 NativeAOT 发布。
- 完整冒烟命令（实际执行）：

```powershell
pwsh -NoLogo -NoProfile -File scripts/interop/run-m1-cli-aot-smoke.ps1 `
  -PublishDir artifacts/local-m3m4-trial/coreclr-singlefile-head/publish `
  -OutputDir artifacts/local-m3m4-trial/ps-integration `
  -Rid win-x64 -Commit bbf5198-local-coreclr-singlefile `
  -Password <test-password> `
  -FecRepairs 2 -FecGeneration 4 -FecPayloadBytes 5120 -ProxySmoke `
  -Dotnet %USERPROFILE%/.dotnet/dotnet.exe -Python python
```

- 结果：exit 0，`durationSeconds=9.89`，`error=null`。

| 阶段 | 结果 | 实测细节 |
|---|---|---|
| `--help` | PASS | exit 0，stdout 2584 字节；`fecOptionsPresent=true`、`proxyOptionsPresent=true` |
| baseline UDP | PASS | 1024/1024 字节逐字节一致；client/server ready 日志为 `capabilities=0x0 fec=off` |
| outer-FEC UDP | PASS | 5120/5120 字节逐字节一致；两端 `fec=gen=4,repairs=2` |
| M3 `relay+socks5`（obfs off） | PASS | relay/socks5 ready 日志 `obfs=off`；4/4 检查（1、1024、65536、131072 字节），197,633 字节；cleanup `allStopped=true` |
| M4 `relay+socks5`（`--obfs --obfs-prefix tls`） | PASS | relay ready 与 socks5 connecting 日志均为 `obfs=TlsRecord`；4/4 检查，197,633 字节；cleanup `allStopped=true` |
| M3/M4 汇总 | PASS | 2/2 阶段、8/8 checks、395,266 字节；`cleanup.allStopped=true`、无 forcedKill；echo 目标 errors 为空，bytesIn=bytesOut=197,633/阶段 |

说明：

- 每次 M3/M4 检查的 `exact=true`、`sentBytes == receivedBytes == payloadBytes`、`sha256 == receivedSha256`；详见 `m3m4-summary.json`。
- 两个 CLI 子进程在 Windows 下经 `terminate()` 退出，`exitCode=1`、`alreadyExited=false`、`forcedKill=false`、`stopped=true`，属于预期终止路径（与既有无 AOT 冒烟日志相同）。
- 此前还单独用 `--cli-dll` 对工作区 Release 构建（15:20，尚未出现上述并发编译错误时）跑过 `m3-cli-aot-smoke.py`：同样 M3 4/4、M4 4/4、395,266 字节、`cleanup.allStopped=true`。该次未单独归档；本目录的完整脚本运行是权威记录。
- 本次工作区 HEAD 仍是 `bbf5198`；没有提交，也没有改动其他 agent 的文件。
- 负向试验（未纳入本目录归档）：以 `C:/Windows/System32/where.exe` 冒充 `--binary` 运行 helper（`--startup-timeout 3 --io-timeout 3 --total-timeout 20`），helper 返回 exit 1，两个阶段都记录 `relay exited with code 1 before relay ready line`，写出 `status=FAIL`/`passed=false`、`cleanup.allStopped=true` 的摘要，未出现挂起或残留进程；输出留在 `artifacts/local-m3m4-trial/negative/`（gitignored）。

## 改动摘要

- `.github/workflows/m1-cli-nativeaot.yml`：`push`/`pull_request` 的 `paths` 增加 `scripts/interop/m3-cli-aot-smoke.py` 与 `src/TsubasaSharp.Obfs|Socks5|Streams/**`；冒烟 step 增加 `timeout-minutes: 10` 并传 `-ProxySmoke`。job 的 `timeout-minutes: 20`、原有 FEC 参数（repairs=2/gen=4/5120B）、Linux 依赖步骤、上传 artifact 路径和 job summary 读取路径均未改变。
- `scripts/interop/run-m1-cli-aot-smoke.ps1`：新增 `-ProxySmoke`、`-Python`、`-ProxyStartupTimeoutSeconds=20`、`-ProxyIoTimeoutSeconds=15`、`-ProxyTotalTimeoutSeconds=120`；`--help` 额外检查 relay/socks5/`--obfs`/`--obfs-prefix`/`--harq` 并记录 `proxyOptionsPresent`；FEC 阶段后调用 Python helper，写 `m3m4-summary.json`，并在外层 `summary.json` 新增 `m3m4` 段、`summary.md` 增加每阶段行与总行；失败时额外打印 `proxy-smoke.*.log` 尾部。既有 `help`/`smoke`/`fec` 字段与判定保持兼容，`summary.json` 序列化深度从 8 提高到 12。
- `scripts/interop/m3-cli-aot-smoke.py`（新增，仅 Python 3 标准库）：仅绑定 `127.0.0.1`；每阶段启动本地 TCP echo 线程，随后以发布二进制（或 `--cli-dll` 本地调试）启动 CLI `relay` 与 `socks5`，等待实际 ready 日志并 TCP 探测 SOCKS5 监听；经 SOCKS5 CONNECT（无认证）发送 1/1024/65536/131072 字节并校验逐字节与 SHA-256；两阶段分别为纯 M3 与两端启用 `--obfs --obfs-prefix tls`；`finally` 逆序 terminate（5 秒）→ kill → wait 并记录清理，FAIL 也写 JSON 且退出码非 0。

## 静态检查与未完成项

- 静态检查结果见 `static-checks.txt`：`py_compile` exit 0；PyYAML 解析并断言 `job timeout-minutes=20`、smoke step `timeout-minutes=10`、win-x64/linux-x64 矩阵、push/PR 触发路径与 `-ProxySmoke` 均存在；PowerShell AST 解析 `tokens=5243 errors=0`；`git diff --check` exit 0；`go run github.com/rhysd/actionlint/cmd/actionlint@latest -no-color .github/workflows/m1-cli-nativeaot.yml` exit 0。
- 未测：`dotnet publish -p:PublishAot=true` 的 win-x64/linux-x64 产物；GitHub Actions 上 Windows/Linux 运行；Linux 上 PowerShell/Python 冒烟；本机没有执行 actionlint 的 shellcheck 集成（环境无 actionlint/shellcheck 安装，使用 `go run` 跑 actionlint）。
- 已知设计取舍：Python helper 通过临时 bind port 0 再关闭来取端口，随后由 CLI/echo 重新 bind，极端情况下存在微小端口竞争窗口；在隔离 runner/本机短时运行中未发生。总超时由 helper 的 deadline 与 PowerShell 的 `total+30s` 硬杀守卫、step 的 10 分钟上限共同约束。
- 需要 CI 补证：lead 提交并推送本次三个文件后，观察 workflow `M1 CLI NativeAOT smoke` 的 windows-x64 与 linux-x64 两个 job；将真实 run 元数据、各 RID 的 `summary.json`/日志按既有 `m2-cli-aot-fec-5c67d47` 约定追加归档。

## 是否可冻结

本任务写范围内的改动与本地归档已完成，可冻结供 lead 提交；NativeAOT CI 结果待提交推送后补录，不阻塞提交本范围代码。

