# M6 首个客户端核心切片证据（2026-12-25）

> 范围：只证明独立的 `TsubasaSharp.Client.Core` 库和它的单元测试。**不是完整 M6，也不是 G14/G1/G4 等门禁通过证据。** 主任务另行把库接入解决方案、Avalonia 外壳与其他核心；那些集成结果不在本页的独立测试计数中。

## 1. 新增交付文件

本切片在此前不存在的路径下新增，不提交、不推送；没有修改解决方案、既有项目、README、`docs/PLAN.md` 或工作流。

核心库存于 `src/TsubasaSharp.Client.Core/`：

- [TsubasaSharp.Client.Core.csproj](../../../src/TsubasaSharp.Client.Core/TsubasaSharp.Client.Core.csproj)：继承中央 `net11.0` / C# 15 设置，`IsAotCompatible=true`。
- [ClientProfile.cs](../../../src/TsubasaSharp.Client.Core/ClientProfile.cs)：`ClientProfile`、`ObfsPrefix`、严格枚举 JSON 转换器、`ClientProfileValidationException`、`DefaultChinaLossy` 与 `Basic`。
- [ProfileStore.cs](../../../src/TsubasaSharp.Client.Core/ProfileStore.cs)：v1 信封模型、源生成 JSON 上下文、`ProfileStore`、`ProfileStoreException` / `ProfileStoreError`。
- [ClientControlModel.cs](../../../src/TsubasaSharp.Client.Core/ClientControlModel.cs)：连接状态枚举、不可变快照、锁保护转换、错误文本净化。
- [ShellNavigationModel.cs](../../../src/TsubasaSharp.Client.Core/ShellNavigationModel.cs)：`ShellPage` 与当前页模型。

测试与规范：

- [TsubasaSharp.Client.Core.Tests.csproj](../../../tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj) 及 [GlobalUsings.cs](../../../tests/TsubasaSharp.Client.Core.Tests/GlobalUsings.cs)。
- [ClientProfileTests.cs](../../../tests/TsubasaSharp.Client.Core.Tests/ClientProfileTests.cs)、[ProfileStoreTests.cs](../../../tests/TsubasaSharp.Client.Core.Tests/ProfileStoreTests.cs)、[ClientControlAndNavigationTests.cs](../../../tests/TsubasaSharp.Client.Core.Tests/ClientControlAndNavigationTests.cs)。
- [M6 客户端核心首个切片规范](../specs/m6-client-core-slice-zh.md)。

测试仅引用中央包管理已有的 `Microsoft.NET.Test.Sdk`、`xunit`、`xunit.runner.visualstudio`，未增加包或改变中央版本。

## 2. 可复现的构建与测试

环境：Windows 本地工作区 `<repo>`，.NET SDK **11.0.101**，Release、`net11.0` CoreCLR 测试宿主。`dotnet` 不在 `PATH`，以下命令使用用户目录下的 SDK；均在仓库根执行。

### 2.1 Release 构建

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" build tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj -c Release --nologo --verbosity minimal
```

观察到的结果：退出码 0；`TsubasaSharp.Client.Core` 与 `TsubasaSharp.Client.Core.Tests` 均生成成功；**0 个警告、0 个错误**。仓库启用 `TreatWarningsAsErrors=true`，`IsAotCompatible=true` 的构建分析器也没有告警。

### 2.2 Release 测试

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj -c Release --nologo --verbosity minimal
```

最后一次实际运行（写入本证据前）：退出码 0，**总计 119、通过 119、失败 0、跳过 0**，耗时 296 ms。`--no-build --list-tests` 也列出 119 个用例：

| 测试类 | 用例数（xunit 理论用例展开后） |
|---|---:|
| `ClientProfileTests` | 56 |
| `ProfileStoreTests` | 40 |
| `ClientControlModelTests` | 20 |
| `ShellNavigationTests` | 3 |
| **合计** | **119** |

这些是 xunit 用例数，包含 `[Theory]` 的数据行，不是 119 个独立的 `[Fact]` 方法。独立运行该测试项目不依赖把新项目加入 `.slnx`。

## 3. 测试实际覆盖

- **预设与校验**：`DefaultChinaLossy` 的 name 为 `china-lossy-v1`、gen=16、repairs=8、`Harq=false`、`Reorder=false`、`ObfsPrefix.Off`；`Basic` 合法且 repairs=0；FEC、端口、length、名称、host、环境变量名边界与非法值；HARQ 在 repairs=0 时被拒绝；未定义枚举被拒绝。
- **严格持久化**：保存后读取往返；`obfsPrefix` 三种值均写成小写字符串；缺失文件；格式错误 JSON 和尾部垃圾；非对象根、schema/version 错误、重复键、缺失/额外字段、字段类型错误、版本 0/2/-1；无效 profile 值被归为 `InvalidProfile` 并带验证内层异常；超 16 KiB 文档；上述失败不触碰原文件。
- **保存安全**：默认拒绝覆盖已有合法和无效文件；显式 `overwrite:true` 可以替换；无效配置不创建目标也不改动已有无效文件；模拟替换失败后会清理同目录临时文件并抛 `IoFailure`。测试在真实本地文件系统的独立临时目录中运行，不使用内存假文件系统。
- **状态机**：初始 Disconnected、Revision=0；合法事件的 State/Revision/快照推进；从 Error 重试和断开；各类非法事件不改变快照；不同配置不能 MarkConnected 且不会破坏 Connecting；无效配置在状态改变前被拒绝；可选 sessionId 的 trim/空白归一化；错误可重试并清除旧错误；`Fail` 的凭据形态与 profile 环境变量键被净化、空白规范化、最长 512 的截断；两种并发冒烟（32 个并发 `BeginConnect` 恰好一个成功，40 轮 `Fail`/`Disconnect` 竞态后最终为合法 Disconnected 且 Revision 计数一致）。
- **导航**：默认 Dashboard，覆盖五页，同页返回 `false`、切换返回 `true`，未定义枚举抛异常且不改变当前页。

具体断言可在列出的三个测试文件中直接复核。并发测试是带同步门控的调度冒烟，不是穷举/形式化验证；上述净化用例只验证已实现模式，不是对所有秘密形态的保证。

## 4. 预设依据的真实性与边界

本切片没有运行新的网络基准。`DefaultChinaLossy` 的字段来自现有 [v19 公网实测报告](../benchmarks/public-links-v19-zh.md) 中唯一的 goodput 胜出候选（CN–NL `fec8noharq`：`--fec --fec-gen 16 --fec-repairs 8`，未开 HARQ/重排/混淆；三轮中位 goodput 2.7353 vs 2.6239 Mbit/s、104.25%）。同一结果同时记录 RTT p50 218.57 vs 194.65 ms、客户端 CPU 1.22 vs 0.91 s 更差，其他链路并非都达标，G1/G4 均未通过。因此该预设仅是高丢包中国路径的**实测候选**，不是全局最优证明、无损链路方案、自动选择策略或新的性能验收；本切片也不声称能复现吞吐。

## 5. 真实的实现与尚未接通的部分

| 项目 | 状态与证据边界 |
|---|---|
| 纯托管配置模型、严格校验和预设 | **真实实现**；独立 Release 构建与上述单元测试通过 |
| v1 信封、System.Text.Json 源生成上下文、严格读取、typed 异常 | **真实实现**；往返/畸形输入/版本不匹配均有测试；没有 v0 或 v2 迁移 |
| 同目录临时文件 + flush + 单次 `File.Move` 的发布路径 | **真实实现**；默认不覆盖与移动失败清理有测试。没有 fsync 父目录，未做断电/崩溃、网络文件系统或跨卷验证，也不提供多进程写锁 |
| 锁定状态转换、不可变快照、Revision、净化错误 | **真实实现**；合法/非法转换、重试、脱敏及并发冒烟有测试；这不是对任意调用程序正确性的证明 |
| 本地五页导航状态 | **真实实现**；仅页面枚举和 `CurrentPage`，不是 UI |
| Avalonia 页面/绑定、主题/双语/可访问性、移动生命周期 | 独立切片不含 UI；主任务后续把 `ProfileStore`/`DefaultChinaLossy` 接入 Settings 页（显示/首次创建/损坏错误安全），Release 全量 757 passed，但页面交互、截图、双语/可访问性和移动生命周期仍未验收，不能以 119 项单测代替 |
| 真实网络客户端/引擎、握手认证、FEC/HARQ/reorder/obfs 应用、会话、节点/连接/延迟/日志 | **未接通**；没有把 Profile 交给引擎，也没有真实 Connected、吞吐或丢包证据 |
| 环境变量秘密解析/存储、密钥零化 | **未实现**；模型只保存变量名，不读取其值；脱敏是有限的模式匹配，不保证识别任意裸秘密 |
| 系统代理、TUN、DNS、Android `VpnService` | **未包含** |
| 完整 M6、G14 或 G1/G4 | **未通过/未验收**；这只是首个 slice；模型信任调用方 `MarkConnected`，不能单独证明“无假 Connected” |

**结论口径：** 这是一个可独立构建、运行 119 个 Release 单元测试通过的纯托管 Client Core 切片；不是完整 M6，不是端到端客户端，不是任何性能/全平台/门禁验收结论。

**主任务集成附记：** Avalonia Settings 已通过 ProjectReference 使用该库：首次启动保存/显示 `china-lossy-v1`，读取损坏文件显示 typed 错误且不覆盖。主任务全解 Release 构建 0 警告/错误，全量 757 passed（Client.Core 119）；本地启动 4 秒存活且窗口标题 `Tsubasa-Sharp`，实际持久化 JSON 的 `harq=false`。详见 [v20 进展](v20-progress-zh.md)。这仍不构成完整 M6/G14 或性能验收。
