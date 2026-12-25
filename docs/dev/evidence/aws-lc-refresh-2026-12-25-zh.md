# AWS-LC 当前后端基准刷新（2026-12-25，Windows x64）

> 角色：独立 benchmark/evidence 子代理（bench-aws-lc）。采集与运行时间：2026-12-25 04:30–04:52 +01:00。
> 目的：2026-12-25 的基线差距审计指出，G0/G4/G5/G11 里不少数据仍来自已移除的 Intel IPsec MB 历史路径。本页用**当前 AWS-LC v5.19.0 原生后端**重跑现有可执行的合成基准，替换“当前后端未重跑”的空白。
注：证据包中的绝对开发机路径已替换为 `<repo>` / `<user-home>` / `<upstream-checkout>` 占位符；数字、命令参数与结果未改动。

> 结论口径：**本页只补充当前后端的合成基准实测；G0–G14 仍无完整通过项，不构成任何闸门通过。**

## 0. 一句话结论

当前 Windows 10 x64、Release CoreCLR、固定 CPU #3 的正式三轮 hotloop（16 源包、4 修复符号、1200 B 载荷）中，C# 当前 AWS-LC 后端 **3.028 GB/s**，同机同脚本 Go 上游 oracle **4.752 GB/s**，**C#/Go = 0.6373×（63.73%）**，digest 一致（`4c5946ad20ec737b`），**未达 G0 的 ≥110%**；历史 Intel IPsec MB 的 114.31% 不能代表当前后端。5×2000 代稳态 `alloc` 全为 **0 字节**；另完成 **300 s（非原定 600 s）** 合成 soak。UDP 批量 pps（仅 Linux x64 harness）与 NativeAOT（缺 MSVC C++ 工具链）本轮未能重跑。

## 1. 环境、版本与提交

| 项目 | 值 |
| --- | --- |
| 采集时间 | 2026-12-25T04:34:44+01:00（03:34:44Z）；运行到 04:52 +01:00 |
| OS | Microsoft Windows 10 企业版，版本 10.0.19045，x64（Build 19045） |
| CPU | `General Purpose Processor`；16 物理核 / 32 逻辑处理器；MaxClockSpeed 3100；共享主机，未做频率/负载隔离 |
| 内存 | TotalVisibleMemorySize 32,562,764 KB（采集时空闲约 11.7 GB） |
| .NET SDK | 11.0.101（`<user-home>/.dotnet/dotnet.exe`） |
| .NET Runtime | Microsoft.NETCore.App 11.0.1；`FrameworkDescription=.NET 11.0.1`；Release；CoreCLR；win-x64 |
| PowerShell / Go | PowerShell 7.6.9；本机 Go CLI 1.27.1；oracle 由脚本经 `GOTOOLCHAIN=auto` 以 **go1.27.3 windows/amd64** 构建 |
| 上游 oracle 源 | `<upstream-checkout>`（只读使用），HEAD `808c8d6b231d4e1fc29f75843717d72ce63227ff`，工作区无改动 |
| 原生库 | `native/win-x64/libtsubasa_awslc.dll`，4,365,975 B，SHA-256 `505434175EEA318CAB06EA934A1E85F483FA908C09656DCF024D1134DE13899C`（构建输出中的副本相同） |
| AEAD 后端 | `AWS-LC EVP AEAD 5.19.0 (AES-NI/PCLMULQDQ/AVX2/AVX-512F)`；加载 `src/TsubasaSharp.Benchmarks/bin/Release/net11.0/libtsubasa_awslc.dll` |
| FEC 路径 / CPU 特性 | `gfni512`；AES、PCLMULQDQ、AVX2、AVX-512F/BW/VL、GFNI、GFNI512 均为 true |
| 基准形态 | .NET 11.0.1 CoreCLR Release（**不是 NativeAOT**）；绑核后 `processorCount=1`、`processAffinity=0x8` |

**提交与二进制来源（并发代理在提交，HEAD 在本轮移动）**：

- 本子代理开始时（04:31）读到 HEAD `5bd04bd8b71a7c7987ddfd2a22623882a95c6b14`；环境采集时（04:34）为 `caf2e57783fd5190df4cfbf77f47d210a340f9be`。
- 04:35:03 由正式脚本 `run-m0-bench.ps1` 构建 `TsubasaSharp.Benchmarks.dll`（SHA-256 `d9b53301eca3a8e103575c15d8efb2ccf9192edd1e330347e04d27a3d8f28d92`）；之后所有 hotloop/components/alloc/soak 都复用同一个二进制。
- 运行期间其他代理继续提交，HEAD 依次到过 `a1e69ede…`（components-1、alloc-1 元数据记录）、`6aa92d56…`（soak 重试）、`29561687ba8929dc46c1a6e5d1917198ec7146ff`（components-2、BCL 对照、最终状态）。每个 JSON 的 `commit` 字段是各自进程启动时的 HEAD（由 `--commit` 传入）；**构建基线是 `caf2e577…`（dirty）**。
- `git log --name-only caf2e577..29561687 -- src/TsubasaSharp.Benchmarks src/TsubasaSharp.Crypto` 为空，两个目录 `git status --short` 为空；`Program.cs`、`TsubasaSharp.Benchmarks.csproj`、`AesGcmAwsLc.cs`、`Aes256GcmKey.cs`、`FecStripeEncoder.cs` 的 SHA-256 在环境采集与最终状态两次记录一致（见 [`environment.log`](aws-lc-refresh-2026-12-25/environment.log)、[`final-state.log`](aws-lc-refresh-2026-12-25/final-state.log)）。因此本轮所有数据对应同一份基准/加密/FEC 源码与同一个二进制。
- 本子代理没有执行任何 git 写操作，没有修改 `src/`、`tests/`、`docs/PLAN.md`、`README.md`、`TsubasaSharp.slnx`、`PROJECT-CARDS.md` 或 `benchmarks/**`；只新建 `docs/dev/evidence/aws-lc-refresh-2026-12-25/` 与本文。

## 2. Hotloop：C# vs Go 上游（正式脚本，3 轮）

命令（04:34:59–04:36:46 +01:00，**exit 0**，构建 0 警告 / 0 错误）：

```powershell
pwsh -NoProfile -File scripts/bench/run-m0-bench.ps1 -OutDir docs/dev/evidence/aws-lc-refresh-2026-12-25/hotloop -GoSourceDir <upstream-checkout> -Cpu 3 -Runs 3 -Sources 16 -Repairs 4 -Payload 1200 -WarmupMs 1500 -MeasureMs 3000 -Samples 5 -CpuNote "fixed logical CPU 3 for comparability with historical M0 runs" -Commit caf2e57783fd5190df4cfbf77f47d210a340f9be
```

| 轮次 | 顺序 | C# 逻辑 GB/s | Go 逻辑 GB/s | C#/Go | C# ns/迭代 | Go ns/迭代 |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 1 | C# → Go | 3.028 | 4.716 | 0.6422× | 6339.8 | 4071.6 |
| 2 | Go → C# | 3.026 | 4.752 | 0.6369× | 6344.6 | 4040.7 |
| 3 | C# → Go | 3.102 | 4.864 | 0.6377× | 6190.2 | 3947.5 |
| **中位数** | — | **3.028** | **4.752** | **0.6373×（63.73%）** | **6339.8** | **4040.7** |

- 参数：每代 16 个源包、4 个修复符号、载荷 1200 B、AAD 16 B、GCM tag 16 B（封包 1216 B）；每轮 warmup 1500 ms、measure 3000 ms、5 个样本、3 轮；两进程每轮交替先后、串行执行，均绑逻辑 CPU #3（affinity `0x8`，允许掩码 `0xFFFFFFFF`）。
- 封包视角中位：C# **3.069 GB/s**，Go **4.815 GB/s**，比值同样 0.6373×。
- 自检：C# 与 Go 每轮 digest 一致，均为 `4c5946ad20ec737b`，输出相同。
- 后端自报：C# `aead=AWS-LC EVP AEAD 5.19.0 (AES-NI/PCLMULQDQ/AVX2/AVX-512F)`，`fecPath=gfni512`，`runtimeKind=coreclr`，GC workstation，tieredCompilation=true；Go `go1.27.3`、`vaesWidth=512`、`GOMAXPROCS=1`。
- 原始： [`hotloop/summary.md`](aws-lc-refresh-2026-12-25/hotloop/summary.md)、[`hotloop/summary.json`](aws-lc-refresh-2026-12-25/hotloop/summary.json)、[`hotloop/runner-console.log`](aws-lc-refresh-2026-12-25/hotloop/runner-console.log)、`hotloop/raw/round-0{1,2,3}-{csharp,go}.json` 与构建/运行日志。

**与历史对比（同机器、同脚本、同参数、同 digest；历史仅作参照，不再是当前后端结果）**：

| 指标 | 历史 2026-12-24（Intel IPsec MB） | 本次 2026-12-25（AWS-LC） | 变化 |
| --- | ---: | ---: | ---: |
| C# 逻辑吞吐中位 | 5.459 GB/s | 3.028 GB/s | −44.5% |
| Go 逻辑吞吐中位 | 4.776 GB/s | 4.752 GB/s | −0.5% |
| C#/Go | 1.1431×（114.31%） | 0.6373×（63.73%） | −44.3% |
| digest | `4c5946ad20ec737b` | `4c5946ad20ec737b` | 一致 |

历史来源 [docs/dev/benchmarks/final/summary.md](../benchmarks/final/summary.md)（commit `4dd9191`，CPU #3，.NET 11.0.1）。Go 基本持平、digest 相同，说明工作负载与测量脚本可复现；C# 侧发生了大幅下降，与切换 AEAD 后端同时发生。**本轮没有做“仅切换加密库”的隔离消融或 profile，因此不能把下降全部归因为单一因素**；能确认的是当前 AWS-LC 后端的正式 hotloop 只有 Go 的 63.73%，未达 110% 门槛。

## 3. 组件拆分与 crypto 直接测量（`--mode components`）

现有 Benchmark 可直接执行 `--mode components`，分别测 `aead-only`（仅 `SealBatch(16)`）、`fec-only`（仅 `AddSource(16)+Seal(4)`，复用预加密帧）与 `combined`（每代 16 次 `SealBatch` + FEC）。未新增或修改 harness；用 [`run-benchmark-pinned.ps1`](aws-lc-refresh-2026-12-25/run-benchmark-pinned.ps1) 启动并绑 CPU #3（`Start-Process` 后设 `ProcessorAffinity=0x8`）。均 exit 0，5 样本中位逻辑吞吐：

| 组件 | AWS-LC components-1（04:37） | AWS-LC components-2（04:46） | BCL 对照（04:47） | 说明 |
| --- | ---: | ---: | ---: | --- |
| `aead-only` | 3.7569 GB/s | 3.7491 GB/s | 2.2534 GB/s | 仅 AES-256-GCM 批处理；BCL 用 `TSUBASA_AEAD_BACKEND=bcl` |
| `fec-only` | 11.1424 GB/s | 11.3034 GB/s | 13.5970 GB/s | 不经过 AEAD；三次离散度约 ±20% |
| `combined` | 2.9128 GB/s | 2.9568 GB/s | 1.9651 GB/s | 每代 16×SealBatch + FEC |

- 每个组件 5 个样本的 ns/迭代范围（每迭代 = 16 包）：components-1 `aead-only` 4937.9–5192.7、`fec-only` 1689.9–1880.0、`combined` 6560.1–6683.0；components-2 `aead-only` 5107.6–5169.4、`fec-only` 1680.3–1882.0、`combined` 6463.2–6576.9。
- 后端自报：两次 AWS-LC 均为 `AWS-LC EVP AEAD 5.19.0 (...)`；BCL 对照 JSON 的 `aead` 为 `AesGcm (.NET built-in)`（FEC 仍 `gfni512`）。
- 解读：同日 AWS-LC 的 `aead-only` 均值 3.753 GB/s，约 **1.666×** BCL 的 2.253 GB/s；`combined` 均值 2.935 GB/s，约 **1.493×** BCL 的 1.965 GB/s。**AWS-LC 比内置 BCL 快，但仍远低于 Go**，问题不在“原生库没加载”。
- `fec-only` 不经过 AEAD，BCL 那次 13.597 GB/s 与 AWS-LC 两次 11.14–11.30 GB/s 的差异应视为共享主机的运行间噪声，不能解释为后端差异；这也提示单次组件值有约 20% 波动，应优先看三轮 hotloop 的稳定比值。
- 原始： [`components-1.json`](aws-lc-refresh-2026-12-25/components-1.json)、[`components-2.json`](aws-lc-refresh-2026-12-25/components-2.json)、[`components-bcl-control.json`](aws-lc-refresh-2026-12-25/components-bcl-control.json) 及同名 `.meta.txt`、`.console.log`、`.stdout.log`、`.stderr.log`。

## 4. 稳态分配（`--mode alloc`，当前 AWS-LC）

04:38:25–04:38:26 +01:00，`--mode alloc --sources 16 --repairs 4 --payload 1200 --allocation-iterations 2000 --samples 5`，绑 CPU #3，**exit 0**：

| 项目 | 值 |
| --- | --- |
| `allocatedBytesPerTrial` | `[0, 0, 0, 0, 0]` 字节（5 trial） |
| 每 trial | 2000 代 × 16 包 = 32,000 包；逻辑载荷 38,400,000 B（38.4 MB） |
| 折算每包 / 每 GB | **0 B/包；0 B/GB** |
| 5 trial 合计 | 160,000 包、192,000,000 B 逻辑载荷，分配 0 B |
| `steadyStateZeroAllocation` | true；digest `e176467320bea843`；`aead=AWS-LC EVP AEAD 5.19.0 (...)`；`processAffinity=0x8` |

**口径限制**：只测当前线程的托管分配（`GC.GetAllocatedBytesForCurrentThread`），模式自带 2000 代预热；不含原生库 `malloc`/OS 内存、其他线程、完整 GC 统计或真实数据面。它只证明**该合成热循环在当前线程没有托管分配**，不能替代 G5 的 10 分钟满载与全模式/数据面零分配验收。原始：[`alloc-1.json`](aws-lc-refresh-2026-12-25/alloc-1.json)、[`alloc-1.meta.txt`](aws-lc-refresh-2026-12-25/alloc-1.meta.txt)、[`alloc-1.console.log`](aws-lc-refresh-2026-12-25/alloc-1.console.log)。

## 5. 短时 soak（300 s 有界运行，非原定 600 s）

04:41:00–04:46:01 +01:00，`--mode soak --soak-seconds 300 --soak-interval-seconds 5`，绑 CPU #3，**exit 0**，耗时 300.2 s。这是有界短时运行：**没有完成原定的 600 s（10 分钟）soak，也没有完成 G5 的 10 分钟满载口径。**

| 项目 | 值 |
| --- | --- |
| `configuredSeconds` / `elapsedSeconds` | 300 / **300.000094 s** |
| `iterations` / 逻辑字节 | **45,818,464 代** / **879,714,508,800 B**（879.71 GB，819.30 GiB；16 包/代） |
| WorkingSet 起/末/最大/峰值 | 27,250,688 → **32,641,024** / 最大 32,641,024 / `PeakWorkingSet64` 32,645,120 B |
| Private 起/末/最大 | 10,145,792 → 13,467,648 / 最大 14,008,320 B |
| 托管堆（`GC.GetTotalMemory(false)`）起/末 | 823,640 → 1,011,704 B |
| GC Gen0/Gen1/Gen2 | **0 / 0 / 0** |
| 快照数 / digest | 61 个（约每 5 s 一个）/ `ee5025247567719c` |
| 后端与亲和性 | `AWS-LC EVP AEAD 5.19.0 (...)`、`gfni512`、`processAffinity=0x8`、`processorCount=1` |

快照轨迹（`workingSetBytes` / `privateBytes` / `managedHeapBytes`，秒）：

| t (s) | WorkingSet | Private | ManagedHeap |
| ---: | ---: | ---: | ---: |
| 0 | 27,250,688 | 10,145,792 | 823,640 |
| 5 | 30,695,424 | 12,574,720 | 840,088 |
| 100 | 31,191,040 | 12,611,584 | 897,080 |
| 200 | 32,546,816 | 13,312,000 | 954,392 |
| 300 | 32,641,024 | 13,467,648 | 1,011,704 |

**解读（不夸大）**：早期（前 5 s）有一次上升，之后缓慢爬升；300 s 末点 WorkingSet 就是最大值，托管堆也从 823,640 B 慢慢涨到 1,011,704 B（+188,064 B，约 627 B/s 平均），GC 全程 0 次。未看到失控增长或崩溃，digest 正常完成，但**不能在 300 s 末点声称已经进入平稳稳态/长期有界**，也没有达到 10 分钟门禁；历史 600 s Intel 路径的 26.8→32.7 MB 形态只能作历史参照。原始：[`soak-300s-retry.json`](aws-lc-refresh-2026-12-25/soak-300s-retry.json)、[`soak-300s-retry.meta.txt`](aws-lc-refresh-2026-12-25/soak-300s-retry.meta.txt)、[`soak-300s-retry.stderr.log`](aws-lc-refresh-2026-12-25/soak-300s-retry.stderr.log)。

> 第一次 `soak-300s` 尝试被外层 run_code 工具调用的 120 s 超时中断（stderr 最后一行 t=115.0 s，未写 JSON）；这是**采集工具超时**，不是基准程序失败。已在 [`soak-300s.meta.txt`](aws-lc-refresh-2026-12-25/soak-300s.meta.txt) 注明；随后重试以 `soak-300s-retry` 完成。

## 6. UDP 批量 pps：本轮未能重跑（仅 Linux x64 harness）

- `dotnet build src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj -c Release` 在 Windows 成功（0 警告 / 0 错误）。
- 直接运行既有 `TsubasaSharp.UdpIoBench.dll --mode roundtrip` **exit 2**，输出：
  `This benchmark relies on Linux x64 libc P/Invoke (sendmmsg/recvmmsg and Linux struct layouts); run the linux-x64 build on a Linux x64 host.`
- 当前机无可用 Linux x64 运行环境：`wsl --status` exit 50、`wsl -l -q` exit 1（返回帮助/未安装发行版）；PATH 无 Docker；`TSUBASA_REMOTE_HOST`、`TSUBASA_SSH_KEY` 均未设置，`~/.ssh/config` 仅有 `weeny` 主机、没有 E1；脚本 `run-m0-udp-io.ps1` 需要这些远端参数。
- 因而**没有新的 UDP pps/CPU 数字**。历史 E1 roundtrip（0.89–1.06×）与 stream（0.91–1.20×）仍是最新记录，且仍未证明批量 pps 明显高于逐包 syscall；本轮没有新的 NIC/GSO/Ring/Windows RIO/netem 数据，不改变该判定。
- 证据：[`platform-limits.log`](aws-lc-refresh-2026-12-25/platform-limits.log)。

## 7. NativeAOT / C++ 链接工具链：本轮未能重跑

尝试与 benchmark 相同的 Release/RID 发布：

```text
dotnet publish src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj -c Release -r win-x64 -p:PublishAot=true -p:SelfContained=true -p:IlcInstructionSet=native -o <temp>
```

**exit 1**。托管编译完成后在原生工具链阶段失败，错误原文：

> `<user-home>\.nuget\packages\microsoft.dotnet.ilcompiler\11.0.1\build\Microsoft.NETCore.Native.Windows.targets(152,5): error : vswhere.exe failed to locate Visual Studio with Microsoft.VisualStudio.Component.VC.Tools.x86.x64. Ensure you have all the required prerequisites documented at https://aka.ms/nativeaot-prerequisites, in particular the Desktop Development with C++ workload in Visual Studio. For ARM64 development also install C++ ARM64 build tools.`

探针：`cl.exe`、`link.exe` 不在 PATH，`Windows Kits/10/bin` 不存在，`vswhere.exe` 存在但没有匹配安装路径。因此**本轮没有 NativeAOT 基准结果**；历史 AOT-vs-CoreCLR 单次数字是 Intel IPsec MB 的，不能当 AWS-LC 成绩。G0 要求服务端 NativeAOT 与客户端选定运行时形态；当前只有 CoreCLR 数据。证据：[`aot-publish-attempt.log`](aws-lc-refresh-2026-12-25/aot-publish-attempt.log)、[`platform-limits.log`](aws-lc-refresh-2026-12-25/platform-limits.log)。

## 8. Product 路径 vs 纯基准的范围区别

- **基准路径**：`CryptoFecWorkload.Iterate()` 调 `_gcm.SealBatch(_batchItems)`（每代 16 个 `AesGcmBatchItem`，明文/输出/AD/nonce 全在计时外预分配并 `GCHandle` 固定，零拷贝），再 16 次 `_fec.AddPrefixedSource(...)`，最后一次 `_fec.Seal(4)`（[`Program.cs:524-527`](../../../src/TsubasaSharp.Benchmarks/Program.cs)）。它直接使用 Crypto 库的 `Aes256GcmKey`/`FecStripeEncoder` 热 API，属于**库级合成基准**。
- **产品数据面**：`Session.SealInto` 每包调用 `keys.Send.Seal(...)` 单包 API（[`Session.cs:179`](../../../src/TsubasaSharp.Protocol/Session.cs)），`OuterFec` 用 `_encoder.AddSource(innerFrame)`（[`OuterFec.cs:92`](../../../src/TsubasaSharp.Protocol/OuterFec.cs)），不是本基准的 `SealBatch` + `AddPrefixedSource` 形状；还包含 CLI/UDP socket、握手/重放窗口、obfs、reorder、自适应 FEC/HARQ、队列、streams 等。
- 因此本页数字只说明**当前库在合成 hotloop 的吞吐、该循环线程的托管分配与 300 s 内存轨迹**。**没有**产品 CLI/TUN 数据面吞吐、CPU 秒/GB、长稳或分配数据；**没有** streams、FakeTcp、上游互操作、丢包/重传或 NativeAOT 产品路径验证。
- G11 padding：该 workload 没有任何 padding 逻辑，PaddingPolicy/Session 仍只是长度规划库且未接数据面；本轮**没有 G11 开销/字节预算证据**。G4 的 CPU s/GB 需要真实场景对上游 A/B；本页的合成比值不能替代。

## 9. 失败、跳过、重试一览

| 项 | 状态 | 说明 / 证据 |
| --- | --- | --- |
| 正式 hotloop 3 轮 | 完成，exit 0 | 3.028 vs 4.752 GB/s，0.6373×；[summary.md](aws-lc-refresh-2026-12-25/hotloop/summary.md) |
| components（AWS-LC 两次 + BCL 对照） | 完成，exit 0 | §3；[components-1.json](aws-lc-refresh-2026-12-25/components-1.json) 等 |
| alloc | 完成，exit 0 | 0 B × 5 trial；[alloc-1.json](aws-lc-refresh-2026-12-25/alloc-1.json) |
| soak 300 s 第一次 `soak-300s` | **中止**，无 JSON | run_code 外层 120 s 超时切断子进程（stderr 最后一行 t=115.0 s，未写 JSON）；[meta](aws-lc-refresh-2026-12-25/soak-300s.meta.txt)、[stderr](aws-lc-refresh-2026-12-25/soak-300s.stderr.log) |
| soak 300 s 重试 `soak-300s-retry` | 完成，exit 0 | §5；[soak-300s-retry.json](aws-lc-refresh-2026-12-25/soak-300s-retry.json) |
| 原定 600 s soak | **未运行** | 只完成 300 s 有界运行，不满足 G5 的 10 分钟口径 |
| UDP 批量 pps | **未重跑** | Windows 下 harness exit 2（Linux-only）；无 WSL/Docker/E1 远端；[platform-limits.log](aws-lc-refresh-2026-12-25/platform-limits.log) |
| NativeAOT benchmark | **未运行** | publish exit 1：vswhere 找不到 VC.Tools.x86.x64；[aot-publish-attempt.log](aws-lc-refresh-2026-12-25/aot-publish-attempt.log) |
| 产品数据面 / 真实 TUN / streams / 丢包矩阵 | **未覆盖** | 本轮只做纯基准；不声称 G0/G4/G5/G11 通过 |

## 10. 复现命令（本轮实际执行）

```powershell
# Hotloop（04:34–04:36 +01:00），exit 0；构建基线 caf2e577…（dirty）
pwsh -NoProfile -File scripts/bench/run-m0-bench.ps1 -OutDir docs/dev/evidence/aws-lc-refresh-2026-12-25/hotloop -GoSourceDir <upstream-checkout> -Cpu 3 -Runs 3 -Sources 16 -Repairs 4 -Payload 1200 -WarmupMs 1500 -MeasureMs 3000 -Samples 5 -CpuNote "fixed logical CPU 3 for comparability with historical M0 runs" -Commit caf2e57783fd5190df4cfbf77f47d210a340f9be

# Components（AWS-LC；发布前由 hotloop 脚本已构建 Release）
pwsh -NoProfile -File docs/dev/evidence/aws-lc-refresh-2026-12-25/run-benchmark-pinned.ps1 -Name components-1 -Mode components -Cpu 3 -Samples 5 -WarmupMs 1500 -MeasureMs 3000 -Commit <HEAD-at-start>
pwsh -NoProfile -File docs/dev/evidence/aws-lc-refresh-2026-12-25/run-benchmark-pinned.ps1 -Name components-2 -Mode components -Cpu 3 -Samples 5 -WarmupMs 1500 -MeasureMs 3000 -Commit <HEAD-at-start>
# 补充 BCL 对照（非门禁）
pwsh -NoProfile -File docs/dev/evidence/aws-lc-refresh-2026-12-25/run-benchmark-pinned.ps1 -Name components-bcl-control -Mode components -Cpu 3 -Samples 5 -WarmupMs 1500 -MeasureMs 3000 -Backend bcl -Commit <HEAD-at-start>

# Alloc
pwsh -NoProfile -File docs/dev/evidence/aws-lc-refresh-2026-12-25/run-benchmark-pinned.ps1 -Name alloc-1 -Mode alloc -Cpu 3 -Samples 5 -AllocationIterations 2000 -Commit <HEAD-at-start>
# Soak（300 s 有界；重试成功；第一次 soak-300s 被工具超时中止）
pwsh -NoProfile -File docs/dev/evidence/aws-lc-refresh-2026-12-25/run-benchmark-pinned.ps1 -Name soak-300s-retry -Mode soak -Cpu 3 -Samples 5 -SoakSeconds 300 -SoakIntervalSeconds 5 -Commit <HEAD-at-start>
```

等价的 Benchmark 直接参数（helper 会附加 `--sources 16 --repairs 4 --payload 1200 --runtime-kind coreclr` 等）：

```text
dotnet src/TsubasaSharp.Benchmarks/bin/Release/net11.0/TsubasaSharp.Benchmarks.dll --mode components --sources 16 --repairs 4 --payload 1200 --warmup-ms 1500 --measure-ms 3000 --samples 5 --json <out.json> --commit <HEAD> --runtime-kind coreclr
dotnet src/TsubasaSharp.Benchmarks/bin/Release/net11.0/TsubasaSharp.Benchmarks.dll --mode alloc --allocation-iterations 2000 --samples 5 --json <out.json> --commit <HEAD> --runtime-kind coreclr
dotnet src/TsubasaSharp.Benchmarks/bin/Release/net11.0/TsubasaSharp.Benchmarks.dll --mode soak --soak-seconds 300 --soak-interval-seconds 5 --json <out.json> --commit <HEAD> --runtime-kind coreclr
dotnet src/TsubasaSharp.UdpIoBench/bin/Release/net11.0/TsubasaSharp.UdpIoBench.dll --mode roundtrip --json <out.json>   # Windows 上 exit 2（Linux-only）；证据 platform-limits.log
```

## 11. 闸门影响（只述本轮新增证据，不宣布通过）

| 闸门 | 本轮新增实测 | 对判定 |
| --- | --- | --- |
| G0 合成热循环 ≥ Go 110% | AWS-LC CoreCLR 3.028 vs Go 4.752 GB/s = **63.73%** | **仍未通过**（本轮明确刷新，低于历史 Intel 114.31%） |
| G0 NativeAOT | 未测；publish 因缺 MSVC C++ 工具链 exit 1 | 缺口仍在 |
| G0 UDP 批量 pps | 未重跑；历史 E1 仍不支持“明显更高” | 仍未通过/未刷新 |
| G4 CPU 秒/GB | 未测；无真实场景/上游 A/B | 仍未通过 |
| G5 分配与内存 | 基准线程 0 B（5×2000 代）；300 s soak（非 10 分钟）；无产品路径/全模式 | **仍未通过**（仅局部合成证据） |
| G11 padding 开销 | 未涉及（workload 无 padding、未接数据面） | 仍未验证 |

## 12. 原始文件索引（均在 `docs/dev/evidence/aws-lc-refresh-2026-12-25/`）

- 环境/来源：[`environment.log`](aws-lc-refresh-2026-12-25/environment.log)、[`final-state.log`](aws-lc-refresh-2026-12-25/final-state.log)、[`platform-limits.log`](aws-lc-refresh-2026-12-25/platform-limits.log)、[`aot-publish-attempt.log`](aws-lc-refresh-2026-12-25/aot-publish-attempt.log)。
- Hotloop：[`hotloop/summary.md`](aws-lc-refresh-2026-12-25/hotloop/summary.md)、[`hotloop/summary.json`](aws-lc-refresh-2026-12-25/hotloop/summary.json)、[`hotloop/runner-console.log`](aws-lc-refresh-2026-12-25/hotloop/runner-console.log)；逐轮原始 JSON/日志在 `hotloop/raw/`；[`hotloop/run-meta.txt`](aws-lc-refresh-2026-12-25/hotloop/run-meta.txt)。
- Components/alloc：[`components-1.*`](aws-lc-refresh-2026-12-25/components-1.json)、[`components-2.*`](aws-lc-refresh-2026-12-25/components-2.json)、[`components-bcl-control.*`](aws-lc-refresh-2026-12-25/components-bcl-control.json)、[`alloc-1.*`](aws-lc-refresh-2026-12-25/alloc-1.json)（同名 `.meta.txt`、`.console.log`、`.stdout.log`、`.stderr.log`）。
- Soak：[`soak-300s-retry.json`](aws-lc-refresh-2026-12-25/soak-300s-retry.json)、[`soak-300s-retry.stderr.log`](aws-lc-refresh-2026-12-25/soak-300s-retry.stderr.log)、[`soak-300s-retry.meta.txt`](aws-lc-refresh-2026-12-25/soak-300s-retry.meta.txt)；中止的第一次尝试 [`soak-300s.meta.txt`](aws-lc-refresh-2026-12-25/soak-300s.meta.txt)、[`soak-300s.stderr.log`](aws-lc-refresh-2026-12-25/soak-300s.stderr.log)。
- 采集脚本：[`collect-environment.ps1`](aws-lc-refresh-2026-12-25/collect-environment.ps1)、[`run-benchmark-pinned.ps1`](aws-lc-refresh-2026-12-25/run-benchmark-pinned.ps1)、[`collect-platform-limits.ps1`](aws-lc-refresh-2026-12-25/collect-platform-limits.ps1)、[`attempt-aot-publish.ps1`](aws-lc-refresh-2026-12-25/attempt-aot-publish.ps1)。

相关已有文档：[PLAN G0/G4/G5/G11 定义](../../PLAN.md)、[2026-12-25 差距审计](plan-gap-audit-zh.md)、[原生 AEAD ADR](../adr/native-aead-matrix.md)、[M0 基准方法](../benchmarks/methodology.md)、[历史 hotloop 汇总](../benchmarks/final/summary.md)。

