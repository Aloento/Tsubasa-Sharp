# M0 同机基准：C# 与 Go 上游 oracle

自动生成于 2026-12-24T00:43:23.6811476+01:00；生成脚本 `scripts/bench/run-m0-bench.ps1`。原始 JSON 与日志在 `raw/`，机读汇总在 `summary.json`。

## 结论

- C# 逻辑吞吐中位数 **5.459 GB/s**，Go 上游 oracle **4.776 GB/s**；**C#/Go = 1.1431×（114.31%）**。比值大于 1 表示 C# 更快；比值按各轮中位数的中位数计算。
- 封包吞吐（含 16 字节 GCM tag）：C# 5.532 GB/s，Go 4.839 GB/s，C#/Go = 1.1431×。
- 工作负载：`hotloop`，每代 16 个源包、4 个修复符号、载荷 1200 字节（AES-256-GCM 16 字节 AAD，封包 1216 字节）；每轮 warmup 1500 ms、measure 3000 ms、5 个样本；共 3 轮。
- 校验：C# 与 Go 每轮 digest 一致（`4c5946ad20ec737b`），输出相同；每个进程均绑定到同一逻辑 CPU #3（affinity `0x8`），逐轮交替先后、串行执行。

## 硬件与软件

| 项目 | 值 |
| --- | --- |
| CPU | General Purpose Processor |
| 物理核 / 逻辑处理器 | 16 / 32（Environment.ProcessorCount = 32） |
| 绑定逻辑 CPU | #3（affinity `0x8`；当前进程允许掩码 `0xFFFFFFFF`） |
| 选定 CPU 的原因 | CPU 3 fixed after pilot: CPU 0 quick smoke gave C# 1.914 vs Go 2.592 GB/s; exploratory single run on CPU 3 gave C# 5.460 vs Go 4.746 GB/s. Formal runs alternate process order each round to reduce ordering bias. |
| 操作系统 | Microsoft Windows 10 企业版；10.0.19045（X64，build 19045） |
| 架构 | OS X64 / 进程 X64 |
| .NET SDK | 11.0.101（`%USERPROFILE%\.dotnet\dotnet.exe`） |
| .NET 运行时 | .NET 11.0.1；11.0.1 |
| Go | oracle 自报 go1.27.3；CLI go version go1.27.1 windows/amd64 |
| Git commit | `4dd9191`（clean；HEAD `4dd91911f4808bffed8b0a68f041c8d4fbfd623e`） |
| 时间 | 开始 2026-12-24T00:41:40.1879396+01:00；结束 2026-12-24T00:43:23.6811476+01:00；耗时 103.493 s |
| 机器 / PowerShell | SOAR-ECS / 7.6.9 |
| Go oracle | provided（-GoOracleExe）；`<repo>\artifacts\m0\go-m0hot.exe`；SHA-256 `7f0a8bae00c848d73745a90298fdfcb81b523088d1371a2d47f13230b83f1f2a`；4652032 字节 |

## 后端与校验

- C#：AEAD `Intel IPsec MB 3.1.0-dev (9a691004278e) (VAES/VPCLMULQDQ/GFNI/AVX-512F/AVX2/AES-NI/PCLMULQDQ)`，FEC `gfni512`，runtimeKind `coreclr`，GC `workstation`，tieredCompilation=True；自报 processAffinity `0x8`（与脚本设置一致）。
- C# AEAD 后端状态（aeadStatus）：Intel IPsec MB 3.1.0-dev (9a691004278e) loaded from <repo>\src\TsubasaSharp.Benchmarks\bin\Release\net11.0\libIPSec_MB.dll (VAES/VPCLMULQDQ/GFNI/AVX-512F/AVX2/AES-NI/PCLMULQDQ)
- Go：VAES width `512`，FEC `gfni512`，GOMAXPROCS `1`，Go `go1.27.3`，OS/Arch `windows/amd64`；进程 affinity 由脚本设置为 `0x8`（Go JSON 不记录 affinity）。

## 各轮结果

### 逻辑吞吐（GB/s，轮内中位数）

| 轮次 | 顺序 | C# 逻辑 GB/s | Go 逻辑 GB/s | C#/Go | 原始 JSON |
| ---: | --- | ---: | ---: | ---: | --- |
| 1 | C# -> Go | 5.459 | 4.695 | 1.1628× | C# / Go |
| 2 | Go -> C# | 5.431 | 4.776 | 1.1372× | C# / Go |
| 3 | C# -> Go | 5.478 | 4.811 | 1.1386× | C# / Go |
| **中位数** | — | **5.459** | **4.776** | **1.1431×** | 跨轮中位数 |

### 封包吞吐与每次迭代耗时（轮内中位数）

| 轮次 | C# 封包 GB/s | Go 封包 GB/s | C# ns/迭代 | Go ns/迭代 |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 5.532 | 4.758 | 3516.9 | 4089.4 |
| 2 | 5.503 | 4.839 | 3535.2 | 4020.3 |
| 3 | 5.551 | 4.875 | 3505.0 | 3990.9 |
| **中位数** | **5.532** | **4.839** | **3516.9** | **4020.3** |

说明：上表为每个进程每轮的 `median*` 字段；中位数行是对各轮中位数再取中位数。每个样本的原始值见 `raw/round-NN-{csharp,go}.json` 的 `samples`，以及 `summary.json` 的 `rounds`。

## 命令

工作目录：`<repo>`。所有命令均为非交互式；运行时设置 `DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`。

C# Release 构建：

```powershell
%USERPROFILE%\.dotnet\dotnet.exe build <repo>\src\TsubasaSharp.Benchmarks\TsubasaSharp.Benchmarks.csproj -c Release --nologo -v minimal
```

C# 基准（每轮一次；`<json>` 替换为 `raw/round-NN-csharp.json`，完整逐轮命令也在 `summary.json` 的 `rounds[].csharp.command`）：

```powershell
%USERPROFILE%\.dotnet\dotnet.exe <repo>\src\TsubasaSharp.Benchmarks\bin\Release\net11.0\TsubasaSharp.Benchmarks.dll --mode hotloop --sources 16 --repairs 4 --payload 1200 --warmup-ms 1500 --measure-ms 3000 --samples 5 --json <json> --commit 4dd9191 --runtime-kind coreclr
```

Go oracle（每轮一次；`<json>` 替换为 `raw/round-NN-go.json`）：

```powershell
<repo>\artifacts\m0\go-m0hot.exe --mode hotloop --sources 16 --repairs 4 --payload 1200 --warmup-ms 1500 --measure-ms 3000 --samples 5 --json <json> --commit 4dd9191
```

说明：`--runtime-kind coreclr` 是 C# 基准专用参数，Go oracle 的 flag 集不含它，脚本不会传给 Go；其余参数同名同值。

完整复现（从仓库根目录）：

```powershell
pwsh -NoProfile -File scripts/bench/run-m0-bench.ps1 -OutDir '<repo>\docs\dev\benchmarks\final' -Runs 3 -Cpu 3 -CpuNote 'CPU 3 fixed after pilot: CPU 0 quick smoke gave C# 1.914 vs Go 2.592 GB/s; exploratory single run on CPU 3 gave C# 5.460 vs Go 4.746 GB/s. Formal runs alternate process order each round to reduce ordering bias.' -Sources 16 -Repairs 4 -Payload 1200 -WarmupMs 1500 -MeasureMs 3000 -Samples 5 -GoOracleExe '<repo>\artifacts\m0\go-m0hot.exe' -Commit '4dd9191' -Force
```

## 输出文件

- `summary.json`：机读汇总（参数、硬件、命令、各轮数值与样本、中位数与比值）。
- `summary.md`：本文件。
- `raw/round-NN-csharp.json`、`raw/round-NN-go.json`：每个进程每轮原始 JSON。
- `raw/round-NN-*.stdout.log`、`raw/round-NN-*.stderr.log`、`raw/build-csharp.*.log`、`raw/dotnet-info*.log`：原始日志（本次 `-GoOracleExe` 模式未生成 `go-build.*.log`）。

