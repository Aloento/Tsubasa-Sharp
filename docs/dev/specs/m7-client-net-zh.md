# M7 基础层：平台无关 TUN 包管线、包编解码与 UDP NAT（Client.Net）

> 这是 M7 的基础切片，**不是完整 M7**。本切片新增独立的 `TsubasaSharp.Client.Net` 库及测试项目：不依赖 VpnHood、不依赖任何平台 TUN API、不接入真实网络或 CLI。真实 TUN 设备适配、VpnHood 适配器（TCP 用户态协议栈）、`IFlowRouter` 的规则组合以及 IPv6 开关的产品策略均在后续切片，本切片未验证。

## 1. 范围

新增路径：

- `src/TsubasaSharp.Client.Net/**`：纯托管、可 AOT 编译分析的核心库（命名空间 `TsubasaSharp.Client.Net`）。
- `tests/TsubasaSharp.Client.Net.Tests/**`：xunit 单元测试与内存假实现。
- 本规范。

项目沿用仓库 `net11.0`、C# 15、`Nullable`、`ImplicitUsings`、`TreatWarningsAsErrors`。库项目设置 `IsAotCompatible=true`（启用 AOT 分析器；**未执行 NativeAOT 发布或性能测试**）。没有新增包依赖；测试只使用中央包管理已有的 xunit 2.9.3、xunit.runner.visualstudio 3.1.5、Microsoft.NET.Test.Sdk 18.13.0。

未改动 `TsubasaSharp.slnx`、`Directory.*.props`、`docs/PLAN.md`。**解决方案入口尚未加入这两个新项目**，由主任务在集成时补上（`src/TsubasaSharp.Client.Net/TsubasaSharp.Client.Net.csproj` 与 `tests/TsubasaSharp.Client.Net.Tests/TsubasaSharp.Client.Net.Tests.csproj`）。

## 2. 包模型与编解码

库自带一个最小 `IpAddress` 只读结构体（不依赖 `System.Net.IPAddress` 的分配行为），包含地址族、相等性、`MapToIPv4` / `MapToIPv6`、`Parse` / `TryParse`、`Read` / `TryRead`、`WriteTo` / `TryWriteTo`、`GetAddressBytes` 以及回环/链路本地/组播/广播/未指定等谓词。相等性包含地址族：`192.0.2.1 != ::ffff:192.0.2.1`。

编解码与校验（全部为 `public` 的纯函数/只读结构体）：

- `IpPacketCodec.TryParse(ReadOnlySpan<byte>, out ParsedIpPacket, out PacketError, bool verifyHeaderChecksum = true)` / `Parse(...)`（失败抛 `PacketFormatException`，带 `Error`）/ `WriteIPv4Header` / `WriteIPv6Header`。解析 IPv4 选项与 IPv6 扩展头链（Hop-by-Hop、Routing、Destination Options、Fragment；最多 8 个），返回 `ParsedIpPacket`：版本、地址族、`HeaderLength`、`PayloadOffset`、`TotalLength`、`PayloadLength`、`TrafficClass`、`FlowLabel`、`Identification`、`DontFragment`、`MoreFragments`、`FragmentOffset`、`IsFragmented`、`HasIpv6ExtensionHeaders`、`HopLimit`、`Protocol`（扩展头之后的传输层协议）、`Source`、`Destination`。
- `UdpCodec.TryParse` / `Parse` / `ComputeChecksum` / `VerifyChecksum`；`ParsedUdpDatagram` 含端口、长度、校验和、负载偏移与长度。UDP 长度必须等于 IP 负载长度；IPv4 UDP 的零校验和视作“未计算”并接受，IPv6 UDP 的零校验和拒绝；计算出的零校验和写成 `0xFFFF`。
- `TcpCodec.TryParse` / `Parse` / `ComputeChecksum` / `VerifyChecksum`；`ParsedTcpSegment` 含端口、序号/确认号、`HeaderLength`（20..60）、`TcpFlags`、窗口、校验和、紧急指针、选项与负载的偏移/长度。
- `InternetChecksum`（`Accumulate`/`Fold`/`Finish`/`Compute`/`Verify`）与 `TransportChecksum`（IPv4/IPv6 伪首部 + 传输层，跳过校验和字段）。
- `IpPacketWriter.BuildUdp` / `WriteUdp` / `BuildTcp` / `WriteTcp` / `BuildIcmpUnreachable`：生成带正确校验和的完整 IPv4/IPv6 包（供回复与测试使用）。
- `PacketError`（`None`、`TooShort`、`UnsupportedVersion`、`InvalidHeaderLength`、`TruncatedHeader`、`InvalidTotalLength`、`TruncatedPacket`、`PacketTooLarge`、`BadHeaderChecksum`、`ExtensionChainTooLong`、`JumboPayloadUnsupported`、`Fragmented`、`InvalidUdpLength`、`InvalidTcpHeaderLength`、`BadTransportChecksum`）。`TryParse` 对任意输入不抛异常。

解析不复制负载，`ParsedIpPacket` 只保存偏移和长度；调用方负责在后续 `await` 期间保持原缓冲区存活。缓冲区比声明的 IP 总长度更长时，多出的尾部字节被忽略，不会计入负载。字段解析前先校验长度，避免越界读取。

## 3. 流与受保护目的地

- `FlowKey`：地址族 + 协议 + 源地址/端口 + 目的地址/端口，值相等，含 `FromPacket`、`Reverse()`、`IsReverseOf`；`FlowAction` 为 `Direct` / `Proxy` / `Reject`。
- `IFlowRouter.Decide(FlowKey flow, string? domain)` 返回 `FlowDecision`（行动 + 说明文字；本切片固定传 `domain = null`，不接入外部规则）。
- `ProtectedDestination.Classify(IpAddress)` / `IsProtected(IpAddress)`：回环（`127/8`、`::1`）、链路本地（`169.254/16`、`fe80::/10`）、组播、IPv4 广播、未指定地址（`0.0.0.0`、`::`）均为受保护；IPv4-mapped IPv6（`::ffff:a.b.c.d`）先映射回 IPv4 再分类。**受保护目的地只丢弃并计数（`DropReason.Protected`），不会进入 DNS 钩子、路由或任何传输层。**

## 4. `TunPipeline`

```csharp
public sealed class TunPipeline : ITcpPacketSink
{
    public TunPipeline(ITunDevice device, IFlowRouter router, TunPipelineOptions? options = null,
        IDnsInterceptor? dnsInterceptor = null, IDatagramTransport? directTransport = null,
        IDatagramTransport? proxyTransport = null, ITcpTerminator? tcpTerminator = null, IClock? clock = null);
    public TunPipelineOptions Options { get; }
    public TunPipelineCounters Counters { get; }
    public UdpNat Nat { get; }
    public ITcpTerminator? TcpTerminator { get; set; }
    public ValueTask RunAsync(CancellationToken cancellationToken = default);
    public ValueTask ProcessPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default);
    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default);
    public ValueTask DisposeAsync();
}
```

`ITunDevice` 是唯一的平台边界：`ReadPacketAsync(Memory<byte>, CancellationToken)` 一次返回一个完整 IP 包的长度（0 表示设备关闭；-1 表示包大于缓冲区，按 malformed 计数；取消应尽快抛出 `OperationCanceledException`），`WritePacketAsync(ReadOnlyMemory<byte>, CancellationToken)` 写入一个完整包，不得拆分/合并。设备由管线拥有，`DisposeAsync` 会释放它。

处理顺序（`ProcessPacketAsync` 与读循环共用）：

1. `IpPacketCodec.TryParse`（默认校验 IPv4 头校验和）；失败映射为 `BadChecksum` 或 `Malformed`，不抛异常。
2. `AllowIpv6=false`（默认）时所有 IPv6 包丢弃并计 `Ipv6Disabled`。
3. `IsFragmented`（MF 或偏移非零，含 IPv6 Fragment 头）丢弃计 `Fragmented`。本切片不做分片重组。
4. 受保护目的地丢弃计 `Protected`。
5. 按传输层协议分派：
   - UDP：校验和/长度解析失败按 `Malformed`/`BadChecksum` 丢弃；目的端口 53 且 `InterceptDns=true`（默认）时交给 `IDnsInterceptor`，**不调用路由器、不进 NAT**。否则用 `IFlowRouter.Decide(flow, null)` 决策：`Reject` 或抛异常计 `RouteRejected`；`Direct`/`Proxy` 交 `UdpNat.SendAsync`。
   - TCP：解析后交给 `ITcpTerminator`；返回的完整 IP 包按顺序经 TUN 写回（空项跳过），写回失败计 `WriteFailed` 并继续。没有 terminator 计 `TcpUnavailable`；`TcpTerminationResult.Reject` 计 `TcpRejected`；处理抛异常计 `TcpFailed`（不传播）。
   - ICMP / ICMPv6 计 `Icmp`，未知协议计 `UnsupportedProtocol`，均不回复。

`RunAsync` 只能调用一次（再次调用在未释放时抛 `InvalidOperationException`）；设备读到 0、读异常（计 `DeviceReadErrors`）或取消都会让方法**正常完成**，取消/结束时同时停止 NAT 的接收泵。`ProcessPacketAsync` 供嵌入方/测试逐包驱动，不与 `RunAsync` 并发；`DisposeAsync` 幂等，先停循环、再释放 NAT（及其传输）、再释放设备。写入由异步互斥串行化（当前实现按设计是单包串行、非 PLAN §5.2 的最终无锁数据面）。

### 4.1 选项

`TunPipelineOptions`：`MaxPacketLength`（默认 `IpPacketCodec.MaxPacketLength` = 65575，范围 40..65575）、`VerifyIpv4HeaderChecksum`（默认 true）、`VerifyTransportChecksums`（默认 true）、`AllowIpv6`（默认 false）、`InterceptDns`（默认 true）、`ReplyHopLimit`（默认 64，须 1..255）、`Nat`（`UdpNatOptions`，默认值见下）。

### 4.2 DNS 钩子

`IDnsInterceptor.InterceptAsync(DnsInterceptRequest, CancellationToken)` 收到客户端到解析器的 UDP 流与完整 DNS 消息（`Payload` 只在回调期间有效），返回 DNS 应答负载或 `null`（不回复）。管线用原始源/目的地址与端口反向构造 UDP 回复（源 = 原目的地址:53，目的 = 原客户端，TTL/HopLimit = `ReplyHopLimit`），校验和已计算。未注入拦截器且请求需要拦截时计 `DnsUnavailable`；回调抛异常、回复构造失败或过大计 `DnsFailed`；成功写入计 `DnsIntercepted` + `DnsReplied`。TCP 53 不做隐式拦截，按普通 TCP 流交给 `ITcpTerminator`。

### 4.3 TCP 边界

`ITcpTerminator.HandlePacketAsync(TcpPacketInfo, CancellationToken)` 返回 `TcpTerminationResult`（`Empty` / `Reject` / `FromPacket(s)`）。`TcpPacketInfo` 提供原始包（只读内存，仅回调期间有效）、版本、地址、端口、`Flow`、序号/确认号、`TcpFlags`、窗口、紧急指针、TCP 头长度、跳数、`TrafficClass`、选项与负载切片。

适配器职责（真实 VpnHood 适配器是后续切片）：实现完整 TCP 状态机（握手、序号/确认、窗口、重传与重组、FIN/RST/半关闭，以及协议栈 ADR 要求的选项）；把保留的负载/选项/原始包复制出去；通过传入的 `ITcpPacketSink`（管线实现）可异步写回重传/延迟 ACK 等包；返回的包必须是完整 IPv4/IPv6 包（管线不再改写或复验）；TCP 53 不得私自直连泄漏。

## 5. 有界 UDP NAT（`UdpNat`）

`UdpNat(UdpNatOptions options, IPacketWriter output, IDatagramTransport? directTransport = null, IDatagramTransport? proxyTransport = null, IClock? clock = null)`，由管线创建并拥有，也可独立使用。`UdpNatOptions`：`MaxSessions`（默认 1024，须 > 0）、`IdleTimeout`（默认 60s，须 > 0）、`FirstLocalPort`/`LastLocalPort`（默认 40000..49999，端口区间至少容纳 `MaxSessions` 个会话）、`ReplyHopLimit`（默认 64）、`EnableIcmpUnreachable`（默认 true）。

- 会话按完整五元组 + 地址族映射；同一五元组复用同一会话与本地端口身份，保留每个数据报的边界与空负载。
- `SendAsync(FlowKey, FlowAction, ReadOnlyMemory<byte> payload, ReadOnlyMemory<byte> originalIpPacket = default, CancellationToken)` 返回 `UdpNatSendStatus`：`Sent`、`NoTransport`、`RouteRejected`、`TableFull`、`DatagramTooLarge`、`TransportFailed`。`Reject` 不建会话；**`Proxy` 且没有代理传输、或 `Direct` 且没有直连传输时返回 `NoTransport`，绝不回退到另一条传输**（fail closed，由管线计 `NoTransport`）。
- 每会话记录最近活跃时间（可注入 `IClock`，测试用虚拟时钟）与基准序号；到期条件为 `now - lastActivity > IdleTimeout`（严格大于；正好相等不过期）。复用或回复会刷新。表满时淘汰最近最少活跃的会话（同时间戳按插入序号，即最旧者）。过期会话按需惰性清理（`SweepExpired()` 可显式触发），过期后同一五元组再发会新建会话（新本地端口）。
- **路由/传输变化时旧会话退役并新建会话**（新本地端口），旧会话号上的迟到回复计未知并丢弃；失败（传输发送异常、超大数据报、过期）不留下半成品会话。超过 IPv4/IPv6 最大 UDP 负载的入站数据报返回 `DatagramTooLarge`。
- 回复经 `IDatagramTransport.ReceiveAsync` 返回 `UpstreamDatagram`（`LocalPort`、`Remote`、`Payload`、`Status`）。本地端口不存在、传输与路由不匹配、或远端与目的端不一致的回复计 `RepliesUnknown` 并丢弃；过期会话的回复移除会话、计 `SessionsEvictedIdle` + `RepliesExpired`；负载过大或构造失败计 `RepliesDropped`。合法数据回复改写回原客户端流（交换地址与端口，写入 `IPacketWriter`），失败计 `OutputErrors` 且不更新入站字节计数。
- `DatagramStatus.Unreachable` 在 `EnableIcmpUnreachable=true` 且仍保存原始 IP 头前缀时合成 ICMPv4/ICMPv6 目的不可达（类型 3/1，代码 3/4；IPv4 引用 28 字节 = 20 IP + 8 UDP，IPv6 引用 48 字节 = 40 IP + 8 UDP），否则计 `RepliesDropped`。`IcmpUnreachableSent` 计数。
- `RunAsync(CancellationToken)` 为两条传输各起一个接收泵，只能启动一次（没有传输时立即完成）；取消正常完成；`GetSessions(limit = 32)` 返回有界快照数组；`DisposeAsync` 取消泵、清空会话并释放两条传输，幂等，之后 `SendAsync` 抛 `ObjectDisposedException`。
- 当前用锁保护会话表与端口分配（正确性优先，不是最终性能设计）。表与端口的规模都受 `UdpNatOptions` 限制，无无界内存。

`IDatagramTransport` 是上游数据报抽象：`SendAsync(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload, CancellationToken)` 与 `ReceiveAsync(CancellationToken)`（关闭时返回 `null`）。实现拥有真实 socket；NAT 负责释放传输。`DatagramEndpoint` 是地址 + 端口。

## 6. 计数器

`TunPipelineCounters.GetSnapshot()` 返回 `PipelineSnapshot`（只读结构体）：`PacketsIn`/`PacketsOut`、`BytesIn`/`BytesOut`、`Dropped`（各原因之和）、18 个 `DropReason` 字段（`Malformed`、`BadChecksum`、`Fragmented`、`Ipv6Disabled`、`Protected`、`UnsupportedProtocol`、`Icmp`、`DnsFailed`、`DnsUnavailable`、`RouteRejected`、`NoTransport`、`DatagramTooLarge`、`NatTableFull`、`TcpUnavailable`、`TcpRejected`、`TcpFailed`、`TransportFailed`、`WriteFailed`），以及 `DnsIntercepted`、`DnsReplied`、`TcpDelegated`、`TcpReplyPackets`、`UdpForwarded`、`DeviceReadErrors`。`GetDropCount(DropReason)` 可单独查询（越界抛 `ArgumentOutOfRangeException`）。计数用 `Interlocked`，无无界容器。

`UdpNat.GetSnapshot()` 返回 `UdpNatSnapshot`：`ActiveSessions`、`PeakSessions`、`SessionsCreated`、`SessionsEvictedIdle`、`SessionsEvictedCapacity`、`RepliesUnknown`、`RepliesExpired`、`RepliesDropped`、`OutboundDatagrams`、`OutboundBytes`、`InboundDatagrams`、`InboundBytes`、`OutboundSendErrors`、`TransportReceiveErrors`、`OutputErrors`、`IcmpUnreachableSent`。`NatSessionSnapshot` 含 `Flow`、`Route`、`LocalPort`、`IdleMilliseconds`、出入站数据报/字节数。

## 7. 验证与诚实边界

命令：`~/.dotnet/dotnet.exe test tests/TsubasaSharp.Client.Net.Tests/TsubasaSharp.Client.Net.Tests.csproj -c Debug --nologo`

结果：**139 个测试全部通过**（0 失败、0 跳过），库与测试项目构建 0 警告（`TreatWarningsAsErrors`）。覆盖：

- 地址解析/格式化/相等性/IPv4-mapped 与受保护分类（`AddressAndClassificationTests`）。
- 校验和已知向量与往返：IPv4 头、UDP/TCP 的 IPv4/IPv6 伪首部、零校验和、奇数长度（`ChecksumTests`）。
- IPv4/IPv6 解析与写入、选项/扩展头/分片字段、UDP/TCP 解析与错误、畸形/截断/越界输入、`PacketFormatException`（`PacketCodecTests`）。
- 独立生成的整包十六进制向量（UDP4/UDP6、TCP SYN/带选项数据、奇长 UDP、ICMPv4/ICMPv6 不可达）与写入结果逐字节比对。
- NAT：两个客户端同目的地址不同会话、回复路由、同流复用与边界保留、未知/错误来源回复、直连与代理各走各的传输、无代理时 fail closed、发送失败计数不留会话、虚拟时钟空闲过期、过期回复、容量淘汰、同时间戳确定性淘汰、超大负载、ICMP 不可达映射、路由变化重建会话、释放（`UdpNatTests`）。
- 管线：内存 TUN + 内存 UDP 传输的端到端回显、DNS 拦截旁路 NAT 与回复、DNS 失败/写入失败计数、关闭拦截后走路由、IPv6 DNS 回复跳数、TCP 委派与多回复/空项跳过、TCP6 元数据与 IPv6 门、TCP 无适配器/Reject/异常、受保护目的地不路由不拦截、IPv6 默认丢弃/开启转发、分片丢弃、ICMP/未知协议、畸形与随机/变异输入不逃逸异常、计数器快照一致性与界、读错误结束循环、超缓冲读 -1 计 malformed 后继续、NAT 回复写失败后泵继续、释放与重复释放（`TunPipelineTests`）。

**未验证 / 未包含**：

- 真实平台 TUN（Windows Wintun、Linux /dev/net/tun、macOS utun 等）设备行为与权限；本切片只有内存假设备。
- VpnHood 适配器 / 真实用户态 TCP 状态机、重传、窗口与真实代理传输；`ITcpTerminator` 只是接口边界 + 测试假实现。
- 真实 DNS 解析器、fake-IP 域名还原与 `IFlowRouter` 规则组合；`domain` 当前恒为 `null`。
- IPv6 产品开关策略（选项只有开关，未验证真实 IPv6 路径）、分片重组、ICMP 代理（按 PLAN 不做）。
- NativeAOT 实际发布、性能/吞吐基准、多线程并发数据面；写入与 NAT 当前串行/加锁。
- 解决方案与 CLI/应用接线未改动。
