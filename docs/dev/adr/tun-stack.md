# ADR：TUN 用户态 TCP 栈候选与 M0 预研结论

| 项 | 内容 |
| --- | --- |
| 状态 | **M0 预研结论：条件采用首选候选；Linux x64 真实 TUN 闸门已通过（E2，4/4，§4.2）；不是生产批准** |
| 日期 | 2026-12-24 |
| 关联 | [PLAN](../../PLAN.md) §5.3、§5.5、§5.7、§6.4、§9；[TUN 栈内存 spike 复现说明](../tun-spike/README.md)；[Linux x64 真实 TUN 实测说明](../tun-real/README.md) |
| 证据 | 内存 spike：`docs/dev/tun-spike/results/`；Linux 真实 TUN：[tun-real 实测说明](../tun-real/README.md) 与 `docs/dev/evidence/tun-real-*`；包与上游源码只读调研：`benchmarks/tmp/tun-stack/nuget/`、`benchmarks/tmp/tun-stack/upstream/`（仍被 `.gitignore` 忽略；关键事实已写入本 ADR） |

## 1. 背景与要求

客户端 TUN 数据面要从 TUN 读出原始 IP 包，在用户态终止 TCP 后把字节流交给 `Stream`。PLAN §5.5 要求优先评估可替换的 C# 用户态 TCP 栈，把 `VpnHood.Net.TcpStack` 作为纯 C# 先例，并要求 M0 形成 ADR；如果候选不满足要求，则退到自研的最小 TCP 终止栈（IPv4/IPv6、状态机、窗口/重传，SACK/时间戳可分期），且不使用 Go、gVisor、lwIP 或 C++ 栈。PLAN D9 还要求不复制候选源码、不接入 VPN/Quic/Tunnel 引擎，DNS、fake-IP、NAT 和规则由本项目自有。本 ADR 遵守这些边界。

本 ADR 需要回答的问题与约束：

- **候选事实**：NuGet 版本、目标框架、许可证、AOT/裁剪/自包含可用性、API 入口（尤其是与 `ITcpTerminator` / `Stream` 的对应关系）和依赖。
- **M0 ADR 清单**：AOT/裁剪、Windows/Linux/Android 真机、峰值内存、稳定性/重传/窗口、许可证、长期维护；缺少的证据必须写明，不能把分析器或内存包 spike 当成真实 TUN 通过。
- **M0 真实闸门（PLAN §5.7）**：至少一个桌面平台完成真实的 TUN → 读 IP 包 → 候选栈 → `Stream` 握手与回显；G0 也包含 TUN → TCP → Stream 回显。内存包注入可让 CI 脱离 root/真实网卡，但不能替代这一闸门。
- **本次不做与权限边界**：本 ADR 的无特权内存 spike 不安装驱动、不做管理员或 UAC 操作、不创建真实 TUN；补充的 Linux x64 真 TUN 证据由专用示例脚本在 E2 上以 `sudo -n` 临时创建并清理测试 TUN（§4.2），不是本机无管理员路径。两者都不实现生产 `ITcpTerminator` 适配层，也不涉及 DNS/NAT/规则实现。
- **本地 Windows 构建机条件（2026-12-24 实测）**：Windows 10 22H2（10.0.19045），x64，非管理员；实际 `dotnet` 为 `%USERPROFILE%\.dotnet\dotnet.exe`，SDK **11.0.101**、运行时 **11.0.1**；`dotnet workload list` 为空；`C:\Windows\System32\wintun.dll` 不存在；`vswhere.exe -all -prerelease` 返回 `[]`，没有 Visual Studio C++ Build Tools；未执行任何驱动安装。

## 2. 候选与事实

### 2.1 候选对比

| 维度 | VpnHood.Net.TcpStack 9.1.908 | 自研最小 TCP 终止栈（必要备选） |
| --- | --- | --- |
| 许可证 | **LGPL-2.1-only**：NuGet nuspec 的 license 元素为 SPDX 表达式，版权方 OmegaHood LLC；上游 LICENSE 为 LGPL v2.1 文本 | 自有代码，无新增第三方包依赖；仓库根 LICENSE 为 AGPL-3.0-only，具体分发策略仍需项目方确认。本 ADR 不作法律结论 |
| 平台/目标框架 | 纯托管，仅 `lib/net11.0`；无 native/runtimes 资产；IPv4 + IPv6。旧版 8.2.853 只有 `lib/net10.0` | 自有 `net11.0` 实现，Windows/Linux/Android 支持由本项目保证；本次未实现、未实测 |
| 维护状态 | 上游仓库 `vpnhood/VpnHood`（默认分支 develop）在 2026-12-23 仍有提交；研发 commit `7048551738939300ccc57583d4b3b01b7668f47c`；NuGet 列表共 28 个版本，9.1.908 于 **2026-12-23T01:30:09Z** 发布，发布频繁，无长期支持承诺 | 由本项目维护；需承担协议正确性、边界条件、长期测试与维护成本，M7/M8 需重估 |
| 体积/依赖 | nupkg **72,698 B**，DLL **74,400 B**；闭包为 4 个 VpnHood 包 + 7 个 Microsoft.Extensions.* 11.0.1（见 §2.2）；依赖 DLL 合计 **875,712 B**（不含 spike 自身）；4 个 VpnHood nupkg 合计 416,590 B；TcpStack 核心源码约 2,953 行（不含 Packets 与测试） | 二进制大小取决于我们裁剪的范围；若不引入依赖，主要成本是开发量和测试资产，而不是下载体积 |
| AOT/裁剪 | AOT/trim 分析器构建 0 警告；`PublishTrimmed` 自包含 win-x64 内存 spike 可运行（52 文件，22,769,858 B，6/6 通过）；Linux x64 真 TUN 示例同样裁剪自包含发布成功（57 文件、约 21 MB，4/4 运行通过）；**NativeAOT 实际发布在本机被 C++ 工具链缺失阻塞，未验证** | 可从一开始按 AOT/裁剪设计，但同样需要工具链和验证；尚无代码与证据 |
| 主要风险 | LGPL-2.1-only 合规待复核；无拥塞控制、无窗口缩放、无乱序重组/SACK、无时间戳、无 TIME_WAIT、简化状态机、不处理 IPv4 分片；最多 64 KiB 接收窗口；仅 net11.0；发布节奏快，维护风险需盯紧 | 自行实现完整度的工期与正确性风险高；需要从零建立重传、窗口、乱序、半关闭、资源上限与测试矩阵 |
| 本次结论 | **条件首选**：Linux x64 真实 TUN 闸门已通过（§4.2）；Windows 真实 TUN、其余平台与生产门槛未完成，仍不是生产批准 | **触发条件满足再启动**（§3.2），当前不启动；当前也不能算已通过 M0 G0 或生产验收 |

> 旧版 `8.2.853`（2026-09-23 发布）只有 `lib/net10.0`，本次没有选用，也没有单独做功能或 AOT 验证；选用 9.1.908 是因为当前 SDK 为 net11.0，9.1.908 为最新稳定版。没有评估其他 C# 包。

### 2.2 VpnHood.Net.TcpStack 9.1.908 的包与依赖事实

- **版本**：NuGet 最新稳定 **9.1.908**（发布 2026-12-23T01:30:09Z）；最后 prerelease 为 9.0.859.16-prerelease；`VpnHood.Net.TcpStack` 9.1.908 nupkg SHA-256 `2f82b0567b1ff03255184cad3abb564ac4100b4954ce35f52251a35519f41319`；8.2.853 SHA-256 `0ba0340fc269f3ba0a06913295feafd4b8090673facdebdc3efef38cfb6927e0`。
- **包内容**：9.1.908 仅 `lib/net11.0/VpnHood.Net.TcpStack.dll`（74,400 B）、同名 XML（62,520 B）、README（4,905 B）；没有 `runtimes/` 或原生二进制。nupkg 72,698 B；8.2.853 nupkg 53,511 B、DLL 69,280 B，只有 `lib/net10.0`。
- **依赖闭包**（`dotnet list ... package --include-transitive`，全部解析到 9.1.908 / 11.0.1）：直接 `VpnHood.Net.TcpStack 9.1.908`；传递 `VpnHood.Net.TcpStack.Abstractions 9.1.908`、`VpnHood.Net.Packets 9.1.908`、`VpnHood.Net.Toolkit 9.1.908`，以及 `Microsoft.Extensions.Configuration`、`.Configuration.Binder`、`.DependencyInjection`、`.Logging`、`.Logging.Configuration`、`.Logging.Console`、`.Options.ConfigurationExtensions` 各 11.0.1。
- **运行时 DLL 体积**：TcpStack 74,400 B + Abstractions 20,128 B + Packets 64,160 B + Toolkit 349,344 B = **508,032 B**；7 个 Microsoft.Extensions.* DLL 共 **367,680 B**；整个依赖闭包共 **875,712 B**（不含 spike 自身）。4 个 VpnHood 包 nupkg：72,698 + 32,898 + 67,679 + 243,315 = **416,590 B**。
- **上游许可证**：NuGet 元数据、nuspec 和下载的 LICENSE 文件相互一致，均为 LGPL-2.1-only；本 ADR 不判断它与项目 AGPL-3.0-only、裁剪/AOT、单文件或静态链接分发之间的合规路径。
- **上游源码只读核对**：仓库 `vpnhood/vpnhood` 重定向到 `vpnhood/VpnHood`，默认分支 `develop`，未归档；2026-12-23 最后 push；2604 stars、285 forks、16 个开放 issue（读取时点）。提交 `7048551738939300ccc57583d4b3b01b7668f47c` 的 `src/libs/Net/` 只读快照在 `benchmarks/tmp/tun-stack/upstream/`，没有复制进产品代码。

### 2.3 API 入口、所有权与线程语义

候选包**没有 `ITcpTerminator` 接口**，也没有同名类型。它提供的是包入口和监听/客户端流接口：

| 接口/类型 | 实际成员（来自 9.1.908 XML 文档与源码） |
| --- | --- |
| `ITcpStack : IDisposable`（命名空间 `VpnHood.Net.TcpStack.Abstractions`） | `Action<IpPacket>? OnPacketSend { get; set; }`；`void ProcessIncoming(IpPacket ipPacket)`；`ITcpListener ListenAny()`；`ITcpListener Listen(IPEndPoint localEndPoint)`；`void DropAllConnections()` |
| `ITcpListener : IDisposable` | `IAsyncEnumerable<ITcpClient> AcceptAllAsync(CancellationToken)`；`ValueTask<ITcpClient> AcceptAsync(CancellationToken)`；`void Stop()` |
| `ITcpClient : IAsyncDisposable, IDisposable` | `IPEndPoint LocalEndPoint { get; }`；`IPEndPoint RemoteEndPoint { get; }`；`Stream Stream { get; }` |
| 具体实现 | `LocalTcpStack : ITcpStack`（sealed），构造函数 `LocalTcpStack(LocalTcpStackOptions? options = null)`；`LocalTcpListener`；`LocalTcpClient`；`LocalTcpStream` 内部是 `AsyncStream`；`LocalTcpStack.Diagnostics` 为 `TcpStackDiagnostics` |

- **包方向**：`ProcessIncoming(IpPacket)` 输入一个 VpnHood `IpPacket`（不是 `ReadOnlySpan<byte>`）；出口通过 `OnPacketSend` 回调，不提供独立的包队列 API。该回调可能从 `ProcessIncoming`、Stream 的读写线程或维护线程进入，**不同调用可能重叠**，适配层必须保证线程安全并处理重入。
- **所有权**：回调拥有传入的 `IpPacket` 并负责 Dispose；没有回调或回调抛异常时，栈会自行 Dispose。`ProcessIncoming` 会复制它保留的数据，调用者仍然拥有并负责 Dispose 输入包；非 TCP 包被忽略，Dispose 后忽略一切，处理失败会记录日志并丢弃而不抛出。
- **Stream 语义**：`LocalTcpClient.Stream` 支持同时读写；对端 FIN 后把剩余数据读完才返回 0，支持半关闭；写完成只表示数据已交给 `OnPacketSend`，不代表对端已经 ACK；有未读数据时 Dispose 会发送 RST。
- **监听入口**：`ListenAny()` 是候选自带的全端口/透明代理式监听入口，`Listen(IPEndPoint)` 指定本地端。`ListenAny` 不等于 DNS/NAT/规则，按 PLAN D9 这些仍应由本项目控制。
- **与项目边界的差距**：PLAN 里的 `ITcpTerminator` 是项目内部抽象；本 ADR 若采用候选，必须由项目实现自己的适配层（把 TUN 的 IP 包转成 `IpPacket`、管理 `OnPacketSend` 的归属/队列/反压、把流和生命周期封装成项目接口）。生产 `ITcpTerminator` 适配层尚未实现；Linux 真 TUN 示例的 `scripts/tun-real-example/TunBridge.cs` 只是 M0 验证 harness（以锁串行化 `OnPacketSend` 的写 TUN 与日志、校验后 Dispose 包），不等同于生产适配层。

### 2.4 AOT/裁剪与选项事实

- **分析器不是产出**：`dotnet build ... -r win-x64 --no-incremental -p:EnableAotAnalyzer=true -p:EnableTrimAnalyzer=true` 在 spike 上得到 0 警告 / 0 错误；`PublishTrimmed` 自包含发布成功且裁剪后仍 6/6 通过。它们说明当前构建路径可用，但不能替代 NativeAOT 实际发布，也不能证明上游所有反射/动态路径都被覆盖。
- **NativeAOT**：本机 `dotnet publish ... -p:PublishAot=true` 退出 1；错误发生在本地工具链探测，不是库的 IL 编译错误：`vswhere.exe failed to locate Visual Studio with Microsoft.VisualStudio.Component.VC.Tools.x86.x64`，要求安装 Desktop Development for C++ workload。完整日志在 `docs/dev/tun-spike/results/aot-publish-failure.txt`。因此 **AOT 可用性未验证**。
- **默认选项**（`LocalTcpStackOptions`）：`ReceiveWindowSize=65535`、`RetransmitBufferSize=64 KiB`、`MaxMss=1460`、`DefaultMss=536`、`MinMss=64`、`IdleTimeout=15 min`、`IdleCheckInterval=1 min`、`ZeroWindowProbeInterval=200 ms`、`RetransmitTimeout=500 ms`、`RetransmitMaxTimeout=4 s`、`DelayedAckTimeout=50 ms`、`MaxConnections=0`（不限）、`EvictionMinIdle=TimeSpan.MaxValue`、`AcceptQueueCapacity=0`（不限）、`AdmissionMemoryLimitMb=null`。
- **Ios preset**：`ReceiveWindowSize=65535`、`RetransmitBufferSize=16 KiB`、`MaxConnections=40`、`EvictionMinIdle=15 s`、`AcceptQueueCapacity=128`、`IdleTimeout=20 s`、`IdleCheckInterval=5 s`、`AdmissionMemoryLimitMb=42.0`；源码注释估算 40 连接约 4.2 MB（仅 pipe 段等，不含 allocator、关闭流和外部内存）。`ForCurrentPlatform()` 只在 iOS/tvOS 选 Ios（排除 Mac Catalyst）；**桌面和 Android 选 Default**，不是自动采用 Ios 限额。

### 2.5 候选源码明确的能力边界（影响要求匹配）

以下均来自 9.1.908 README 的 Limits 与源码核对，不是推测：

- **无拥塞控制**：发送只按 RTO 退避重传，不降低发送速率；未实现 cwnd/拥塞窗口。
- **不协商接收窗口缩放**：`ReceiveWindowSize` 合法范围 1..65535，对端窗口最大 64 KiB；SYN 含 WS 选项时 SYN-ACK 回 shift=0，但保存并应用对端的 `_peerWsShift`。
- **无乱序重组、无 SACK**：`LocalTcpConnection.cs` 在 `seqDiff > 0 || seqDiff == int.MinValue` 时直接丢弃并回 duplicate ACK，只接受按序到达；无 SACK 块。
- **无时间戳**：未发现 TCP 时间戳选项（RFC 7323）支持；本 ADR 不把 RTO 采样精度或 PAWS 算作已有能力。
- **无 TIME_WAIT**：四元组立即释放复用；活动四元组收到 SYN 回 challenge ACK；重传 FIN 得 RST；状态机是简化版，不覆盖 RFC 9293 的所有边角。
- **IPv4 分片不检查、不重组**：`LocalTcpStack.cs` 注释假定内核 TCP 会设 DF 并适配 MTU，只处理 craft packet；若接入路径可能遇到分片，候选不合格或需要前置层。
- **已有能力**：IPv4/IPv6、SYN-ACK 重传与退避、数据/FIN 的重传、收到 3 个重复 ACK 或部分 ACK 时的快速重传恢复、零窗口探测、接收窗口硬限制、延迟 ACK 与维护扫描、最大连接数、可选 LRU 淘汰、Accept 队列限流、RST 校验、半关闭、空闲回收；维护 interval 固定 100 ms，因此 RTO 触发有约 100 ms 粒度（spike 在 300 ms 配置下实测 304–314 ms）。

## 3. 决策与触发条件

### 3.1 决策

1. **将 `VpnHood.Net.TcpStack 9.1.908` 作为 M0 下一阶段的首选候选**，在项目自有 `ITcpTerminator` 适配边界之后使用（适配层尚未实现）。**Linux x64（E2）的真实 TUN → 候选栈 → `Stream` 握手与回显闸门现已通过（§4.2，4/4）**；按 PLAN §5.7 的「至少一个桌面平台」口径，该闸门已关闭。继续推进时不得据此外推到其他平台或生产采用。
2. **本次不启动自研完整 TCP 栈。** Linux x64 真 TUN 回显已通过；但 Windows 真实 TUN、macOS、Android、NativeAOT、真实 TUN 上的乱序/丢包/性能/长稳，以及 DNS/NAT/规则仍属未验证或非本 ADR 范围；不能把已通过的真实 TUN 闸门等同于 M0 G0 全部通过，也不能只凭六项内存测试关闭 M0。
3. **生产采用仍为条件批准待办，未获批准**：已取得的证据是 Linux x64 真 TUN 回显通过；仍至少需要（a）目标平台的真实 TUN 覆盖（Windows 真实 TUN 尚未验证，面向 Windows 时必须补；macOS/Android 未验证）；（b）LGPL-2.1-only 合规路径通过复核；（c）目标发布形态验证（NativeAOT 若发布链要求，当前未验证）以及真实 TUN 上的乱序/丢包/性能/资源与稳定性验收，并接受或补齐 §2.5 的能力缺口。此前不得把候选写成已最终采用。

### 3.2 转自研或暂停采用/重新评估的触发条件

满足以下任一条件即触发架构重评；涉及候选能力缺口或真实 TUN 失败时，按 PLAN §5.5 转入自研最小 TCP 终止栈，并重估 M7/M8 工期：

- **真实 TUN 闸门**：Linux x64 的 E2 4/4 回显通过已满足「至少一个桌面平台」闸门（§4.2）；但若 Windows 真实 TUN、其他目标平台，或真实 TUN 上的乱序/丢包/高 BDP 场景中，因候选栈原因无法完成握手/回显（丢包、崩溃、状态机失败、无法反压等）且无法在适配层合理修复，或流量模式超出其「有序、少丢本机适配器」假设，则触发重评。注意：本机因无管理员权限/无驱动导致的失败只触发补测试环境，不单独判候选失败。
- **协议能力**：M0/M1 需求要求拥塞控制、超过 64 KiB 的接收窗口或窗口缩放、乱序重组/SACK、TCP 时间戳、更完整的半关闭/TIME_WAIT/状态机、IPv4 分片处理，或要求三者（Windows/Linux/Android）在这些语义上表现一致；候选没有计划补齐时，判定不满足并转自研。
- **许可证**：LGPL-2.1-only 与项目的分发方式（包括裁剪、单文件、AOT 或再分发）无法通过合规复核；在复核完成前不发布、不分发；若确定不可接受则转其他实现。
- **AOT/发布**：若目标发布链硬性要求 NativeAOT，而补全工具链后实际发布仍失败，或出现候选 AOT 不支持的动态行为；若 PLAN §5.3 允许桌面 CoreCLR + R2R/PGO，则改走该路线，但不把 AOT 标成已验证。
- **维护与安全**：上游发生停止维护、关键缺陷长期未修复、许可证变更或不再发布安全更新（无可接受升级路径）时，暂停采用并重新评估或转自研。
- **平台/资源**：目标平台没有可用的 .NET 11 运行时或缺少驱动/环境；或者未引用资源上限的 Default 选项（`MaxConnections=0`、`AcceptQueueCapacity=0`、`AdmissionMemoryLimitMb=null`）无法在我们自有配置下满足内存预算，不能只依赖上游默认值。

## 4. M0 实测、闸门通过与阻塞事实

### 4.1 已完成的实测

| 检查 | 结果 | 事实 |
| --- | --- | --- |
| 无特权内存包链路 | **通过 6/6** | 2026-12-24；同一套测试在框架依赖构建和裁剪自包含构建下均通过。代码见 [TUN 栈内存 spike](../tun-spike/README.md)。 |
| IPv4 握手/回显/FIN | 通过 | SYN/SYN-ACK/ACK → 55 B 回显 → FIN/FIN；校验和有效；窗口 65535 B，MSS 1460。 |
| IPv6 握手/回显/FIN | 通过 | 55 B 回显；窗口 65535 B，MSS 1440。 |
| RTO 重传 | 通过 | 配置 RTO=300 ms，不 ACK 数据时实测约 305 ms（多次运行 304–314 ms）出现同序号、同负载重传。 |
| 乱序行为 | 按候选限制确认 | 先发后一段时立即 duplicate ACK、数据不入流；只发前一段后仅确认第一段；重发后一段才由 Stream 读到。证明无乱序重组、无 SACK。 |
| RST/准入 | 通过 | 释放 listener 后 SYN 得 RST（ACK=ISN+1）；`MaxConnections=2` 时第三个 SYN 得 RST。 |
| Trim + 自包含发布 | 通过 | win-x64：`PublishTrimmed=true`，`InvariantGlobalization=true`，52 文件、22,769,858 B，裁剪 exe 运行 6/6；Linux x64 真 TUN 示例同样裁剪自包含发布成功（57 文件、约 21 MB），4/4 运行通过（§4.2）。 |
| AOT/trim 分析器构建 | 通过 | `EnableAotAnalyzer=true`、`EnableTrimAnalyzer=true`，0 警告 / 0 错误。 |
| NativeAOT 发布 | **阻塞/未验证** | 退出 1：缺 `Microsoft.VisualStudio.Component.VC.Tools.x86.x64`，只在本地 Windows 链接工具链阶段失败。 |

### 4.2 Linux x64 真实 TUN 闸门（已通过，E2，4/4）

**证据来源与结果**：独立补充的 [真实 Linux TUN 实测说明](../tun-real/README.md) 与 `docs/dev/evidence/tun-real-*`；本 ADR 复核了四份 harness 日志末尾的 `STATS`/`RESULT: PASS` 和最终清理输出。E2 环境记录为 `<ssh-target>`：Ubuntu 26.04.1 LTS、kernel `7.0.0-1015-oracle` x86_64、.NET 11.0.1 自包含 linux-x64。真实路径：Linux 内核 TCP socket → 本地 `/30` 路由 → `/dev/net/tun` 的 `tsubasa-m0tun` → `VpnHood.Net.TcpStack 9.1.908` → `ITcpListener.AcceptAllAsync` → `ITcpClient.Stream` 回显 → 同一 TUN 写回内核。四份日志均以 `RESULT: PASS (real TUN read/write + TCP handshake + Stream echo observed; interface removed)` 结束，且 `interfaceRemoved=True`、`clientExit=0`。

| 载荷 B | TUN 读 / 写包 | TCP 入 / 出包 | Stream 读 / 回显 B | TUN 校验错（入 / 出） | 客户端 |
| ---: | ---: | ---: | ---: | ---: | --- |
| 8,192 | 23 / 18 | 22 / 18 | 8,192 / 8,192 | 0 / 0 | exit 0，SHA-256 一致 |
| 65,536 | 86 / 78 | 85 / 78 | 65,536 / 65,536 | 0 / 0 | exit 0，SHA-256 一致 |
| 131,072 | 149 / 146 | 148 / 146 | 131,072 / 131,072 | 0 / 0 | exit 0，SHA-256 一致 |
| 524,288 | 547 / 607 | 546 / 607 | 524,288 / 524,288 | 0 / 0 | exit 0，SHA-256 一致 |

- 4 次合计：`accepted=4`、`completed=4`、`streamBytesRead=streamBytesEchoed=729,088`，`inBadChecksums=outBadChecksums=0`，`readErrors=writeErrors=echoErrors=0`；每次均为一次接受/完成、一个真实客户端连接。客户端打印的 `payload_sha256` 与 `ECHO-MATCH sha256` 四次全部一致（完整值见 [tun-real README](../tun-real/README.md)）。
- 权限、隔离与清理：示例位于 `scripts/tun-real-example/`；harness 以 `sudo -n` 运行以取得 `TUNSETIFF` 所需的 `CAP_NET_ADMIN`，只临时新增 `tsubasa-m0tun`、`10.253.0.0/30` 与端口 29123，未改默认路由或 DNS。运行后接口、地址、路由与基线一致，最终清理确认接口/临时目录/进程无残留（`HELPER CLEANUP: PASS`，见 最终清理记录）。因此这是**有 root/CAP_NET_ADMIN 的远端 Linux 真 TUN 测试**，不是本机无管理员测试。
- 发布形态：该示例以 linux-x64 `PublishTrimmed=true` 自包含发布（57 个文件、约 21 MB；构建与发布日志），并完成上述 4 次运行；这不是 NativeAOT 证据。
- **范围限制（不能外推）**：仅 E2 Linux x64、单一本地 IPv4 `/30`、`IFF_TUN|IFF_NO_PI`、MTU 1500、无 `IFF_VNET_HDR`/offload、无丢包/乱序注入、单连接、最大载荷 524,288 B；它关闭的是 PLAN §5.7「至少一个桌面平台」的真实 TUN 握手/回显闸门，**不表示 M0 G0 全部通过，也不是生产采用批准**。真实 TUN 上的 IPv6、乱序、丢包、高 BDP、性能/并发/长稳仍未验证；Windows 真实 TUN、macOS、Android、NativeAOT 仍未验证；DNS/fake-IP/NAT/规则、生产 `ITcpTerminator` 适配层不在本次范围。
- 一次观察：8192 B 运行中，内核在 FIN 前重发了几段已发送数据（同 seq）；候选回 duplicate ACK，Stream 未重复交付，SHA-256 仍一致。该现象未进一步归因，应纳入后续真实 TUN 的乱序/丢包/重传验证（[tun-real README](../tun-real/README.md) §5）。

### 4.3 其余未通过或未执行的闸门（阻塞与未验证事实）

1. **Windows 真实 TUN 路径：未执行（本地阻塞）。** 本地 Windows 构建机用户非管理员且没有 Wintun 驱动；Windows 侧未安装驱动或执行管理员操作，因此没有 Windows 的真实 `TUN → 读 IP 包 → VpnHood.Net.TcpStack → Stream` 回显证据。Linux x64 的结果不能替代 Windows 真机；若目标是 Windows，仍需在获得授权的测试环境验证。
2. **macOS、Android 与真实 TUN IPv6：未构建、未运行或未测试。** 本机没有 macOS/Android 环境，也没有安装任何 dotnet workload；E2 证据只覆盖 Linux x64、IPv4，没有真实 TUN IPv6 证据。
3. **NativeAOT：未产出。** 只有 AOT/trim 分析器 0 警告与 win-x64/Linux x64 的裁剪自包含成功；本机 NativeAOT 发布缺 VS C++ Build Tools，需在具备工具链的机器/CI 重试。
4. **真实 TUN 上的乱序、丢包、性能与稳定性：未验证。** 四次真实 TUN 运行是本地有序链路的单连接 IPv4 回显；无丢包/乱序注入、无并发压力、无吞吐/延迟基准、无长稳、无模糊测试，未跑上游完整测试集。`MemoryProbe` 仍是仅进程内的单次采样，不是真实 TUN 峰值 RSS 或泄漏测试。
5. **维护状态和许可证只完成调研与记录**，没有法务复核结论，也没有长期维护承诺；DNS/fake-IP/NAT/规则、生产 `ITcpTerminator` 适配层也不在本 ADR 的已实现范围内。

### 4.4 内存采样（仅进程内链路）

`MemoryProbe` 在 GC 后记录 managed 堆增量；缓冲量用 `TcpStackDiagnostics.TotalPipeBufferedBytes` 核对。**这不是实际 TUN 的峰值 RSS、不是泄漏测试，也不是生产内存预算**。working set/private 受 GC/OS 回收影响，不能直接相加。

| 场景 | 连接数 | 缓冲的入站字节 | managed 堆增量 | 约每连接 managed 增量 | working set 增量（仅参考） |
| --- | ---: | ---: | ---: | ---: | ---: |
| Default，仅已建立连接（空闲） | 512 | 0 B | 1,191,568 B | 2,327 B | +5,271,552 B |
| Default，每连接 32 KiB 未读（PSH 数据） | 256 | 8,388,608 B | 12,499,960 B | 48,827 B | +14,663,680 B |
| Ios preset，仅已建立连接（空闲） | 40 | 0 B | 97,480 B | 2,437 B | +1,155,072 B |
| Ios preset，每连接 8 KiB 未读（PSH 数据） | 40 | 327,680 B | 603,632 B | 15,090 B | −1,122,304 B（GC/OS 回收噪声） |

原始输出：`docs/dev/tun-spike/results/memory-probe.txt`。`MemoryProbe` 只持有 `LocalTcpClient` 而不读取 Stream，发送端为进程内构造的 IPv4/TCP 包；没有真实 NIC/TUN、真实应用、长稳、并发或突发负载。

## 5. 可复现实验步骤

前置：Windows 10 x64、.NET SDK 11.0.101 与运行时 11.0.1（本机 `dotnet` 不在 Bash PATH，使用 `$env:USERPROFILE\.dotnet\dotnet.exe`），可以访问 NuGet。运行这些内存实验不需要管理员或 TUN 驱动。

```powershell
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
& $dotnet --info
& $dotnet workload list

# 功能检查（内存包注入，不使用 TUN/网卡）
& $dotnet run -c Release --project docs/dev/tun-spike/TunStackSpike.csproj

# 可选内存采样（先完成上面的构建）
& $dotnet run --no-build -c Release --project docs/dev/tun-spike/TunStackSpike.csproj -- --memory

# AOT/trim 分析器（仅静态分析 + 编译）
& $dotnet build docs/dev/tun-spike/TunStackSpike.csproj -c Release -r win-x64 --no-incremental `
  -p:EnableAotAnalyzer=true -p:EnableTrimAnalyzer=true

# 裁剪 + 自包含发布并运行
& $dotnet publish docs/dev/tun-spike/TunStackSpike.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishTrimmed=true -p:InvariantGlobalization=true -o benchmarks/tmp/tun-stack/publish/trimmed
& .\benchmarks\tmp\tun-stack\publish\trimmed\TunStackSpike.exe

# NativeAOT 尝试（本机预期在缺少 VC.Tools 时 exit 1）
& $dotnet publish docs/dev/tun-spike/TunStackSpike.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishAot=true -p:InvariantGlobalization=true -o benchmarks/tmp/tun-stack/publish/aot
```

- 前两条 `run` 预期退出码 0，功能检查末尾为 `Summary: 6/6 passed`。
- 最终证据采集脚本：`benchmarks/tmp/tun-stack/capture-results.ps1`；日志在 `docs/dev/tun-spike/results/`（`build.txt`、`framework-dependent-tests.txt`、`trimmed-tests.txt`、`trimmed-size.txt`、`memory-probe.txt`、`aot-trim-analyzer-build.txt`、`aot-publish-failure.txt`）。
- 源码与包证据（只读调研，已解包/下载到 gitignore 目录）：`benchmarks/tmp/tun-stack/nuget/`、`benchmarks/tmp/tun-stack/upstream/`；NuGet 注册索引在 `benchmarks/tmp/tun-stack/nuget/registration/index.json`。
- 上述命令只复现无特权内存 spike；真实 Linux x64 TUN 的复现需要 E2 的 `sudo -n`/`CAP_NET_ADMIN` 与 `/dev/net/tun`，见 §5.1 及 [tun-real README](../tun-real/README.md)。Windows 真实 TUN 仍需管理员/Wintun 或等效环境，本次未执行。

### 5.1 Linux x64 真实 TUN（E2，实测 4/4）

- 一键复现命令（在仓库根目录执行；按说明仅使用 E2 `<ssh-target>` 和对应 SSH key；远端必须干净）：

```powershell
pwsh -NoProfile -File scripts/tun-real-example/run-on-e2.ps1 -PayloadBytes 65536 -RunLabel 65536
```

- 该脚本发布 linux-x64 裁剪自包含示例、上传、运行真实 TUN 回显、取回日志并执行最终清理；四条载荷（8192 / 65536 / 131072 / 524288 B）与基线/结束快照见 README §6。完整前置条件、手工步骤与清理校验见 [tun-real README](../tun-real/README.md) §4；对应源码在 `scripts/tun-real-example/`，日志在 `docs/dev/evidence/tun-real-*`。不要把这组需要远端 sudo 的步骤说成本机无管理员或 Windows 真实 TUN 的复现。

## 6. 未决风险与后续

| 风险 | 影响 | 后续/缓解 |
| --- | --- | --- |
| **R1 真实 TUN 仅在 Linux x64 通过** | 按「至少一个桌面平台」口径的 M0 真实 TUN 闸门已通过；但 Windows 真实 TUN、macOS/Android 及真实 TUN 上的 IPv6/乱序/丢包/性能未知，不能外推 | 在目标平台补真实 TUN 验证（Windows 需授权管理员 + Wintun；macOS/Android 需各自环境）；补真实 TUN IPv6、FIN/RST、异常包、反压与压力测试；保留 E2 4/4 证据 |
| **R2 LGPL-2.1-only 合规未复核** | 可能阻止分发/发布链；裁剪、单文件、AOT 的义务尤其需确认 | 法务/合规复核；若不可接受按 §3.2 转自研；复核前不发布 |
| **R3 能力缺口**：无拥塞控制、无窗口缩放、无乱序重组/SACK、无时间戳、无 TIME_WAIT、简化状态机、IPv4 分片不处理 | 在丢包/乱序/高时延/大 BDP 或严格 RFC 场景可能不满足要求；不能宣称完整合规栈 | M0 明确验收矩阵；若不满足则按 §3.2 转自研；适配层不能偷偷改候选语义 |
| **R4 64 KiB 接收窗口/吞吐上限** | 高 BDP 或高吞吐客户端可能性能不足；Ios preset 也不是给 Android/桌面用的 | 真实环境跑吞吐/延迟/重传测试；评估是否需要自研窗口缩放；不要把 Ios 的数字套用到 Android |
| **R5 NativeAOT 未验证且依赖 net11.0** | 目标发布链若要求 AOT 或不同 .NET 版本，当前证据不足（8.2.853 只有 net10.0） | 在工具链完整的 Windows/Linux runner 做实际 publish 并运行；验证 AOT 反射/动态行为；PLAN §5.3 允许桌面 CoreCLR+R2R/PGO，但不等于 AOT 通过 |
| **R6 上游维护与发布节奏** | 9.1.908 发布频繁、没有 LTS 承诺；升级可能改变行为 | 固定到确切版本 9.1.908 并记录 SHA-256；设升级评审和回归测试；关注关键 bug/许可证变更 |
| **R7 峰值内存未知、默认无资源上限** | Default 的 `MaxConnections=0`、`AcceptQueueCapacity=0`、`AdmissionMemoryLimitMb=null` 可能导致资源耗尽；单次采样不是峰值 | 由项目配置显式上限与淘汰策略；在真实 TUN 压测中测量峰值 RSS、连接回收、泄漏；不要把内存 spike 当预算 |
| **R8 适配层未实现**：无 `ITcpTerminator`；`OnPacketSend` 可在多线程/重入调用 | 所有权、队列、反压、线程安全、生命周期容易出错 | 实现并单测自有 `ITcpTerminator` 适配层：包转换/Dispose、线程安全队列与反压、Stream 半关闭、错误映射；不要暴露候选 API 到上层 |
| **R9 平台覆盖不足** | Windows 仍只有进程内内存验证（真实 TUN 未测），macOS/Android 未构建/未运行；Linux x64 真 TUN 已通过（E2），IPv6 真 TUN 未测 | 在 CI/真机建立构建与运行矩阵（至少目标平台），记录 .NET 11 可用性、驱动差异与包语义差异；不要把 Linux x64 结果外推到 Windows/macOS/Android |
| **R10 范围蔓延** | `ListenAny` 可能被误当成 NAT/DNS/规则实现；候选只处理 TCP，不处理 IP 分片 | 保持 PLAN D9：DNS/fake-IP/NAT/规则自有；只在受控路径允许全端口监听；验证分片前置处理 |
| **R11 测试面不足** | 内存侧仅 6 项定向测试；真实 TUN 仅 Linux x64 本地有序 IPv4 单连接 4 次回显（最大 524,288 B），未注入丢包或乱序，未做吞吐/并发/长稳/模糊测试，也未跑上游完整测试集；8192 B 运行见过内核重发段，原因未归因 | 增加重传/窗口/零窗口/半关闭/RST/并发/异常包/长稳回归；把内存注入测试接入 CI；在真实 TUN 上增加丢包/乱序/性能/并发与压力测试，并复核已观察到的重复段 |

## 7. 结论摘要

- 事实：**VpnHood.Net.TcpStack 9.1.908 在无特权内存链路中通过 6/6 定向检查，并在 Linux x64（E2，kernel `7.0.0-1015-oracle`）的真实 TUN 上通过 4/4 回显（载荷 8,192–524,288 B、0 个校验和错误、SHA-256 全匹配、清理 PASS，见 [tun-real README](../tun-real/README.md)）；裁剪自包含在 win-x64 内存 spike 与 linux-x64 真 TUN 示例中均运行成功。NativeAOT 仍未实际验证；Windows 真实 TUN、macOS、Android、真实 TUN 上的乱序/丢包/性能等仍未验证。**
- 决策：**Linux x64 的 M0 真实 TUN 闸门现已通过（按 PLAN §5.7「至少一个桌面平台」口径）；M0 下一阶段仍条件采用 VpnHood.Net.TcpStack 9.1.908 为首选候选，当前不启动自研，但保留 §3.2 的转自研/暂停触发条件。**
- 生产采用：**未批准**。已通过的只是 Linux x64 真实 TUN 回显闸门；仍需目标平台真实 TUN 覆盖（Windows 真实 TUN 未验证；macOS/Android 未验证）、LGPL 合规、NativeAOT（若需要）、真实 TUN 乱序/丢包/性能/稳定性与资源测试，以及 DNS/NAT/规则（非本 ADR 范围）。
