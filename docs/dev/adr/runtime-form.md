# ADR：运行时形态（CoreCLR 已实测；共享基准与独立 CLI 的 NativeAOT 已由 CI 验证；产品服务/TUN 集成仍待验证）

| 项 | 内容 |
| --- | --- |
| 状态 | **M0 默认采用 CoreCLR Release；共享 Crypto/FEC+Benchmarks 的 NativeAOT CI 对照（run 51473110256，单次 GitHub runner）与独立 CLI 的 NativeAOT 冒烟（最新 run 51631027362 @88cfd13，Windows/Linux x64，覆盖基线/FEC、M3 relay+socks5 与 M4 obfs 的短时回环；M5 FakeTcp 未在冒烟内）已通过；Android 壳层 CI 构建+模拟器启动（run 51611425589）已通过，仅调试签名/CoreCLR/模拟器。全量测试 596 项、CI run 51631027395 @88cfd13 通过。产品服务/TUN 集成的 AOT、NativeAOT 单测/性能/长稳未验证；逐 RID 最终形态未定，G0 未通过** |
| 日期 | 2026-12-24（v12 同步 M5 首片、596 项测试与最新 CI；历史 run 保留） |
| 关联 | [PLAN](../../PLAN.md) §5.1、§5.3、§5.7、§9、§10.2；[密码学 ADR](crypto-libraries.md)；[基准汇总](../benchmarks/final/summary.md)；[Avalonia 外壳 ADR](avalonia-shell.md) |

## 1. 决策

1. **M0 仍采用 CoreCLR Release 作为默认执行与测量形态。** Windows x64 本地构建的 Crypto FEC/AEAD 热路径、Benchmark 与 Avalonia 外壳均以 `net11.0`、C# 15、`-c Release` 的 CoreCLR 运行；已有本地启动/内存、正式 C#/Go 三轮对照和 10 分钟 soak 等数字只代表这一形态。新增的 CI NativeAOT 对照只补充共享基准路径的证据，不替换默认形态，也不使现有 CoreCLR 数字变成 AOT 数字。
2. **NativeAOT 仍是服务端计划目标；已由 CI 验证共享基准与独立 CLI 的短时回环冒烟，产品服务/TUN 集成仍是缺口。** GitHub Actions run 51473110256（push `21a766b`）在 `windows-latest` x64 上用 `IlcInstructionSet=native` 成功发布并运行 `TsubasaSharp.Benchmarks`：digest 与同作业 CoreCLR 一致，FEC/AEAD 路径一致，单次对照的 NativeAOT/CoreCLR 中位逻辑吞吐为 0.9711×。最新 CLI 冒烟 run 51631027362（push `88cfd13`，success；历史 run 51607268171 @28ef5f1）在 `windows-latest` 与 `ubuntu-latest` 用默认指令集发布 `TsubasaSharp.Cli`：`--help`、1024 B 基线 UDP、5120 B outer-FEC，以及 M3 `relay`+`socks5`（TSMS/1）和 M4 `--obfs --obfs-prefix tls` 的 4 个载荷（1/1024/65536/131072 B）均通过，合计 2/2 阶段、8/8 检查、395,266 B，`allStopped=true`（见 [AOT 摘要](../evidence/aot-m3m4-28ef5f1/summary.md) 与 [M4 报告](../m4-report.md)）。此前 run 51485260649（`456f2fc`）只验证 `--help` 与 1024 B 回显（[历史证据](../evidence/m1-cli-aot-456f2fc/summary.md)），是历史快照。以上均不等于产品服务/TUN 集成通过 AOT、不等于 NativeAOT 单测/性能/长稳或 Avalonia 外壳 AOT，也未覆盖上游 streams/Look/Config/Padding 或丢包恢复；目前尚无独立服务端产品项目。更早失败尝试（run 51484029916、51484636614）记录了 FEC flusher 会话生命周期回归与 Windows UDP reset 处理，最终修复在 `456f2fc`。
3. **每个 RID 的最终运行时形态仍推迟决定。** Windows x64 共享热路径已有一次可比的 CI AOT 对照，但服务端、客户端最终形态，其他 RID，以及启动、RSS、p99、Avalonia 兼容性均未测；`IlcInstructionSet=native` 又绑定构建机 CPU 特性。在目标 RID 上以同机 CoreCLR/NativeAOT 对比取得数据（见 [PLAN](../../PLAN.md) §5.3）之前，不为任何 RID 选定最终形态。
4. **不切换语言，不启动 Rust 退路。** 本机 AOT 发布受阻是工具链问题，CI 已证明共享路径能构建运行，且没有 C#/.NET 性能失败的证据；PLAN §5.7 的退路要求先穷尽 C#/.NET 11 优化并以数据提交 ADR，唯一备选是 Rust 且需负责人确认。当前既未授权，也不具备启动该退路的证据。

## 2. 证据

| 项目 | 已观察到的事实 | 证据 |
| --- | --- | --- |
| 工具链与语言 | .NET SDK 11.0.101；运行时 11.0.1（`Microsoft.NETCore.App 11.0.1`）；`global.json` 固定 SDK；`Directory.Build.props` 设 `net11.0`、`LangVersion 15.0`、`TreatWarningsAsErrors=true` | [global.json](../../../global.json)、[Directory.Build.props](../../../Directory.Build.props)、`dotnet-info.log` |
| 解决方案范围 | M0 时 `TsubasaSharp.slnx` 含 Crypto、Benchmarks、Crypto.Tests、App.Avalonia 四个项目；v10 已有 8 个测试项目（Crypto/Protocol/Socks5/Streams/Obfs/Config/Look/UpstreamStreams）；v12 增至 10 个（新增 Carrier 45、FakeTcp 62；Protocol 124；全量 596 项）以及协议、CLI、基准与 Look 工具等工程。仍无独立服务端产品项目或 TUN 引擎集成；`TsubasaSharp.Cli` 的 server/client/relay/socks5 属分片测试 CLI（TSMS/1 回环），最新 NativeAOT 冒烟见下条，未做 NativeAOT 单测、性能、长稳或产品服务/TUN 验收 | [TsubasaSharp.slnx](../../../TsubasaSharp.slnx) |
| CoreCLR 构建与测试 | M0 Release 构建通过；v12 当前本地 Release 全解决方案 **596 passed / 0 warnings / 0 errors**（Crypto 38 + Protocol 124 + Socks5 44 + Streams 26 + Obfs 24 + Config 94 + Look 117 + UpstreamStreams 22 + Carrier 45 + FakeTcp 62），CI run `51631027395`（`88cfd13`）两 OS 成功；v10 历史快照 `c47c1b5`/`51616294806` 为 486 项；更早 `456f2fc` 的 93 项结果保留在 [M2 报告](../m2-report.md) | [密码学 ADR](crypto-libraries.md)、[Avalonia ADR](avalonia-shell.md)、[M5 报告](../m5-report.md) |
| 正式基准（CoreCLR） | 正式 C#/Go hotloop 汇总记录 `runtimeKind=coreclr`、GC `workstation`、`tieredCompilation=true`；AEAD 使用随仓库的 Intel IPsec MB，FEC 为 `gfni512`。3 轮中位数：C# 5.459 GB/s，Go oracle 4.776 GB/s，C#/Go=1.1431×（Windows x64，仅 CoreCLR） | [summary.md](../benchmarks/final/summary.md)、[summary.json](../benchmarks/final/summary.json) |
| 基准模式 | 程序支持 `hotloop`、`components`、`alloc`、`soak`；`--runtime-kind` 缺省按 `RuntimeFeature.IsDynamicCodeSupported` 自动判为 `coreclr`/`nativeaot`，也可显式传入 | [Program.cs](../../../src/TsubasaSharp.Benchmarks/Program.cs) |
| 密码与 FEC 回退 | CoreCLR 下 Windows x64 可选加载 Intel IPsec MB DLL，缺失或 CPU/平台不满足时回退 .NET 内置 `AesGcm`；托管 FEC 按 CPU 选择 GFNI/AVX-512、AVX2 或 scalar。CI 的 NativeAOT 对照两边都加载 Intel IPsec MB 并走 `gfni512`；AOT 的指令集发布选项会改变托管 FEC 路径（见下） | [密码学 ADR](crypto-libraries.md)、[Crypto.csproj](../../../src/TsubasaSharp.Crypto/TsubasaSharp.Crypto.csproj) |
| AOT/裁剪分析器 | `Benchmarks` 设 `IsAotCompatible=true`、`IsTrimmable=true`；`Crypto` 另设 `EnableAotAnalyzer=true`、`EnableTrimAnalyzer=true`。构建无 AOT/裁剪告警，但这只是静态检查，不是 NativeAOT 发布、运行或 SIMD 路径正确的证明：首次 AOT CI 尝试发布成功且 digest 正确，却静默落到 `scalar-table`（见下） | [Benchmarks.csproj](../../../src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj)、[Crypto.csproj](../../../src/TsubasaSharp.Crypto/TsubasaSharp.Crypto.csproj)、[Directory.Build.props](../../../Directory.Build.props) |
| 本机 NativeAOT 发布（仍阻断） | 本机 Windows x64 的 `src/TsubasaSharp.Benchmarks` 以 `-r win-x64 -p:PublishAot=true -p:SelfContained=true` 发布，在 ILCompiler 的本机前置检查阶段失败，未产出原生可执行文件：`vswhere.exe failed to locate Visual Studio with Microsoft.VisualStudio.Component.VC.Tools.x86.x64. Ensure you have all the required prerequisites documented at https://aka.ms/nativeaot-prerequisites, in particular the Desktop Development for C++ workload in Visual Studio.` 本机没有可用的 MSVC 链接器与 Windows Kits 库，当前用户不是管理员；该本地限制仍然存在，CI 结果不代表本机已修复 | `nativeaot-publish-failure.log`（证据副本；原始 `artifacts/m0/publish-aot.log` 已忽略）；失败点 `Microsoft.NETCore.Native.Windows.targets(152,5)` |
| NativeAOT 发布与运行（CI 成功） | GitHub Actions run 51473110256（commit `21a766b`，`windows-latest` x64，job success）成功发布并运行 NativeAOT：产物含 `TsubasaSharp.Benchmarks.exe` 与 `libIPSec_MB.dll`；`runtimeKind=nativeaot`、`dynamicCodeSupported=false`、`fecPath=gfni512`，加载 Intel IPsec MB 3.1.0-dev；5 样本 hotloop 中位逻辑吞吐 5.441 GB/s（sealed 5.513）vs 同作业 CoreCLR 5.602 GB/s（sealed 5.677），NativeAOT/CoreCLR=0.9711×，digest 均为 `4c5946ad20ec737b`。发布参数含 `IlcInstructionSet=native`；这是单次 GitHub 托管 Windows runner 的同作业前后对照，不是固定物理机的 3 轮统计 | `summary.txt`、[summary.json](../benchmarks/nativeaot-ci/summary.json)、[run.json](../benchmarks/nativeaot-ci/run.json)、`files-aot.txt`、[m0-nativeaot.yml](../../../.github/workflows/m0-nativeaot.yml)、[run-m0-nativeaot.ps1](../../../scripts/bench/run-m0-nativeaot.ps1) |
| 首次 NativeAOT CI 尝试与指令集陷阱 | 首次 GitHub Actions NativeAOT 任务 run 51472573227（commit `c3a2948`）发布成功，但 NativeAOT 中位 0.376 GB/s vs CoreCLR 5.536 GB/s（AOT/CoreCLR=0.0678×），digest 仍一致：基线 ILCompiler 镜像把 `Avx2.IsSupported`/`Gfni.V512.IsSupported` 折成 false，托管 FEC 静默走 `scalar-table`。之后改用 `-p:IlcInstructionSet=native`，并在脚本中增加“同机 CoreCLR 为 `gfni512` 而 AOT 不是则失败”的校验 | `baseline-attempt-c3a2948.txt`、[优化记录 0004](../optimize/0004-nativeaot-instruction-set.md) |
| NativeAOT 对比边界 | 性能对照仅覆盖共享 `TsubasaSharp.Benchmarks`（Crypto）的 hotloop（每次 5 个样本；含一次判定为不可比的 scalar 基线尝试）；未执行 NativeAOT 测试套件、NativeAOT 的 C#/Go 三轮对照、alloc/soak、启动/RSS/p99。另有一个独立的 CLI AOT 冒烟（下条），不是性能/测试套件/产品集成证据。既有这些数据仍是 CoreCLR，或未测 | — |
| CLI NativeAOT 发布与冒烟（CI 成功） | GitHub Actions run `51607268171`（push `28ef5f1`，Windows 与 Linux x64 job 均 success；最新 `51631027362` @`88cfd13` 继续通过相同 smoke，下列包体大小来自本历史 run）：[m1-cli-nativeaot.yml](../../../.github/workflows/m1-cli-nativeaot.yml) 用默认指令集（非 `IlcInstructionSet=native`）发布 CLI，执行 `--help`、1024 B 基线 UDP、5120 B outer-FEC，以及 M3 `relay`+`socks5` 与 M4 `--obfs --obfs-prefix tls` 各 4 载荷（1/1024/65536/131072 B）的短时回环；2/2 阶段、8/8 检查、395,266 B，`allStopped=true`。`win-x64` PE 3,537,920 B；`linux-x64` ELF 3,705,448 B（SHA-256 见 [摘要](../evidence/aot-m3m4-28ef5f1/summary.md)）。之前 run `51485260649`（`456f2fc`）只覆盖 `--help`+1024 B 回显（[历史证据](../evidence/m1-cli-aot-456f2fc/summary.md)）；早先失败尝试（`51484029916`/[`attempt1`](../evidence/m1-cli-aot-attempt1/summary.md)，`51484636614`/[`attempt2`](../evidence/m1-cli-aot-attempt2-linux/summary.md)）记录了 FEC flusher 生命周期与 Windows UDP reset 回归，最终修复 `456f2fc` | 仅短时无损回环冒烟，无丢包/乱序/HARQ/FEC 恢复/性能/长稳；不覆盖上游 streams、Look、Config/Padding、真实 TUN、Android/macOS 或产品服务/TUN 集成。不是 NativeAOT 单测或最终形态证据 |
| M0 早期构建/测试 CI（历史） | GitHub Actions run 51465829515（push `4dd9191`）：`windows-latest` 与 `ubuntu-latest` 的 Release 构建/测试成功；该 run 不启动 GUI，不测 TUN 或性能 | [ci-4dd9191.json](../evidence/ci-4dd9191.json)、[ci.yml](../../../.github/workflows/ci.yml) |
| M0 桌面 CI（CoreCLR，历史快照） | M0 Desktop Shell run 51472938264（push `cd7408d`）：Windows x64、Linux x64、macOS arm64 三个 job 全部 success；每端完成 Release self-contained CoreCLR 发布与短时（最多 8 秒）启动存活冒烟。仅证明发布与短时存活，不是启动耗时、交互或视觉验收，且不含 Android | [desktop-ci-51472938264.json](../evidence/desktop-ci-51472938264.json)、[m0-desktop.yml](../../../.github/workflows/m0-desktop.yml)、[Avalonia ADR](avalonia-shell.md) |
| Android 壳层 CI（CoreCLR） | M0 Android run 51611425589（push `160c06c`）success：Release `net11.0-android37.0` 调试签名 APK 28,601,668 B（arm64-v8a+x86_64 `libcoreclr`）在 API 36 x86_64 KVM 模拟器安装/冷启动（`TotalTime=7914 ms`、`WaitTime=7960 ms`），8 s 后 pid 2147 存活且 `topResumed`，截图真实仪表盘；[摘要](../evidence/android-shell-160c06c/summary.md)、[m0-android.yml](../../../.github/workflows/m0-android.yml) | 仅 CI 调试签名模拟器单次样本，无真机、发布签名/AAB、完整交互/后台恢复/性能或数据面 smoke；不是 NativeAOT，也不是 TUN 集成证据 |
| 平台覆盖边界 | 本机只跑过 Windows x64 的构建/启动；Linux x64、macOS arm64 只有 CI 的 CoreCLR 发布与短时冒烟，没有本地、交互或截图级视觉证据；Android 只有 CI 调试签名模拟器壳层冷启动/短时存活/单张截图，iOS 未构建/启动；本地无可用 GUI/Android 自动验收。CI 构建/测试不等于 GUI 启动，桌面三端冒烟与 Android 壳层启动不能替代完整 UI G0，CoreCLR 冒烟不等于 AOT 通过 | [Avalonia ADR](avalonia-shell.md) |

## 3. 阻断项（G0）与下一步

与本 ADR 直接相关的 G0 阻断项：

- **产品服务/TUN 集成的 NativeAOT 未验证（仍属 G0 缺口）。** CI 已证明共享 benchmark 路径可用 NativeAOT 发布/运行（`IlcInstructionSet=native`），独立 CLI 的最新 NativeAOT 冒烟（run 51631027362，默认指令集）已在 Windows/Linux x64 通过 `--help`、基线/FEC、M3 TSMS/1 relay+socks5 与 M4 obfs TLS 的短时无损回环；但尚无独立产品服务端项目或 TUN 集成，也未在 NativeAOT 下跑单测、上游 streams/丢包恢复/性能/长稳，Look/Config/Padding 也不在 CLI 冒烟内。本地 Windows MSVC 工具链仍缺。共享 benchmark 或 CLI 分片冒烟不能替代产品服务级验收。
- **每个 RID 的最终运行时形态未决定。** Windows x64 共享路径只有一次可比的 CI AOT hotloop 对照（另有一次被修正的 scalar 基线尝试）；服务端/客户端 AOT、Linux/macOS 等 RID、启动/RSS/p99 与 Avalonia 兼容性均无足够数据，不能填写“已选定”。
- **UI G0 仍为部分通过。** 桌面三端（Windows x64、Linux x64、macOS arm64）的 CoreCLR self-contained 发布与短时启动存活冒烟已在 CI 通过（run 51472938264），Android 也有 CI 调试签名 CoreCLR APK 的模拟器冷启动/8 s 存活/截图（run 51611425589）；但桌面启动耗时未在 CI 采集、无交互/截图级视觉验收，Android 缺真机/发布签名/完整交互与数据面 smoke。CoreCLR 冒烟不是 AOT 证据，桌面三端也不是 Android 的替代证据，Android 壳层也不代表 TUN/数据面通过；详见 [Avalonia ADR](avalonia-shell.md)。

下一步按顺序执行（完成前本 ADR 保持“服务端 AOT 未闭、逐 RID 未决”）：

1. **（G0）把 CLI NativeAOT 冒烟扩展为产品服务/TUN 集成的 AOT 验收。** 最新 CLI 冒烟（run 51631027362 @88cfd13）已覆盖 Windows/Linux x64 的基线/FEC、M3 TSMS/1 relay+socks5 与 M4 obfs TLS 回环；下一步在具备 MSVC/Windows SDK 或 clang 的构建机或 CI 上对实际产品服务/TUN 集成做 NativeAOT 发布，在 NativeAOT 下运行协议测试、上游 streams/互通（含丢包与 FEC 恢复）、启动/RSS/稳态吞吐与 p99，并处理 AOT/trim 告警。共享 `Benchmarks` 或 CLI 分片冒烟不能替代该验收。
2. **在 NativeAOT 下补齐测试与基准证据。** 目前只有共享 hotloop 的 CI 对照（修复后一组 5 样本；基线尝试已判不可比）和 CLI 分片冒烟（最新 run 51631027362 @88cfd13；M5 FakeTcp 未在该冒烟内）；需覆盖 NativeAOT 测试、`alloc`/`soak`、启动/RSS/p99，以及（若选择 AOT 客户端）Avalonia 启动/渲染兼容性。任何对比都须同机、同脚本/参数、校验 digest，并显式记录 `runtimeKind` 与 `fecPath`；不要复用 CoreCLR 的 3 轮 C#/Go、soak 或 CLI 冒烟数字。
3. **补齐本地复现前置并复跑发布。** 在 Windows x64 构建机由管理员安装 Visual Studio Build Tools 的“使用 C++ 的桌面开发”工作负载（含 `Microsoft.VisualStudio.Component.VC.Tools.x86.x64`）和 Windows SDK；本机当前缺 MSVC 链接器/Windows Kits 库且用户非管理员。安装后运行第 5 节的 publish 或脚本，确认退出码为 0、生成原生可执行文件并保存新日志。CI 成功不表示本机已修复。
4. **确定各目标平台的指令集与工具链策略。** `IlcInstructionSet=native` 面向构建机 CPU 特性，不能当作通用 x64 分发基线；服务端若用 AOT，须按目标 CPU 特性分别构建，或选保守指令集/回退产物，并同时检查 `fecPath`。Linux x64 发布需 clang，macOS 需 Xcode CLT，Android/iOS 需相应 .NET 工作负载与平台工具链（见 PLAN §5.3）；不能用 Windows CI 结果替代。
5. **按目标 RID 的实测结果决定最终形态。** 在对应 RID 的服务端（及若纳入的客户端）完成同机 CoreCLR/NativeAOT 对比后，再逐 RID 更新本 ADR，写明选择与发布参数；在此之前保持未选定。

## 4. 后果

- **已获得：** M0 默认 CoreCLR Release 可继续开展合成基准与外壳验证；共享 Crypto/FEC+Benchmarks 路径在 Windows CI 上取得可发布、可运行的 NativeAOT 证据：使用 `IlcInstructionSet=native` 时与 CoreCLR 同走 `gfni512` + Intel IPsec MB，digest 相同，单次中位逻辑吞吐为 CoreCLR 的 97.1%。独立 CLI 的最新 NativeAOT 冒烟已在 Windows/Linux x64 通过（run 51631027362 @88cfd13，覆盖基线/FEC、M3 TSMS/1 relay+socks5 与 M4 obfs TLS 的短时回环；历史 run 51607268171 @28ef5f1）；三桌面端的 CoreCLR self-contained 发布与短时存活冒烟、Android 的 CI 调试签名 APK/模拟器启动也已补齐。
- **代价与风险：** benchmark 的 `IlcInstructionSet=native` 绑定构建机 CPU；基线指令集发布虽可成功且 digest 一致，却会静默落到 `scalar-table`（0.0678×），因此退出码、digest 或 AOT/trim 分析器通过都不足以证明性能路径；AOT 产物须记录并校验 `IlcInstructionSet` 和 `fecPath`。CLI 冒烟用默认指令集，只证明列出的短时无损回环分片，不能外推其丢包恢复/上游 streams/Look/Config/Padding 或吞吐、CPU、分配、长稳；也不覆盖产品服务/TUN。可用于性能结论的 AOT 对照只有一次托管 runner 的同作业 hotloop（另一组基线因 scalar 回退不可比），不是固定物理机的 3 轮统计，不能外推至服务端、Avalonia 或其他 RID；本机仍无 AOT 发布条件。Android 仅有 CI 调试签名/模拟器 CoreCLR 壳层（单次冷启动、8 s 存活、截图），无真机/发布签名/交互/数据面或 AOT 证据。M2/M3 的 FEC、HARQ/重排、上游 streams 互通与实测数据仍是 CoreCLR（或仅功能验证）。
- **纪律：** 不把 CoreCLR 的既有数字写成 NativeAOT 结果，也不把共享 benchmark 或 CLI 冒烟的 AOT 成功写成产品服务/TUN 集成、Avalonia 或 UI G0 通过；不因本机缺少工具链而降低 G0 门槛、改选语言或宣称 AOT 已全面可用。只有目标项目/RID 的实测证据齐全后才更新逐 RID 结论。

## 5. 复现命令

在仓库根目录执行（PowerShell）：

```powershell
# 环境
dotnet --info

# CoreCLR Release 构建与测试
dotnet build TsubasaSharp.slnx -c Release --nologo
dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release --no-build --nologo

# CoreCLR 基准（hotloop 示例；其余模式用 --mode components|alloc|soak）
dotnet src/TsubasaSharp.Benchmarks/bin/Release/net11.0/TsubasaSharp.Benchmarks.dll --mode hotloop --sources 16 --repairs 4 --payload 1200 --warmup-ms 1500 --measure-ms 3000 --samples 5 --runtime-kind coreclr --json artifacts/m0/my-hotloop.json

# NativeAOT 发布（需 VS Build Tools C++ 工作负载 + Windows SDK；本机当前失败，CI windows-latest 成功）
dotnet publish src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj -c Release -r win-x64 -p:PublishAot=true -p:SelfContained=true -p:IlcInstructionSet=native -o artifacts/m0-nativeaot/publish/aot

# CI 同款：采集环境、先后发布 CoreCLR/NativeAOT、校验 libIPSec_MB 与 digest/fecPath，并运行 hotloop
pwsh -File scripts/bench/run-m0-nativeaot.ps1
```

`run-m0-nativeaot.ps1` 在缺少 MSVC 工具链时会在 NativeAOT publish 阶段失败（本机日志见 `nativeaot-publish-failure.log`）。CI 作业定义在 [m0-nativeaot.yml](../../../.github/workflows/m0-nativeaot.yml)；完整结果与参数见 `summary.txt`、[summary.json](../benchmarks/nativeaot-ci/summary.json)、[run.json](../benchmarks/nativeaot-ci/run.json)、`files-aot.txt` 和 [优化记录 0004](../optimize/0004-nativeaot-instruction-set.md)，首次基线尝试见 `baseline-attempt-c3a2948.txt`。

三轮 C#/Go 对照的完整命令、Go oracle 路径与参数见 [基准汇总](../benchmarks/final/summary.md) 的“命令”一节，原始数据在 `docs/dev/benchmarks/final/raw/`。桌面三端发布与短时冒烟的详情及限制见 [Avalonia ADR](avalonia-shell.md)，对应证据为 [desktop-ci-51472938264.json](../evidence/desktop-ci-51472938264.json) 与 [m0-desktop.yml](../../../.github/workflows/m0-desktop.yml)；Android 壳层构建/模拟器证据见 [Avalonia ADR](avalonia-shell.md) §2 与 [summary.md](../evidence/android-shell-160c06c/summary.md)，工作流为 [m0-android.yml](../../../.github/workflows/m0-android.yml)。
