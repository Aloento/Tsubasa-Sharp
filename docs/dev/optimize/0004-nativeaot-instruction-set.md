# 优化记录 0004：NativeAOT 必须以本机指令集发布，SIMD 分支才不会被裁成标量回退

| 项 | 内容 |
| --- | --- |
| 状态 | **采纳**（Windows NativeAOT CI 基准固定 `IlcInstructionSet=native`） |
| 日期 | 2026-12-24 |
| 位置 | `.github/workflows/m0-nativeaot.yml`、`scripts/bench/run-m0-nativeaot.ps1`、`docs/dev/benchmarks/nativeaot-ci/` |
| 关联 | [PLAN](../../PLAN.md) §5.7 G0；[运行时形态 ADR](../adr/runtime-form.md)；[基准方法](../benchmarks/methodology.md) |

## 发现

1. 首次 GitHub Actions NativeAOT 任务（run `51472573227`，commit `c3a2948`）发布成功，digest 与 CoreCLR 一致，但 AOT 中位只有 **0.376 GB/s**，CoreCLR 为 **5.536 GB/s**（AOT/CoreCLR=0.0678）。原始摘要保留在 `nativeaot-ci/baseline-attempt-c3a2948.txt`。
2. AOT 原始 JSON 的 `cpuFeatures` 为 `aes=true, pclmulqdq=true, avx2=false, avx512f=false, avx512bw=false, avx512vl=false, gfni=true, gfni512=false`，而 `aead` 已是 Intel IPsec MB（原生库在运行期自己检测硬件）；`fecPath=scalar-table`。即：失败的并非 AOT 本身，而是基线 ILCompiler 镜像把托管 `Avx2.IsSupported`/`Gfni.V512.IsSupported` 折成 false，静默走了标量 FEC。
3. 这是“通过但慢”的陷阱：退出码、digest 与 JSON 校验全部成功，仅性能数字异常；因此脚本现增加检查：若同机 CoreCLR 报告 GFNI512 而 AOT 的 FEC 不是 `gfni512`，直接让 CI 失败。

## 改动

- AOT publish 增加 `-p:IlcInstructionSet=native`。ILCompiler 目标 `Microsoft.NETCore.Native.targets` 会把它转成 `--instruction-set:native`。
- 基准脚本/摘要记录 `aotInstructionSet=native`，并明确这是**面向构建机 CPU 特性**的 AOT 配置，不能当作可在任意旧 x64 运行的基线二进制分发；服务端若采用 AOT，须按目标 CPU 特性分别构建或提供基线/回退产物。CoreCLR 发布不变，运行期仍按 CPU 特性选择 FEC/AEAD 路径。
- 没有修改算法、工作量或阈值；CoreCLR 与 NativeAOT 跑同一个 `TsubasaSharp.Benchmarks` 发布代码、同一组 flags。

## 证据（GitHub Actions run `51473110256`，commit `21a766b`）

| 指标 | NativeAOT (`native`) | CoreCLR |
| --- | --- | --- |
| 中位逻辑吞吐 | **5.441 GB/s** | **5.602 GB/s** |
| 中位 sealed 吞吐 | 5.513 GB/s | 5.677 GB/s |
| 中位 ns/代 | 3529.0 | 3427.2 |
| AOT/CoreCLR 逻辑吞吐比 | **0.9711×** | — |
| FEC 路径 | `gfni512` | `gfni512` |
| AEAD | Intel IPsec MB 3.1.0-dev (`9a691004278e`)，VAES/VPCLMULQDQ/GFNI/AVX-512F | 同左 |
| `DynamicCodeSupported` | false | true |
| digest | `4c5946ad20ec737b` | `4c5946ad20ec737b` |

- 全部原始 JSON、environment、publish 日志与 run 元数据见 `docs/dev/benchmarks/nativeaot-ci/`。AOT 5 样本：5.418、5.441、5.441、5.441、5.425 GB/s；CoreCLR：5.602、5.611、5.595、5.587、5.607 GB/s。
- 这是 GitHub 托管 Windows runner 上的一次同作业前后对照（非固定物理 CPU 的 3 轮交替正式基准）；它证明 AOT 与 CoreCLR 可运行且在同一 SIMD 路径上量级一致。本机 4dd9191 的 3 轮 C#/Go 对照与 10 分钟 soak 仍是 CoreCLR 数据，不外推为 AOT。
- 首次失败的 AOT run 仍保留 GitHub artifact；本地无 MSVC/Windows SDK 的 `vswhere` 阻断仍是环境事实，见 `nativeaot-publish-failure.log` 与 [runtime-form ADR](../adr/runtime-form.md)。

## 风险 / 回滚

1. `native` 构建与主机 CPU 绑定：在高特性 CPU 上构建的二进制在缺少 AVX-512/GFNI 的机器上可能因托管代码中直接发射的 AVX-512 指令而不可运行（不能依赖 `IsSupported` 兜底）。发布者必须按目标机器选指令集；需要通用分发的 AOT 构建应使用明确的保守 `IlcInstructionSet` 或 CoreCLR，并通过同样的 `fecPath` 检查。
2. 回滚：只改回 `scripts/bench/run-m0-nativeaot.ps1` 的 publish 参数与检查即可；基线尝试数据与 `docs/dev/benchmarks/nativeaot-ci/` 仍在。不要在没有同机性能对照的情况下默认回到标量 AOT。