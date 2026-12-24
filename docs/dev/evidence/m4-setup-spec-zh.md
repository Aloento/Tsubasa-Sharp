# M4 setup 与 padding 切片：实测证据

日期：2026-12-24（Europe/Paris）。主机：Windows 10 x64。dotnet：`%USERPROFILE%/.dotnet/dotnet.exe`。环境：`DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`。
任务开始基线 HEAD：`bbf5198`。证据采集时 HEAD：`e430cdfd560eed817fd7d727599d6289a685c8e5`（并行工作推进；本切片没有 commit/push，所有切片文件仍未跟踪）。

规范：[m4-setup-padding-slice-zh.md](../specs/m4-setup-padding-slice-zh.md)。

## 结果摘要

| 检查 | 结果 | 证据 |
|---|---|---|
| 配置库/工具/测试构建与单测 | **通过**：Config、Tool、Tests 构建成功，输出无 warning/error；失败 0，通过 94，跳过 0，总计 94 | `m4-setup-tests.log` |
| `dotnet run ... sample` | **通过**：exit 0，stderr 空；stdout 1696 B、85 行、无 CR，与样本逐字节一致 | `m4-setup-tool-run.log`、[m4-setup-tool-sample.json](m4-setup-tool-sample.json) |
| `validate <file>` | **通过**：exit 0，stdout 为约定 OK 行，stderr 空 | `m4-setup-tool-validate-valid.stdout.log` |
| `validate -`（stdin） | **通过**：exit 0，stdout 与文件校验相同，stderr 空 | `m4-setup-tool-validate-stdin.stdout.log` |
| `validate <非法文件>` | **按预期拒绝**：exit 2，stdout 空，stderr 三条稳定诊断 | `m4-setup-tool-validate-invalid.stderr.log` |
| `--help` | **通过**：exit 0，stderr 空，明确说明未接入默认 CLI | `m4-setup-tool-help.stdout.log` |

## 1. 单元测试（最终复跑）

工作目录：`<repo>`。

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$dotnet = '%USERPROFILE%/.dotnet/dotnet.exe'
& $dotnet test tests/TsubasaSharp.Config.Tests/TsubasaSharp.Config.Tests.csproj -c Release --nologo --logger 'console;verbosity=minimal'
```

实际退出码 0；日志尾行：

```text
已通过! - 失败:     0，通过:    94，已跳过:     0，总计:    94，持续时间: 170 ms - TsubasaSharp.Config.Tests.dll (net11.0)
```

`m4-setup-tests.log` 保存了完整控制台输出，包含三个项目的构建路径。本表只把该次结果记为本切片项目的测试结果，不代替全仓测试。

## 2. 只读工具证据

复现脚本：[m4-setup-verify-tool.ps1](m4-setup-verify-tool.ps1)。执行：

```powershell
& ./docs/dev/evidence/m4-setup-verify-tool.ps1
```

脚本先要求工具已构建（紧接上述 `dotnet test` 的构建产物），随后通过 .NET `Process` 逐项执行下列等价命令，分别保存原始 stdout/stderr 字节和退出码：

```text
dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release --no-build -- --help
dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release --no-build -- sample
dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release --no-build -- validate src/TsubasaSharp.Config/samples/china-default.json
dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release --no-build -- validate -
dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release --no-build -- validate docs/dev/evidence/m4-setup-tool-invalid-input.json
```

脚本实际输出（亦存入 `m4-setup-tool-run.log`）：

```text
help exit=0
sample exit=0
sample equals checked-in sample bytes=True
validate file exit=0
validate stdin exit=0
validate invalid exit=2
sample_sha256=a004009891393775be7184659db60ede0e4971148df7883957f6636c87c2a88c
```

- `sample` 的 stdout 为 [m4-setup-tool-sample.json](m4-setup-tool-sample.json)，与 [samples/china-default.json](../../../src/TsubasaSharp.Config/samples/china-default.json) 字节相等（1696 B；两者 CR=0，LF=85，末尾一个 LF）。
- 合法校验 stdout：`OK: tsubasa-sharp.setup schemaVersion=1 profile=china`。
- 非法输入 [m4-setup-tool-invalid-input.json](m4-setup-tool-invalid-input.json) 是样本内存字符串替换后的测试夹具（lookName→`other.example`、telemetry→true、connectionWindowBytes→1024），只写在本证据目录。实际 stderr：

```text
error[E_TELEMETRY_FORBIDDEN] $.preferences.logging.telemetry: 不得启用遥测；telemetry 必须为 false。
error[E_LOOK_SNI_MISMATCH] $.transport.obfuscation.lookName: look-name（SNI）必须等于 look-site.host；当前 lookName=other.example，lookSite.host=look-site.example。
error[E_STREAMS_WINDOW_RANGE] $.transport.streams.connectionWindowBytes: connectionWindowBytes 必须在 262144–1099511627776 字节（256 KiB–1 TiB）范围内。
```

过程记录：脚本第一次运行在 `sample` 字节比较处失败（exit 1）。实测定位到 .NET/Windows 下 `Console.Out.WriteLine` 将 JSON 最后的换行写为 CRLF，虽然 JSON 内部换行已是 LF。已将 `ConfigToolEntry` 的 `sample` 输出改为显式写 JSON + `'\n'`，重新跑 `dotnet test`（94/94）并重跑脚本成功。上面的最终日志是修复后的结果；修复后工具样本 stdout 与文件逐字节一致。

## 3. 证据文件清单

- `m4-setup-tests.log`：最终测试控制台完整输出。
- `m4-setup-verify-tool.ps1`：工具证据复现脚本（读取样本，写入本目录证据文件；不修改产品源码）。
- `m4-setup-tool-run.log`、`m4-setup-tool-sample.json`、`m4-setup-tool-invalid-input.json`。
- `m4-setup-tool-help.stdout.log` / `.stderr.log`；`...-validate-valid.stdout.log` / `.stderr.log`；`...-validate-stdin.stdout.log` / `.stderr.log`；`...-validate-invalid.stdout.log` / `.stderr.log`；`...-sample.stderr.log`。所有 stderr 为空的情况对应 0 字节文件（invalid 除外）。
- [规范](../specs/m4-setup-padding-slice-zh.md) 与 [中国区示例](../../../src/TsubasaSharp.Config/samples/china-default.json)。

## 4. 未测与边界（对应规范 §5、§7）

- 未运行全仓测试；未运行 NativeAOT 发布/trim 冒烟；未运行现有 CLI 集成或端到端 echo。
- 未探测 look-site/HTTP/3/SNI/证书/首飞，未解析 DNS，未检查端口占用，未读取/生成/保存口令，未设置实际文件 0600 权限。
- Padding 未做线格式、KAT、上游兼容、服务端下发/摘要/更新、自动吞吐回归、长短流测量；**G11 未测**。切片单测只验证预算/长度规划不变量。
- 本切片没有执行 git commit/push；HEAD 前移来自其他并行工作。
