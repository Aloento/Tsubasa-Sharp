# M0 同机基准：C# 与 Go 上游 oracle

自动生成于 2026-12-25T04:36:46.9329065+01:00；生成脚本 `scripts/bench/run-m0-bench.ps1`。原始 JSON 与日志在 `raw/`，机读汇总在 `summary.json`。

## 结论

- C# 逻辑吞吐中位数 **3.028 GB/s**，Go 上游 oracle **4.752 GB/s**；**C#/Go = 0.6373×（63.73%）**。比值大于 1 表示 C# 更快；比值按各轮中位数的中位数计算。
- 封包吞吐（含 16 字节 GCM tag）：C# 3.069 GB/s，Go 4.815 GB/s，C#/Go = 0.6373×。
- 工作负载：`hotloop`，每代 16 个源包、4 个修复符号、载荷 1200 字节（AES-256-GCM 16 字节 AAD，封包 1216 字节）；每轮 warmup 1500 ms、measure 3000 ms、5 个样本；共 3 轮。
- 校验：C# 与 Go 每轮 digest 一致（`4c5946ad20ec737b`），输出相同；每个进程均绑定到同一逻辑 CPU #3（affinity `0x8`），逐轮交替先后、串行执行。

## 硬件与软件

| 项目 | 值 |
| --- | --- |
| CPU | General Purpose Processor |
| 物理核 / 逻辑处理器 | 16 / 32（Environment.ProcessorCount = 32） |
| 绑定逻辑 CPU | #3（affinity `0x8`；当前进程允许掩码 `0xFFFFFFFF`） |
| 选定 CPU 的原因 | fixed logical CPU 3 for comparability with historical M0 runs |
| 操作系统 | Microsoft Windows 10 企业版；10.0.19045（X64，build 19045） |
| 架构 | OS X64 / 进程 X64 |
| .NET SDK | 11.0.101（`<user-home>\.dotnet\dotnet.exe`） |
| .NET 运行时 | .NET 11.0.1；11.0.1 |
| Go | oracle 自报 go1.27.3；CLI go version go1.27.3 windows/amd64 |
| Git commit | `caf2e57783fd5190df4cfbf77f47d210a340f9be`（dirty（工作区有未提交改动）；HEAD `caf2e57783fd5190df4cfbf77f47d210a340f9be`） |
| 时间 | 开始 2026-12-25T04:34:59.9711790+01:00；结束 2026-12-25T04:36:46.9329065+01:00；耗时 106.962 s |
| 机器 / PowerShell | SOAR-ECS / 7.6.9 |
| Go oracle | built（-GoSourceDir + go build）；`<临时构建产物（运行后已清理）>`；SHA-256 `34e5a762526ed11bf59d273c378eb8cb4f99d416e4d76df6e4efea7012b9aee4`；4652544 字节 |

## 后端与校验

- C#：AEAD `AWS-LC EVP AEAD 5.19.0 (AES-NI/PCLMULQDQ/AVX2/AVX-512F)`，FEC `gfni512`，runtimeKind `coreclr`，GC `workstation`，tieredCompilation=True；自报 processAffinity `0x8`（与脚本设置一致）。
- C# AEAD 后端状态（aeadStatus）：AWS-LC 5.19.0 loaded from <repo>\src\TsubasaSharp.Benchmarks\bin\Release\net11.0\libtsubasa_awslc.dll (AES-NI/PCLMULQDQ/AVX2/AVX-512F)
- Go：VAES width `512`，FEC `gfni512`，GOMAXPROCS `1`，Go `go1.27.3`，OS/Arch `windows/amd64`；进程 affinity 由脚本设置为 `0x8`（Go JSON 不记录 affinity）。

## 各轮结果

### 逻辑吞吐（GB/s，轮内中位数）

| 轮次 | 顺序 | C# 逻辑 GB/s | Go 逻辑 GB/s | C#/Go | 原始 JSON |
| ---: | --- | ---: | ---: | ---: | --- |
| 1 | C# -> Go | 3.028 | 4.716 | 0.6422× | [C#](raw/round-01-csharp.json) / [Go](raw/round-01-go.json) |
| 2 | Go -> C# | 3.026 | 4.752 | 0.6369× | [C#](raw/round-02-csharp.json) / [Go](raw/round-02-go.json) |
| 3 | C# -> Go | 3.102 | 4.864 | 0.6377× | [C#](raw/round-03-csharp.json) / [Go](raw/round-03-go.json) |
| **中位数** | — | **3.028** | **4.752** | **0.6373×** | 跨轮中位数 |

### 封包吞吐与每次迭代耗时（轮内中位数）

| 轮次 | C# 封包 GB/s | Go 封包 GB/s | C# ns/迭代 | Go ns/迭代 |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 3.069 | 4.778 | 6339.8 | 4071.6 |
| 2 | 3.067 | 4.815 | 6344.6 | 4040.7 |
| 3 | 3.143 | 4.929 | 6190.2 | 3947.5 |
| **中位数** | **3.069** | **4.815** | **6339.8** | **4040.7** |

说明：上表为每个进程每轮的 `median*` 字段；中位数行是对各轮中位数再取中位数。每个样本的原始值见 `raw/round-NN-{csharp,go}.json` 的 `samples`，以及 `summary.json` 的 `rounds`。

## 命令

工作目录：`<repo>`。所有命令均为非交互式；运行时设置 `DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`。

C# Release 构建：

```powershell
<user-home>\.dotnet\dotnet.exe build <repo>\src\TsubasaSharp.Benchmarks\TsubasaSharp.Benchmarks.csproj -c Release --nologo -v minimal
```

C# 基准（每轮一次；`<json>` 替换为 `raw/round-NN-csharp.json`，完整逐轮命令也在 `summary.json` 的 `rounds[].csharp.command`）：

```powershell
<user-home>\.dotnet\dotnet.exe <repo>\src\TsubasaSharp.Benchmarks\bin\Release\net11.0\TsubasaSharp.Benchmarks.dll --mode hotloop --sources 16 --repairs 4 --payload 1200 --warmup-ms 1500 --measure-ms 3000 --samples 5 --json <json> --commit caf2e57783fd5190df4cfbf77f47d210a340f9be --runtime-kind coreclr
```

Go oracle（每轮一次；`<json>` 替换为 `raw/round-NN-go.json`）：

```powershell
<go-oracle> --mode hotloop --sources 16 --repairs 4 --payload 1200 --warmup-ms 1500 --measure-ms 3000 --samples 5 --json <json> --commit caf2e57783fd5190df4cfbf77f47d210a340f9be
```

说明：`--runtime-kind coreclr` 是 C# 基准专用参数，Go oracle 的 flag 集不含它，脚本不会传给 Go；其余参数同名同值。

`<go-oracle>` 是 `-GoSourceDir` 模式下脚本临时构建的 `go-m0hot.exe`（位于临时目录，运行结束后已清理；逐轮实际路径见 `summary.json` 的 `rounds[].go.command`）。重新运行时脚本会再次构建；完整命令见下方。

Go oracle 构建（`-GoSourceDir`）：脚本把上游副本（`<upstream-checkout>`）复制到临时目录（不改原目录），写入 `cmd/m0hot/main.go` 与 `internal/vaes/vaes_width.go`（来自 `benchmarks/oracle-upstream/`），然后在临时目录执行：

```powershell
<user-home>\scoop\shims\go.exe build -o <stage>/go-m0hot.exe ./cmd/m0hot
```

完整复现（从仓库根目录）：

```powershell
pwsh -NoProfile -File scripts/bench/run-m0-bench.ps1 -OutDir '<repo>\docs\dev\evidence\aws-lc-refresh-2026-12-25\hotloop' -Runs 3 -Cpu 3 -CpuNote 'fixed logical CPU 3 for comparability with historical M0 runs' -Sources 16 -Repairs 4 -Payload 1200 -WarmupMs 1500 -MeasureMs 3000 -Samples 5 -GoSourceDir '<upstream-checkout>' -Commit 'caf2e57783fd5190df4cfbf77f47d210a340f9be' -Force
```

## 输出文件

- `summary.json`：机读汇总（参数、硬件、命令、各轮数值与样本、中位数与比值）。
- `summary.md`：本文件。
- `raw/round-NN-csharp.json`、`raw/round-NN-go.json`：每个进程每轮原始 JSON。
- `raw/round-NN-*.stdout.log`、`raw/round-NN-*.stderr.log`、`raw/build-csharp.*.log`、`raw/dotnet-info*.log`、`raw/go-build.*.log`：原始日志。
