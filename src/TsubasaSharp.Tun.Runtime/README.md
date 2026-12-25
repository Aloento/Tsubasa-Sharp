# TsubasaSharp.Tun.Runtime

独立、可离线测试的 TUN 数据面整合切片。它把已有的规则路由、DNS 拦截/解析、TCP 终结器、UDP NAT、TCP socket 连接器和经认证的 Relay TCP 流/UDP 数据报组合成一个可启动、可停止、可观察的 `TunDataPlane`，并提供三个具体传输适配器：

- 受保护直连 TCP socket（`ProtectedDirectTcpConnector`）与按规则分流、转发域名/字面 IP 的 `TunTcpFlowHandler`；
- 受保护直连 UDP socket（`DirectUdpDatagramTransport : IDatagramTransport`）；
- 经认证 relay 会话的代理 UDP（`RelayProxyUdpTransport : IDatagramTransport`），把 NAT 的每个本地端口标识映射为一个关联的 `RelayUdpFlow`。

本切片**不**配置操作系统 TUN 路由/DNS。代理 UDP 的 wire 扩展（`RelayDatagramProtocol`，capability `0x100`，outer frame `0x10`）由 `TsubasaSharp.Protocol` 与 `TsubasaSharp.Client.Relay` 实现，本切片只负责适配和接线。它是可独立验证的积木，不代表 G12/G14 已通过。

目标框架 `net11.0`；实现项目已启用 `IsAotCompatible`、`IsTrimmable`、`EnableAotAnalyzer`、`EnableTrimAnalyzer`，构建零警告。命名空间为 `TsubasaSharp.Tun.Runtime`。

## 公共 API

| 类型 | 作用 |
| --- | --- |
| `TunDataPlaneOptions` | 组合输入（init-only）。所有依赖由调用者提供或从已提供依赖派生，不内置 DNS 地址、relay 主机或密钥。 |
| `TunDataPlane` | 组合并运行 `TunPipeline` + `VpnHoodTcpTerminator` + `TunTcpFlowHandler` + 连接器/传输。持有设备、UDP 传输和 TCP 连接器的所有权。 |
| `TunDataPlaneSnapshot` | 线程安全的点时间快照：`Pipeline`、`TcpTerminator`、`TcpFlow`、`DirectUdp` 以及 `Started/Completed/Disposed/CleanupFailures/RunFailures`。 |
| `TunTcpFlowHandler` | `ITcpConnectionHandler` 实现，按 `IFlowRouter` 决策执行 DIRECT / PROXY / REJECT。 |
| `TunTcpFlowCounters` / `TunTcpFlowSnapshot` | 固定字段、`Interlocked` 计数：Attempts / Connected / Failed / Unavailable / ProtectedRejected / PolicyRejected / RouterFailed / DomainLookupFailed 等。 |
| `TunFlowRejectedException` / `TunFlowRejectReason` | 策略拒绝或连接器不可用时抛出；消息只含固定原因文本，不含目标、域名或载荷。 |
| `ISocketProtector` / `DelegateSocketProtector` | 直连 socket 保护钩子。每个新建的直连 TCP/UDP socket 在 bind/connect 之前调用一次；抛出即中止连接/会话创建。 |
| `IDirectTcpConnector` / `ProtectedDirectTcpConnector` | 直连 TCP 流连接器。默认实现创建 `Socket(Stream, Tcp)`，设置 `NoDelay`，先调用保护器，再异步连接。 |
| `IProxyTcpConnector` / `RelayProxyTcpConnector` / `RelayStreamClientSession` | 代理 TCP 流连接器 seam 与 `RelayStreamClient` 包装；懒创建并复用一个 relay 会话。 |
| `DirectUdpDatagramTransport` / `DirectUdpTransportOptions` / `DirectUdpTransportSnapshot` | 直连 UDP socket 的 `IDatagramTransport` 实现及 bounded 计数，按 NAT `localPort` 维护会话。 |
| `RelayProxyUdpTransport` / `RelayProxyUdpTransportOptions` / `RelayProxyUdpTransportSnapshot` | 代理 UDP 的 `IDatagramTransport` 实现：每个 NAT `localPort` 懒打开并复用一个到其 remote 的 `RelayUdpFlow`，所有 flow 共享一个 relay 会话；单一有界回包队列；无直连回退；计数器快照。 |

### `TunDataPlaneOptions` 主要输入与派生规则

- **设备**：`Device` 优先；否则用 `DeviceOptions`（或默认 `TunDeviceOptions`）调用 `TunDeviceFactory.Create`。
- **路由**：`Router` 优先；否则必须有 `RuleEngine`，构造 `RuleFlowRouter`。若给出 `RoutingStateProvider` 则使用动态快照构造，否则使用 `RoutingMode` / `RuntimeState`。缺少 `Router` 与 `RuleEngine` 时构造抛出 `ArgumentException`。
- **DNS / fake-IP**：`DnsInterceptor` 为空且提供 `DnsResolver` 时创建 `ResolverDnsInterceptor`。`FakeIpLookup` 为空时从 `DnsResolver`（或 `DnsInterceptor as ResolverDnsInterceptor` 的 `Resolver`）创建 `FakeIpDomainLookup`，保证 DNS 分配与 TCP 反查共享同一个分配器。
- **直连 TCP**：`DirectTcpConnector` 优先；否则 `EnableDirectTcp`（默认 true）时用 `SocketProtector` 创建 `ProtectedDirectTcpConnector`；设为 false 则 DIRECT 决策 fail-closed。
- **代理 TCP**：`ProxyTcpConnector` 与 `RelayClientFactory` 互斥（同时给出在构造时抛 `ArgumentException`）。给出工厂时创建 `RelayProxyTcpConnector`，其懒调用 `RelayStreamClient.ConnectAsync` 并用 `RelayStreamClientSession` 包装；两者都未给出时 PROXY 决策 fail-closed（`ProxyUnavailable`）。
- **UDP**：`DirectUdpTransport` 优先；否则 `EnableDirectUdpTransport`（默认 true）时用 `DirectUdpOptions` 和 `SocketProtector` 创建 `DirectUdpDatagramTransport`。`ProxyUdpTransport` 原样传给 `TunPipeline`；为空时代理 UDP 直接 fail-closed。要启用经 relay 的代理 UDP，传入 `RelayProxyUdpTransport.FromRelayClient(ct => RelayStreamClient.ConnectAsync(...))`（工厂首个发送时才调用，传输拥有并释放该客户端）；或复用已有会话：`new RelayProxyUdpTransport(client, ownsClient: false)`，由持有该客户端的对象负责释放。
- **共享 relay 会话**：TCP 与 UDP 可以共用同一个已认证 `RelayStreamClient`，但两条路径都不会隐式重连。`TunDataPlane` 先通过 `UdpNat.DisposeAsync` 释放代理 UDP 传输，再释放代理 TCP 连接器；共享客户端的释放必须晚于适配器（例如用 `new RelayProxyTcpConnector(new RelayStreamClientSession(shared))` 持有它并传 `ownsClient: false` 给 UDP 适配器）。
- **其他**：`PipelineOptions`、`TcpTerminatorOptions`、`Clock` 原样转发；`DnsInterceptor` 显式注入时覆盖由 `DnsResolver` 派生的拦截器。

### `TunDataPlane` 成员

- `Pipeline`（`TunPipeline`）、`TcpHandler`、`Router`、`DnsInterceptor`（可空）。
- `StartAsync(CancellationToken = default)`：后台启动收包循环，启动后立即返回已完成的 `Task`；运行期间重复调用是 no-op。
- `RunAsync(CancellationToken = default)`：幂等启动同一循环并返回等待循环结束及清理完成的 `ValueTask`。数据面是 one-shot：循环完成后再启动抛 `InvalidOperationException`，释放后抛 `ObjectDisposedException`。首次启动的取消令牌控制整个循环。
- `Completion`：运行任务；未启动时为 `Task.CompletedTask`。
- `GetSnapshot()`：汇总各层线程安全快照与生命周期标志。
- `DisposeAsync()`：幂等、不抛清理异常（计入 `CleanupFailures`）；可从任意状态调用。
- `IsDisposed`。

接线由 `TunDataPlane` 构造器完成：`pipeline.TcpTerminator = terminator`、`terminator.AttachSink(pipeline)`，`VpnHoodTcpTerminator` 以 `TunTcpFlowHandler` 为 handler。

## 接线示例

```csharp
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun.Runtime;

RuleCompileResult compiled = RuleEngine.Compile(rules);
if (!compiled.Success || compiled.Engine is null)
    throw new InvalidOperationException("Invalid rules: " + string.Join("; ", compiled.Diagnostics));

var resolver = new DnsResolver(new DnsResolverOptions
{
    FakeIpEnabled = true,
    DefaultPolicyAction = DnsPolicyAction.Proxy,
    DirectTransports = directDnsTransports,  // 由调用者配置的 UdpDnsTransport / DoH / DoT；不内置地址
    // ProxyTransports = proxyDnsTransports,
});

await using var plane = new TunDataPlane(new TunDataPlaneOptions
{
    RuleEngine = compiled.Engine,
    DnsResolver = resolver,
    SocketProtector = platformProtector,      // 平台 socket 保护；见“限制”
    RelayClientFactory = ct => RelayStreamClient.ConnectAsync(
        relayEndPoint, psk,
        options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10) },
        ct: ct),
    // 可选：让 PROXY UDP 走经认证的 relay（独立的懒创建会话，由数据面释放）：
    ProxyUdpTransport = RelayProxyUdpTransport.FromRelayClient(ct => RelayStreamClient.ConnectAsync(
        relayEndPoint, psk,
        options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10) },
        ct: ct)),
    // 若要与 TCP 共用同一个已认证会话：先创建 shared，再传
    //   ProxyTcpConnector = new RelayProxyTcpConnector(new RelayStreamClientSession(shared)),
    //   ProxyUdpTransport = new RelayProxyUdpTransport(shared, ownsClient: false)。
    // 可选覆盖：Device / DeviceOptions / Router / RoutingMode / RuntimeState / RoutingStateProvider /
    // DnsInterceptor / FakeIpLookup / PipelineOptions / TcpTerminatorOptions /
    // DirectTcpConnector / ProxyTcpConnector / DirectUdpTransport / ProxyUdpTransport /
    // DirectUdpOptions / EnableDirectTcp / EnableDirectUdpTransport / Clock
});

await plane.StartAsync(runToken);
TunDataPlaneSnapshot snapshot = plane.GetSnapshot();
// ... 传入真实 TUN 设备或测试用 FakeTunDevice ...
await plane.DisposeAsync();
```

`relayEndPoint`、`psk`、DNS 服务器端点及规则文本全部由调用者提供，示例中的 `platformProtector`、`directDnsTransports` 也是调用者的对象。

## 数据路径与安全不变量

1. `TunPipeline` 校验/丢弃非法包，并在路由、DNS 拦截和 TCP 分发**之前**丢弃 `ProtectedDestination` 包。其分类范围见“限制”。
2. 端口 53 的 UDP 在 `InterceptDns` 开启时交给 `IDnsInterceptor`（`ResolverDnsInterceptor` → `DnsResolver`）；DNS 策略（Direct / Proxy / Block、fake-IP、fake-IP 上游分配器）由解析器自身负责，DNS 策略层不跨 tier 回退。
3. 其他 UDP 由 `UdpNat` 按 `IFlowRouter` 的 `FlowDecision.Action` 选择 `direct` 或 `proxy` 的 `IDatagramTransport`。缺失所选传输时计数 `NoTransport` 并丢弃，绝不回退到另一传输。将直连 UDP 绑定到指定远端、回包经有界队列送回 NAT。
4. TCP 握手由 `VpnHoodTcpTerminator` 终结；握手完成后调用 `TunTcpFlowHandler`：
   - **REJECT**：`PolicyRejected` 计数，抛 `TunFlowRejectedException(RuleReject)`；终结器只关闭该流并计数 `HandlerExceptions`。
   - **DIRECT**：仅调用 `IDirectTcpConnector`；仅当 `ProtectedDestination.IsProtected(destination)` 为 false 时连接。不调用代理连接器，不自动解析域名。
   - **PROXY**：仅调用 `IProxyTcpConnector`。host 使用 `FakeIpDomainLookup` 恢复出的原始域名；没有映射时使用目标的字面 IP 文本。`RelayStreamClient.OpenTcpAsync` 把 host 原样发给 relay，不在本地做 DNS。连接器缺失/抛错只计数并失败，**不会**尝试直连。
5. 路由异常被计数为 `RouterFailed` 并 fail-closed。内置 `RuleFlowRouter` 对未匹配/不可用/评估失败默认返回 PROXY（不会默认 DIRECT）；只有显式规则（或显式全局 Direct 模式/自定义 `IFlowRouter`）才产生 DIRECT。
6. 任何一条连接的失败只影响该流；终结器/管道循环继续运行。`TunDataPlane` 没有日志输出，计数只包含固定字段；抛出的消息不含目标、域名、IP 或载荷。
7. 代理 TCP 默认只有一个懒创建的经认证 relay 会话，由 `RelayProxyTcpConnector` 串行创建并复用于多个流；会话失效后新的 PROXY 流立即 fail-closed（`InvalidOperationException`），不会直连，也不会隐式重连。relay 工厂/握手失败会把异常传回 handler，计入 `ProxyFailed`。
8. **代理 UDP**：`TunDataPlaneOptions.ProxyUdpTransport` 传入 `RelayProxyUdpTransport` 后，`UdpNat` 的 PROXY 决策经该适配器走 `RelayStreamClient.OpenUdpAsync` → relay 的显式目标关联（capability `0x100`）。适配器按 NAT `localPort` 懒绑定到 `remote`：首次 `SendAsync` 才打开 flow（必要时先懒创建 relay 会话，受 `OpenTimeout` 限制），之后的发送复用；远端正常/空闲/错误关闭或 pump 结束时移除绑定，后续发送会重新打开一个新 flow。同一 `localPort` 再次发往不同 `remote` 时直接拒绝（`InvalidOperationException`），不会静默改绑；并发 flow 数受 `MaxFlows` 限制（默认 256）；大于 65,000 字节的负载在打开 flow 前就拒绝。回包进入单一有界队列，`MaxPendingDatagrams` 默认 1024，满时丢弃新回包并计 `ReceiveDropped`；relay 以错误关闭 flow 或会话故障时，pump 会尽力向队列投递一条该绑定的 `DatagramStatus.Unreachable`（队列满同样丢弃计数）；`ReceiveAsync` 在释放后返回 `null`。适配器不创建直连 socket、不解析目标、不回退 DIRECT。
9. 代理 UDP 的 relay flow 是关联请求/回复 socket，不是本地监听或通用 NAT：目标 host 原样交给 relay 解析和校验，relay 可以拒绝 loopback/链路本地等受保护目标；相同 flow 只接收该 relay 关联目标的回包。`ProxyUdpTransport` 为空时 PROXY UDP 流得到 `NoTransport`（pipeline 丢弃并计数），直连 UDP 传输不会被触碰。
10. **UDP NAT 与适配器生命周期的已知间隙**：`UdpNat` 的空闲/容量淘汰只会移除 NAT 会话，不会通知 `IDatagramTransport`；如果 NAT 之后把同一 `localPort` 分配给不同 `remote`，适配器在旧 flow 关闭前会以绑定冲突拒绝该发送。只有 relay 关闭旧 flow（pump 观察到 close）或适配器释放后，该 `localPort` 才能重新绑定。

### 默认 socket 保护的限制

`ISocketProtector` 默认仍是 `null`，库本身不选择平台实现。生产 `tun` 入口由 `TsubasaSharp.TunnelHost` 根据 OS 注入：Linux 使用 `LinuxInterfaceSocketProtector`（`SO_BINDTODEVICE` 固定到捕获的物理网卡，通常需要 root/CAP_NET_RAW）；Windows 使用 `WindowsUpstreamSocketProtector`（`IP_UNICAST_IF` / `IPV6_UNICAST_IF` 固定到捕获的上游网卡并绑定捕获的本地地址）。保护失败使流拒绝/关闭，不回退直连。Android `VpnService.protect` 仍未接生产引擎工厂；Linux 特权 netns 实测见 [实机 TUN 证据](../../docs/dev/evidence/live-tun-relay-2026-12-25-zh.md)，Windows Wintun 未实跑。

## 生命周期与所有权

- 状态：构造 →（`StartAsync` / `RunAsync`）→ 运行 → 完成 → `DisposeAsync`。运行中重复 `StartAsync`/`RunAsync` 是幂等的；完成后启动抛 `InvalidOperationException`。
- 停止顺序（`ShutdownCoreAsync`）：取消运行 CTS → `VpnHoodTcpTerminator.DisposeAsync()` → `TunPipeline.DisposeAsync()`（先 NAT 释放 direct/proxy UDP 传输，再释放设备）→ 代理连接器 → 直连连接器（同一引用只释放一次）→ 释放 CTS。连接器可注入、但由数据面在最后释放。
- 先从外部调用 `DisposeAsync` 会取消并等待运行循环退出，再执行上述顺序；从未启动时直接执行关闭。
- `RunCoreAsync` 对取消和循环异常不向上抛出；`Completion` 总是成功完成。设备读错误使循环退出并计入 `Pipeline.DeviceReadErrors`。清理失败（如设备释放抛错）计入 `CleanupFailures`，其余资源仍继续释放。
- 数据面拥有并释放：设备、直连/代理 UDP 传输（经 NAT）、构造时创建或注入的 TCP 连接器（含 relay 会话）。`RuleEngine`、`DnsResolver`、`IDnsInterceptor`、`IFakeIpDomainLookup`、`IFlowRouter`（若由调用者提供）不在此类型释放范围内。
- 若设备忽略取消令牌，`DisposeAsync` 可能等待其挂起读操作完成。
- 计数器全部使用 `Interlocked`/volatile 固定字段；UDP 回包队列大小受 `MaxPendingDatagrams` 限制，满时丢弃并计 `ReceiveDropped`；UDP 会话数受 `MaxSessions` 限制，超限计 `SessionsRejected` 并失败。
- `DirectUdpDatagramTransport` 在发送错误时关闭对应会话；不实现空闲淘汰，也不与 NAT 的空闲过期联动（NAT 过期不会通知传输层）。
- `RelayProxyUdpTransport` 由数据面经 `UdpNat` 持有并释放：释放时关闭全部 flow（尽力发 CLOSE）、取消 pump，未完成及后续 `ReceiveAsync` 返回 `null`；由 `FromRelayClient` 创建时还释放其懒创建的 `RelayStreamClient`，`ownsClient: false` 时不释放（调用者负责在适配器释放后释放）。释放幂等，并与打开中的 flow 竞争而不会泄漏。`localPort` 只是 NAT 标识，适配器不绑定任何本地 UDP 端口。

## 测试

测试项目：`tests/TsubasaSharp.Tun.Runtime.Tests`（xUnit，`net11.0`，同样启用 AOT/trim 分析器）。全部测试使用内存设备/传输或本机 loopback/本机非环回 IPv4 接口上的临时端口（port 0），不访问公网、不绑定固定端口、不要求管理员或 OS TUN。

```powershell
dotnet test tests/TsubasaSharp.Tun.Runtime.Tests/TsubasaSharp.Tun.Runtime.Tests.csproj -nologo -v:minimal
```

当前结果（本机）：**60 个测试全部通过**（0 失败，0 跳过），构建 0 警告 / 0 错误。

覆盖范围：

- `TunDataPlaneDirectTcpTests`：真实 loopback TCP echo 经 `FakeTunDevice → TunPipeline → VpnHoodTcpTerminator → 重定向直连 connector → ProtectedDirectTcpConnector → socket` 的完整双向数据往返（显式 DIRECT 规则、保护器调用）；DIRECT 连接失败只关闭该流并计数、数据面继续服务后续握手；默认 `RuleFlowRouter` / `ResolverDnsInterceptor` / `VpnHoodTcpTerminator` 接线；选项校验。
- `TunTcpFlowHandlerTests`：REJECT 计数且不触碰连接器；PROXY 无连接器或连接器抛错时不回退直连；fake-IP 还原域名字面转发；显式 DIRECT 到受保护目的地被拒；DIRECT 无连接器 fail-closed；路由异常 fail-closed；fake-IP 反查异常被计数且代理使用字面 IP；已取消令牌不咨询路由/连接器。
- `TunDataPlaneDnsTests`：通过真实 loopback UDP 假 DNS 服务器验证端口 53 拦截、向 `DnsResolver` → `UdpDnsTransport` 转发并原路返回；fake-IP（无任何上游 DNS 传输）由分配器应答，随后以 fake-IP 为目标建立 TCP 流，用还原的原始域名调用 PROXY 连接器且未触碰 DIRECT。
- `TunDataPlaneUdpTests`：`DirectUdpDatagramTransport` 对真实 loopback UDP echo 的发送/接收、按 `localPort` 路由、会话上限/远端绑定冲突/保护器失败计数与释放后关闭；pipeline 直连 UDP 经 `FakeDatagramTransport` 的转发与回包回到 NAT；PROXY UDP 在无 proxy 传输时 `NoTransport` 且不向直连传输发送；直连 UDP 发送失败被计数且数据面在传输恢复后继续处理。
- `TunDataPlaneRelayTests`：真实 `RelayStreamClient.ConnectAsync` 握手（与测试内 `LoopbackRelay` 的 `HandshakeResponder`、`StreamMux`、`MuxStream`），fake-IP → 还原域名 → PROXY → relay 记录到原始 `.invalid` 主机名 → 经 `MuxStream` 的 echo 数据往返，证明没有本地解析或直连回退；静默 relay 握手超时时 `ProxyFailed` + `HandlerExceptions` 计数、仅关闭该流、不调用直连连接器、数据面继续运行。
- `TunDataPlaneLifecycleTests`：`StartAsync` 幂等、取消停止、`RunAsync` 等待、完成后/释放后启动抛错；未启动直接 `DisposeAsync`；运行中 `DisposeAsync`；清理异常只计数且后续资源（连接器）仍被释放；连接器在设备和管道之后释放；设备读失败完成但不崩溃且计 `DeviceReadErrors`；`ProtectedDirectTcpConnector` 在真实 loopback echo 上的保护器调用、连接顺序与数据往返，以及保护器抛错时不连接。
- `RelayProxyUdpTransportTests`：通过真实 loopback UDP echo、真实 `RelayStreamClient` 握手/会话与 `RelayDatagramServerSession`（测试内 `UdpTestRelay`）验证适配器：按 `localPort` 复用一个 flow 并在释放时回收；多目标隔离与有界队列满时丢弃计数；超长负载/非法端口/不同 remote 绑定冲突/flow 上限；打开超时与 OPEN_ERROR 后移除绑定且重试成功；`FromRelayClient` 懒调用工厂一次并拥有客户端，`ownsClient: false` 时不释放；打开中释放取消等待；远端关闭后下次发送重新打开；`TunDataPlane` 端到端：真实本机非环回 IPv4 接口上的 UDP echo 经 `TunPipeline`（PROXY 规则）→ `UdpNat` → `RelayProxyUdpTransport` → relay → echo 的请求/回包往返，校验回包源地址/端口、NAT 计数、flow 释放及零清理失败。该端到端用例依赖本机存在非环回 IPv4 接口；若测试机没有这样的接口，它会直接返回（本机实际执行并通过）。

完整的 fake 设备/路由/连接器、loopback echo/DNS 服务器和复制到本测试程序集的内部 `LoopbackRelay` 测试支撑位于 `tests/TsubasaSharp.Tun.Runtime.Tests/Support/` 与 `TestSupport.cs`。

## 未验证项与限制

- **库本身不包含真实 TUN 系统配置**：网卡/路由/DNS/journal 由 `TsubasaSharp.TunnelHost` 与 CLI `tun` 负责；`TunDeviceFactory` 只创建搬包设备。Linux `/dev/net/tun` 特权 netns 实测见证据文档（单次短时、非抓包验收）；Windows Wintun/macOS/Android 真机未实跑，未做长期泄漏或崩溃恢复验收。
- **代理 UDP 的范围**：relay flow 是关联请求/回复 socket，不是通用 NAT 或监听：每个 flow 固定一个由 relay 解析并校验的 host/port，relay 可以拒绝 loopback/链路本地等目标；没有按包改变目标、端口预测、广播/组播或本地服务监听。数据报不重传、不保序、不去重；每 flow 接收队列（`RelayUdpOptions.MaxQueuedDatagrams`，默认 64）与适配器共享队列（默认 1024）满时丢弃并计数。
- **代理 UDP 与 NAT 生命周期的间隙**：`UdpNat` 的空闲/容量淘汰不通知传输层；同一 `localPort` 在旧 flow 尚未被 relay 关闭或适配器释放前被 NAT 重新分配给不同 `remote` 时，适配器的发送会因绑定冲突失败，直到旧绑定移除。没有按 `localPort` 主动释放 flow 的接口。
- **代理 UDP 的验证范围**：库级测试使用 `FakeTunDevice`；Linux 特权 netns 的一次实测已验证经真实 TUN/relay UDP flow 的 echo（见证据文档）。Windows/macOS/Android 与真实公网 relay 未验证，仍为 best effort、无 NAT 淘汰联动。
- **平台 socket 保护**：库提供 `LinuxInterfaceSocketProtector` 与 `WindowsUpstreamSocketProtector`，生产 `TunnelHost` 在 Linux/Windows 注入；Linux 实机已跑通直连 socket，Windows Wintun 与 Android 未实跑，Android 尚无生产保护接线。默认 `null` 仅供调用者自行注入或测试。
- **受保护目的地分类边界**：`ProtectedDestination` 仅覆盖未指定、环回、链路本地、组播、广播地址（以及它们的 IPv4-mapped IPv6 形式）。RFC1918 私有地址（如 `192.168.x.x`、`10.x.x.x`）不属于该分类；显式 DIRECT 规则仍可访问它们，是否拦截局域网目的地需由规则明确表达。
- **本地/受保护 DNS 地址**：现有 `TunPipeline` 在 DNS 拦截之前丢弃受保护目的地，因此发往环回/链路本地等地址的端口 53 查询不会到达 `IDnsInterceptor`；测试通过向未受保护的 TEST-NET 目的地发 DNS 查询并在拦截后由 loopback UDP 假服务器应答来验证转发路径。未验证真实系统的 DNS 服务地址（如本地 stub resolver）配置。
- **直连 UDP 会话生命周期**：`DirectUdpDatagramTransport` 不做空闲超时回收，也不与 `UdpNat` 的空闲淘汰同步；UDP 会话仅在发送错误或 `DisposeAsync` 时关闭，数量上限为 `MaxSessions`（满后新会话失败计数）。
- **relay 会话恢复**：`RelayProxyTcpConnector` 与 `RelayProxyUdpTransport`（通过 `FromRelayClient` 或注入的客户端）都不自动重连；会话失效后新的 PROXY TCP/UDP 流立即 fail-closed，需要重建数据面/适配器以重新握手。共享同一客户端时，TCP 与 UDP 同时受会话故障影响。
- **DNS/TCP 与 IPv6 细节**：TCP 端口 53 未被 DNS 拦截（作为普通 TCP 流按规则处理）；测试只覆盖 IPv4 的 A / fake-IP A 路径，未验证 IPv6 直连或 AAAA 流程；relay UDP 客户端测试覆盖 IPv4 relay 上的 IPv4 目标与 IPv6 回环目标（`IPv6LoopbackTarget_EchoesThroughRelay`），但本切片的 `RelayProxyUdpTransport` 测试仅覆盖 IPv4 目标，未验证 IPv6 relay 端点、IPv6 TUN 目标或 AAAA 流程。
- **Native AOT publish 未执行**：已开启并满足 AOT/trim 分析器零警告构建，但未做 `PublishAot` 发布产物运行验证。
- **无 G12/G14 结论**：此切片只是数据面整合与离线证据，不声称 G12/G14 或完整产品验收通过。
