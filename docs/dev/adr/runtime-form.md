# ADR：运行时形态（CoreCLR 默认；CLI AOT 冒烟通过；产品服务/TUN AOT 未验证）

| 项 | 内容 |
| --- | --- |
| 状态 | **v19 当前：M0 默认 CoreCLR Release；独立 CLI 的 NativeAOT 冒烟（最新 run `51671182857` @`b0995b3`，Windows/Linux x64，基线/FEC、M3 TSMS/1 relay+socks5、M4 obfs 短时无损回环）通过；产品服务/TUN 集成 AOT、NativeAOT 单测/性能/长稳未验证；v19 本地 Release 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success。共享 benchmark 的历史 AOT 对照是 Intel IPsec MB 路径，v19 未重跑；AWS-LC 仅库级矩阵通过。逐 RID 最终形态未定，G0 未通过** |
| 日期 | 2026-12-24（v19 更新） |
| 关联 | [PLAN](../../PLAN.md) §5.1、§5.3、§5.7、§9、§10.2；[原生 AEAD 矩阵](native-aead-matrix.md)；[历史密码学 ADR](crypto-libraries.md)；[基准汇总](../benchmarks/final/summary.md)；[Avalonia ADR](avalonia-shell.md)；[M5 报告](../m5-report.md) |

## 1. 决策

1. **M0 仍以 CoreCLR Release 作为默认执行与测量形态。** Windows x64 本地合成热路径、Benchmark、测试与 Avalonia 外壳均在 `net11.0`、C# 15、Release 的 CoreCLR 上验证；历史正式 C#/Go 三轮与 soak 只代表当时的 CoreCLR + Intel IPsec MB 路径，不是 AOT 或当前 AWS-LC 数字。
2. **NativeAOT 仍是服务端计划目标，但只有独立 CLI 冒烟与历史 benchmark 对照。** 最新 CLI run `51671182857`（`b0995b3`；run.json 记录 Windows/Linux x64 两 job success，以下细项与二进制来自[归档 Linux 摘要](../evidence/aot-m3m4-b0995b3/summary.md)）以默认指令集发布：Linux 原生 CLI 运行 `--help`、1024 B 基线、FEC 5120 B、本地 TSMS/1 `relay`+`socks5` 及 `--obfs --obfs-prefix tls`（各 4 档 1/1024/65536/131072 B），摘要记录 2/2 stage、8/8 检查、395,266 B、`allStopped=true`；ELF 3,759,272 B、SHA-256 `e9b68632…5ba070`。这是短时无损 loopback 冒烟，不覆盖上游 streams、HARQ 丢包、Look/Config/Padding、M5 FakeTcp、性能或产品服务/TUN。历史 run `51631027362` @`88cfd13` 与 `51607268171` @`28ef5f1` 为同一 smoke 的旧记录。
3. **每个 RID 的最终形态仍推迟决定。** 唯一可比的 benchmark NativeAOT 对照 run `51473110256`（`21a766b`）为 GitHub runner 单次、Windows x64、`IlcInstructionSet=native`、历史 Intel IPsec MB 路径（AOT 5.441 vs CoreCLR 5.602 GB/s，0.9711×，digest 一致）；v19 已用 AWS-LC 替换 Intel，尚无该后端下的 AOT hotloop、alloc/soak、启动/RSS/p99 结果。Android/iOS 与 Avalonia AOT 兼容性也无足够数据。
4. **不切换语言、不启动 Rust 退路。** 本机 Windows 缺 MSVC/Windows SDK 的工具链限制仍在，但 CI 已证明共享路径可发布运行；没有 C#/.NET 性能失败证据或负责人授权，先按 PLAN §5.7 要求继续 C#/.NET。

## 2. 证据与边界

| 项目 | 已观察到的事实 | 依据 |
| --- | --- | --- |
| CoreCLR 构建与测试 | v19 `eef41c1` 产品代码 本地 Release 全解 **638 passed / 0 warnings / 0 errors**（Crypto 51 + Protocol 132 + Socks5 44 + Streams 26 + Obfs 24 + Config 94 + Look 117 + UpstreamStreams 22 + Carrier 45 + FakeTcp 83）；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认 v14 历史 run `51646942315`（`3cb0cd3`，617 项）两 OS 成功 | [M0 报告](../m0-report.md)、[M5 报告](../m5-report.md)、[v14 CI 记录](../evidence/v13-ci-root-3cb0cd3.json) |
| 原生 AEAD 当前矩阵 | v19 `7d87540` 用 AWS-LC v5.19.0 替换 Intel；run `51664077736`（`e45d355`）五 job：linux-x64/linux-arm64/macos-arm64/windows-x64 各 Crypto 51/51 `awslc` 且强制原生；windows-arm64 51/51 `bcl`；Android 两库仅编译、未打包/加载，iOS 未测 | [原生 AEAD 矩阵](native-aead-matrix.md)、[运行时记录](../evidence/awslc-runtime-51664077736/run.json) |
| 历史 NativeAOT benchmark 对照 | run `51473110256` @`21a766b`：`IlcInstructionSet=native` 后走 `gfni512` + Intel IPsec MB；AOT 5.441 vs CoreCLR 5.602 GB/s（0.9711×），digest `4c5946ad20ec737b` 一致；仅 benchmark app、单次 runner。首次基线 run `51472573227` @`c3a2948` 因 ILCompiler 折叠 SIMD 判断落到 `scalar-table`，只有 0.376 GB/s（0.0678×），记录于 [优化记录 0004](../optimize/0004-nativeaot-instruction-set.md) | [nativeaot-ci/summary.json](../benchmarks/nativeaot-ci/summary.json)、`baseline-attempt-c3a2948.txt`（历史文件名） |
| 本机 Windows AOT 工具链 | 仍缺 MSVC 链接器/Windows SDK 且非管理员；历史 `nativeaot-publish-failure.log` 的 `vswhere.exe failed to locate Visual Studio...VC.Tools.x86.x64` 限制仍在；CI 成功不代表本机已修复 | [M0 报告](../m0-report.md) §4.2、历史失败日志 |
| CLI NativeAOT 当前证据 | run `51671182857` @`b0995b3` 两 RID success，短时回环；无 M5 FakeTcp、无丢包/HARQ/FEC 恢复、无性能/长稳；单测仍在 CoreCLR。AWS-LC 库矩阵不等同 CLI/服务 AOT 专项验证 | [AOT 摘要](../evidence/aot-m3m4-b0995b3/summary.md)、[m1-cli-nativeaot.yml](../../../.github/workflows/m1-cli-nativeaot.yml) |
| 桌面与 Android | 桌面三端 self-contained CoreCLR Release 与 8 s 存活 CI `51472938264` @`cd7408d`；Android CI `51611425589` @`160c06c` debug-signed CoreCLR APK、API 36 x86_64 KVM 模拟器冷启动 TotalTime 7914 ms/8 s 存活/前台与截图。无 Android 真机、正式 AAB、交互/数据面 smoke、CI 启动耗时、桌面 AOT 或 iOS 构建；v19 Android AWS-LC 库未打包 | [Avalonia ADR](avalonia-shell.md)、[Android 摘要](../evidence/android-shell-160c06c/summary.md) |
| 最终形态边界 | 历史 AOT hotloop 仅一次 Windows x64 runner 对照；CLI AOT 是分片冒烟；无 NativeAOT 测试套件、无产品服务/TUN AOT、无生产启动/RSS/p99、无 Avalonia AOT 或逐 RID 同机对比；不能宣称任何 RID 最终形态已选定 | [M0 报告](../m0-report.md) §4.2 |

## 3. 阻断项与下一步（G0）

- **产品服务/TUN 集成 NativeAOT 未验证（G0 缺口）。** 先对实际产品服务/TUN 项目做 AOT 发布，并在 AOT 下运行协议测试、上游 streams/互通（含 FEC/HARQ 丢包）、启动/RSS/稳态吞吐/p99，处理 AOT/trim 告警；不能用共享 benchmark 或 CLI 冒烟替代。
- **每个 RID 的最终形态未决定。** 当前 AWS-LC 后端未重跑 AOT 性能对照；需先在目标 RID 上完成同机 CoreCLR/NativeAOT、同脚本同参数、校验 digest 与 `fecPath`、记录 `runtimeKind` 的实验，再更新 ADR。`IlcInstructionSet=native` 绑定构建机 CPU，分发需按目标构建或选保守指令集。
- **UI G0 仍部分通过。** 桌面三端与 Android 仅有 CoreCLR 发布/存活与模拟器壳层证据，缺 CI 启动耗时、数据面 smoke、真机/正式签名/交互验收；CoreCLR 冒烟不是 AOT 证据。
- **本地复现前置**：在 Windows x64 构建机由管理员安装 VS Build Tools“使用 C++ 的桌面开发”与 Windows SDK 后重跑发布；本机当前仍失败。CI 成功不能写成本机已修复。
- **原生后端与移动资产**：Android AWS-LC 库要进入 APK 并在设备/模拟器验证，iOS 需工程目标与库策略；win-arm64 当前自动回退 BCL。AWS-LC 的 hotloop/alloc/soak/AOT 性能仍是待做项，不用历史 Intel 数字替代；自动包长实验已回滚（[优化记录 0005](../optimize/0005-rejected-auto-sizing.md)）。

## 4. 后果与纪律

- CoreCLR 可继续开展合成基准、测试与外壳验证；独立 CLI 有 Windows/Linux x64 短时 NativeAOT 功能证据；产品服务/TUN、Avalonia、macOS/Android/iOS 与逐 RID 最终形态不能据此宣称为已通过或已选定。
- 不把 CoreCLR 数字写成 AOT 结果，不把历史 Intel IPsec MB 数字写成 AWS-LC 结果，不把共享 benchmark/CLI 冒烟写成产品服务/TUN 或 UI G0 通过。
- 历史首次 AOT baseline run 的 `scalar-table` 结果说明退出码/digest 相同不足以证明性能路径；后续对照须校验 `fecPath`、`IlcInstructionSet`、`runtimeKind` 与 AEAD 后端。

## 5. 复现命令（PowerShell，仓库根）

```powershell
dotnet --info
# v19 本地 Release 构建与全量测试（638 项；未提交最终 CI）
dotnet build TsubasaSharp.slnx -c Release --nologo
dotnet test TsubasaSharp.slnx -c Release --no-build --nologo

# 3 轮 CoreCLR C#/Go 同核对入口（当前脚本/代码使用 AWS-LC；历史 Intel 结果不可由当前代码直接复现，不得标成 AWS-LC）
pwsh -File scripts/bench/run-m0-bench.ps1 -OutDir artifacts/m0/reproduce -Cpu 3 -Runs 3 -WarmupMs 1500 -MeasureMs 3000 -Samples 5 -GoOracleExe artifacts/m0/go-m0hot.exe -Commit fc8c402

# NativeAOT benchmark 对照（脚本现已检查 libtsubasa_awslc.dll 并记录 aead/aeadStatus；本机需 MSVC+Windows SDK；v19 尚无 AWS-LC 下的新 AOT 性能对照结果）
pwsh -File scripts/bench/run-m0-nativeaot.ps1

# CLI NativeAOT 冒烟由 GitHub Actions 最新 run 51671182857 @b0995b3 覆盖；历史结果仍保留
gh workflow run m1-cli-nativeaot.yml --ref main -R Aloento/Tsubasa-Sharp
```

- 历史 benchmark 参数/原始数据见 [基准汇总](../benchmarks/final/summary.md)、[nativeaot-ci](../benchmarks/nativeaot-ci/summary.json) 与 [优化记录 0004](../optimize/0004-nativeaot-instruction-set.md)；最新 CLI 冒烟见 [摘要](../evidence/aot-m3m4-b0995b3/summary.md)。
- 原生 AEAD 构建与运行时矩阵命令见 [原生 AEAD 矩阵 ADR](native-aead-matrix.md)；桌面/Android 证据见 [Avalonia ADR](avalonia-shell.md)。
