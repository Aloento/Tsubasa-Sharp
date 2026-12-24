# M5 fake-TCP 首个真实切片（Slice）说明

状态：2026-12-24 交付，已提交为 `88cfd13`（Carrier 为 `c507b8d`）。本文件只描述新增的 fake-TCP 首片，不代表完整 M5，也不构成 L4/G2/G7/G8 通过。

上游只读参考：`C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`。没有复制上游源码；仓库内只放了 oracle 生成的 JSON 向量和一个 Go 生成器测试（位于 `benchmarks/oracle-upstream/m5`，不进产品构建）。

## 1. 范围

已实现并可测试：

- 纯托管 IPv4/TCP wire 编解码、校验和、SYN 选项协商、IPv4 ID/TTL/window 行为（`src/TsubasaSharp.FakeTcp`，跨平台）。
- 单条流 `Endpoint` 状态机：Open/Seal/OnPacket/Reset，SYN 重传，数据 PSH+ACK，SYN-ACK/ACK 建立，RFC 5961 风格 RST 处理，无数据可靠重传。
- Linux x64 raw socket 传输：AF_INET/SOCK_RAW/IPPROTO_TCP + IP_HDRINCL=3、sendto/recvfrom、按本地 TCP 端口（目的端口）的 classic BPF 过滤、接收线程、按对端四元组分发 Endpoint。
- 服务端 `FakeTcpListener`（peer 上限/TTL 清扫/有界接收队列）与客户端 `FakeTcpConnection.Dial`（每 300 ms 重发 SYN 直至超时，RST 快速失败）。
- RST 抑制：iptables OUTPUT 仅一个按本地源端口 + RST 标志 + 唯一 comment 的规则；iptables 不可执行时退回独立 nft 表；只清理自己插入的规则；失败信息包含端口、命令 stderr 与权限提示。不修改路由、DNS 或无关规则。
- 真实 E1（`<ssh-target>`）raw socket 自环 echo 验证通过（8 个尺寸，含 65495 字节）；upstream Go CLI 的 v2 握手与 Session DATA 回显互通成功（4 个尺寸；先前失败尝试与根因见 §8.3）。

明确未实现（非目标）：

- 数据重传、乱序重组、重复去重、流量控制、FIN 四次挥手、拥塞控制、时间戳选项。
- 窗口之外真正的接收缓冲；本切片只把收到的 payload 原样交付并单调维护 ack（与上游 fake-TCP 端点一致，不按窗口拒绝数据）。
- IPv6、Linux 以外的 raw 传输（非 Linux x64 的 raw API 抛 `PlatformNotSupportedException`，纯协议部分仍可用）。
- 多 peer 真实互操作、跨主机/非 loopback 链路、性能/吞吐基准；Windows 的 raw 路径未实现（本轮不要求）。
- 完整 M5、完整 L4、G2/G7/G8；未触碰 E2。

## 2. 新增路径

| 路径 | 内容 |
|---|---|
| `src/TsubasaSharp.FakeTcp/` | 新库（net11.0、AOT/trim analyzer、AllowUnsafeBlocks）。18 个 .cs + csproj，无 NuGet 包依赖。 |
| `tests/TsubasaSharp.FakeTcp.Tests/` | xunit 测试工程 + `Vectors/m5-faketcp-kat.json`（oracle 字节向量）。 |
| `benchmarks/oracle-upstream/m5/faketcp_kat_generator_test.go` | Go oracle 生成器（仅测试；不复制上游产品代码）。 |
| `scripts/interop/m5-faketcp/` | 测试用 C# harness（`M5FakeTcpHarness.csproj`/`Program.cs`）、`udp_echo.py`、`e1-upstream-attempt.sh`、`README.md`。 |
| `docs/dev/evidence/m5-faketcp-linux-raw/` | E1 自环通过日志、upstream 尝试日志与线抓、清理核验、portable 测试日志、环境基线。 |
| `docs/dev/benchmarks/m5-faketcp/` | 测试/性能摘要（本切片以正确性为主，没有吞吐/性能声称）。 |
| `artifacts/m5/upstream-linux/tsubasa-server` | 本轮由临时副本构建的 Linux upstream 二进制（gitignored，不是仓库源码）。 |

没有修改 `docs/PLAN.md`、README、报告、`TsubasaSharp.slnx`、`Directory.*.props`；slnx 项目引用需由 lead 添加。

## 3. 公共 API

命名空间 `TsubasaSharp.FakeTcp`。

- 值类型：`Ipv4Address`（A/B/C/D、Parse/TryParse/FromIPAddress/ToIPAddress/WriteTo）、`Ipv4EndPoint`（Address,Port，record struct，Parse/ToIPEndPoint/ToString）。
- `TcpFlags`：`None/Fin/Syn/Rst/Psh/Ack` 位标志。
- `TcpPacketSpec`（ref struct）：完整 IPv4/TCP 字段、Options、Payload、TTL、Identification。
- `ParsedTcpPacket`（readonly ref struct）：解析后的字段、Options/Payload span、`HasFlag`。
- `FakeTcpParseError` / `FakeTcpBuildError` / `FakeTcpFormatException`。
- `Ipv4Tcp`（static）：
  - `InternetChecksum`、`TcpChecksum`、`VerifyTcpChecksum`、`UdpChecksum`（0 → 0xFFFF）、`VerifyUdpChecksum`（接受 0 字段）。
  - `Build(TcpPacketSpec)`、`TryBuild(spec, Span<byte>, out int written, out FakeTcpBuildError)`、`TryParse(ReadOnlySpan<byte>, out ParsedTcpPacket, out FakeTcpParseError)`。
  - 常量 `Ipv4HeaderLength=20`、`TcpHeaderLength=20`、`HeaderOverhead=40`、`MaxPayload=65495`。
- `FakeTcpState`：`Init, SynSent, SynRcvd, Established, Closed`。
- `EndpointResult`：`Reply`（byte[]?）、`Payload`（byte[]?）、`None`、`HasReply`、`HasPayload`。
- `Endpoint`：构造 `(localAddress, localPort, remoteAddress, remotePort, initialSequenceNumber, isServer)`；`LocalEndPoint`、`RemoteEndPoint`、`IsServer`、`InitialSequenceNumber`、`State`、`Established`；`Open()`、`Seal(ReadOnlySpan<byte>)`、`OnPacket(ReadOnlySpan<byte>)`、`Reset()`。所有公开方法在同一把锁下串行化；OnPacket 先验证 packet，畸形包忽略。
- `FakeTcpNative` 不暴露；raw 层公开：
  - `FakeTcpPlatform.IsSupported`（仅 Linux x64 为 true）。
  - `RstDropRule.Acquire(ushort port)`、属性 `Port/Owned/UsedNft`、`Dispose()`（删除失败抛 `IOException`；重复 Dispose 无副作用）。
  - `FakeTcpListenerOptions`：`MaxPeers=4096`、`PeerTtl=5min`、`SweepInterval=30s`、`ReceiveQueueCapacity=256`、`TimeProvider`。
  - `FakeTcpListener.Bind(ushort port, uint baseInitialSequenceNumber, FakeTcpListenerOptions? = null)`；`Port/PeerCount/QueuedDatagrams/CleanupError/ReceiveError`；`SendTo(Ipv4EndPoint, ReadOnlySpan<byte>)`、`SendToAsync`、`ReceiveAsync(CancellationToken)` → `FakeTcpDatagram`（`RemoteEndPoint`,`Payload`,`Length`）、`TryReceive`、`Dispose`。
  - `FakeTcpConnection.Dial(Ipv4Address localAddress, ushort localPort, Ipv4EndPoint server, uint initialSequenceNumber, TimeSpan timeout, CancellationToken = default)`；`LocalEndPoint/RemoteEndPoint/IsEstablished/State/CleanupError/ReceiveError`；`Send`、`SendAsync`、`ReceiveDatagramAsync`、`ReceiveAsync(Memory<byte>)`、`Receive(Span<byte>)`、`Dispose`/`DisposeAsync`。SendAsync 当前是同步封包的 ValueTask 包装（raw sendto 很快；无独立发送队列/背压）。

非 Linux x64：`RstDropRule.Acquire`、`FakeTcpListener.Bind`、`FakeTcpConnection.Dial` 与 raw socket 会抛 `PlatformNotSupportedException`（含 "requires Linux x64 raw sockets in this slice" 与当前 OS/架构）；编解码与 Endpoint 不受平台限制。

## 4. Wire 行为（与上游 808c8d6 对齐）

- IPv4：20 字节固定头，版本/IHL=0x45，TOS=0，DF 置位（flags/fragment=0x4000），TTL：客户端 128、服务端 64；协议 6；IPv4 头校验和；不带 IPv4 选项（解析时可接受合法 IPv4 选项）。TCP 头校验和包含伪首部，并可正确处理奇数载荷。
- TCP：flags 只使用 FIN/SYN/RST/PSH/ACK；数据段 20 字节头（无选项），PSH|ACK；SYN/SYN-ACK 12 字节选项。客户端 SYN 选项固定 `02 04 05 B4 01 03 03 08 01 01 04 02`（MSS 1460、NOP、WS 8、NOP、SACK_PERM）。服务端 SYN-ACK 顺序：MSS `02 04 05 B4`；若对端提供 SACK 则 `01 01 04 02`；若对端 WS ≥ 0 则 `01 03 03 07`；不发送 timestamp。对端 options 解析：kind 0 终止；kind 1 NOP；长度 <2 或越界停止；WS 读值后截到 ≤14；TS 读出但不回显。无选项对端：SYN-ACK 只有 MSS 且双方 window scale 取 0。
- IPv4 ID：客户端/服务端的初始 ID 为 `(ushort)((isn >> 16) ^ isn)`；之后每个非 "服务端 SYN-ACK" 的发送包 `++ipID`；服务端 SYN-ACK 固定 ID=0 且不递增（SYN 重传的应答字节相同）。
- 窗口（未缩放原始字段）：SYN/SYN-ACK 固定 64240。首个非 SYN 发送时初始化：客户端 262656、服务端 64128。`free = win - min(unread, win/4)`；未协商 scale 时取 `min(free, 0xFFFF)`，协商后为 `free >> scale`（客户端 scale 8，服务端 7）；`arrived(n)` 增加 unread/tuned，`tuned >= win/2` 时 win 翻倍（上限 client 65535<<8=16776960、server 3<<20=3145728；无 scale 时上限 0xFFFF）并清零 tuned。KAT windowVectors 三阶段（20/120/400 × 1000 字节）的 window 值：client 947/1583/3078，server 375/1503/6012。
- 解析校验顺序/错误：版本 → NotIpv4；协议 → NotTcp；IHL → InvalidIpv4HeaderLength；过短 → PacketTooShort；total length → InvalidTotalLength；IPv4 头校验和 → BadIpv4Checksum；TCP 头长度 → InvalidTcpHeaderLength；TCP 校验和 → BadTcpChecksum。比上游多验证 IPv4 头校验和；尾部填充字节允许，Options 长度必须是 4 的倍数（构建时）。
- UDP 校验和仅作为工具提供（`UdpChecksum`/验证）；不构建 UDP 包。

## 5. Endpoint 状态机

- 初始 `Init`。服务端 `Open()` 返回 null。客户端 `Open()`：非 Established/Closed 时进入 `SynSent`，重置 sndSeq=ISN 并生成 SYN（每次 Open/重传 IP ID 递增、seq/options 相同）；Established/Closed 时返回 null。
- 服务端在 Init/SynRcvd 收到 SYN：解析对端选项、rcvSeq=seq+1、sndSeq=ISN、进入 `SynRcvd`、回 SYN|ACK，随后 sndSeq++（重传 SYN 得到完全相同的 SYN-ACK：服务端 SYN ID 固定 0）。
- 客户端在 `SynSent` 收到 SYN|ACK：解析对端选项、rcvSeq=seq+1、sndSeq=ISN+1、进入 `Established`、回 ACK（其窗口字段按上式计算并初始化本端窗口）。
- 服务端在 `SynRcvd` 收到带 ACK 标志的包：进入 `Established`；同一包内的 payload 照常交付。无 ACK 的 payload 在 SynRcvd 忽略。
- `Established` 收数据：带 payload 且 `(int)(end - rcvSeq) > 0`（end=seq+len，32 位回绕安全）时令 rcvSeq=end；`arrived(len)`；返回 payload 副本（即使重复/乱序；纯 ACK 不产生应答；收到数据不回 ACK）。ack 字段永远等于对端最高已见结束字节+1，从不倒退。
- `Seal(datagram)`：仅 Established 且 len ≤ 65495；允许空 payload（生成 40 字节 PSH|ACK 包，seq 不前进）；先生成包再 `sndSeq += len`。
- RST 处理先于其他逻辑：
  - `SynSent`：只有 RST+ACK 且 ack==ISN+1 才关闭（无回包）；其他 RST 忽略。
  - `SynRcvd`：seq==rcvSeq 才关闭；否则忽略。
  - `Established`：window = 尚未发送过非 SYN 包时的 synWindow(64240)，否则当前 _win；d=seq-rcvSeq；d==0 关闭；d<window（窗口内 off-by-one）返回 ACK 包（ack=rcvSeq），状态不变；d ≥ window（窗口外，含大偏移/负数）忽略。
  - Init/Closed 忽略 RST；关闭后 Seal/Open 返回 null，OnPacket 不再交付。
- `Reset()` 总是返回一个 RST|ACK 包（seq=sndSeq，ack=rcvSeq），不改变本地状态；对端在预期字节处收到该 RST 才会关闭。
- 无数据重传/无重排/无 FIN 握手；单流状态全在一把锁下，GIL 无关。

## 6. Linux x64 raw socket 传输

- `RawTcpSocket.Open(port)`：`socket(AF_INET, SOCK_RAW|SOCK_CLOEXEC, IPPROTO_TCP)`；`setsockopt(IPPROTO_IP, IP_HDRINCL, 3, ...)`；`SO_RCVTIMEO=200ms`；`SO_ATTACH_FILTER`。**注意：Linux 的 IP_HDRINCL 是 3；2 是 IP_TTL（Windows 的 IP_HDRINCL 才是 2）**。首次 E1 运行曾误用 2，导致内核在用户提供的 IPv4 头前又包一层 IP 头，SYN 完全不可见（raw_watch/BPF 看不到 45123/45124 端口）；改为 3 后自环通过。`LinuxAbiConstants_IpHeaderIncludeAndSockAddrLayout` 测试锁定该常量与 sockaddr_in 布局。
- Classic BPF（8 条指令，`BpfFilter.BuildPortFilter`）：`A = IP[0] & 0x0F; X = A<<2; A = halfword[X+2]; if A == localPort accept whole packet else drop`。仅按本地目的 TCP 端口过滤；协议、IPv4 校验和、TCP 校验和等仍由用户态 `Ipv4Tcp.TryParse` 与 `DestinationPort == port` 检查。BPF 不按对端地址过滤（与上游相同）。
- 接收线程：每 socket 一个后台线程（pinned 65535 字节缓冲），`recvfrom`；忽略 EINTR/EAGAIN 超时；解析失败/目标端口不匹配丢弃；回调内异常 swallowed（不杀线程）；fatal errno 记录 `ReceiveError` 并结束。关闭时 `shutdown(fd, SHUT_RDWR)` 唤醒接收线程，线程自己 close fd；5s join 超时才兜底 close。规则清理在关闭时进行，失败记录 `CleanupError`。
- 客户端 `Dial`：校验参数，创建客户端 Endpoint 与有界（256）接收 channel；打开 raw socket；循环：`Open()` → 发 SYN → 若 Established 返回 / 若 RST 拒绝抛 IOException / 否则每 ~300 ms 重试；超时抛 `TimeoutException`（消息含目标与毫秒数）。轮询中若 `ReceiveError` 非空立即抛 `IOException`（并带 inner exception）；raw 接收错误不再只表现为静默超时。`ReceiveDatagramAsync` 从 channel 取一个 payload；`Dispose` 先发 RST（best effort）再关 socket（清理规则）并 complete channel。
- 服务端 `FakeTcpListener`：`Bind` 创建 BPF 与 RST 规则并启动接收。`PeerTable.GetOrCreate` 只让非已有 peer 的 SYN 创建 Endpoint（否则 null）；已有 peer 任何包都会刷新 LastSeen；ISN 从 base 起每个新 peer 加 `0x01000000`（unchecked）；只在距上次清扫 > SweepInterval 时按严格大于 PeerTtl 清理；表满时丢弃新 SYN、绝不驱逐活跃 peer；`ReceiveAsync` 返回 `FakeTcpDatagram`，队列溢出 DropWrite；`Dispose` 关 socket/规则、complete channel、清空 peer。
- 所有发送路径（Send/SendTo）在锁内调用 sendto；长度检查：空/超 65495 拒绝（空 datagram 允许 seal 但不交付 payload）；未知 peer/未建立 → InvalidOperationException/IOException。

## 7. RST 抑制规则

- 若 `iptables -w -C OUTPUT -p tcp --sport PORT --tcp-flags RST RST -m comment --comment tsubasa-faketcp-rst-drop -j DROP` 成功：视为已存在，`Owned=false`，handle 关闭时不删除。
- 否则若 iptables 可执行（-C 返回普通失败）：`-I OUTPUT ...` 插入同一条规则；`Owned=true`。插入失败抛 `InvalidOperationException`，消息含端口、命令描述、stderr 与 "need root or CAP_NET_ADMIN"；若只是可执行文件找不到（Win32Exception 2/3），回退 nft。
- 回退 nft：表名 `tsubasa_faketcp_<port>`。`nft list table inet <table>` 成功则不拥有，关闭时不动；否则依次 `add table inet <table>`、`add chain inet <table> out "{ type filter hook output priority 0 ; }"`、`add rule inet <table> out tcp sport <port> tcp flags & rst == rst drop`；中途失败会删除该表并抛带端口/命令/stderr 的错误。两者都找不到时报 "needs iptables or nftables"。
- `Dispose` 只删除 Owned 的规则/表（iptables -D 同参，或 nft delete table）；删除失败抛 `IOException`，重复 Dispose 不再尝试。不会触碰默认路由/DNS/其他规则；规则只作用 OUTPUT、TCP、指定本地源端口、RST 标志置位包（--tcp-flags RST RST）。
- 注意：若进程被 SIGKILL/SIGTERM 强杀（不跑 Dispose），规则不会自动移除；E1 调试中一次 `timeout` 强杀后手动按同参数删除了自己的两条规则。生产使用应由上层保证优雅关闭，或在启动时依赖 "已存在同 tag 规则" 语义并由运维显式清理。

## 8. KAT、测试与 E1 实测

### 8.1 Go oracle 与 KAT
- 生成器 `benchmarks/oracle-upstream/m5/faketcp_kat_generator_test.go`（package faketcp，文件头有再生成步骤）：把 upstream @ 808c8d6 导出到 gitignored 临时目录（本轮为 `benchmarks/tmp/tsubasa-oracle-m5`，go.mod 的 go 版本临时改为 1.27.1），复制该文件为 `internal/faketcp/m5_faketcp_kat_generator_test.go`，在临时副本运行 `M5_FAKETCP_KAT_OUT=<repo>/tests/TsubasaSharp.FakeTcp.Tests/Vectors/m5-faketcp-kat.json GOTOOLCHAIN=local go test ./internal/faketcp -run TestGenerateM5FakeTcpKAT -count=1 -v`。仓库只保留生成出的 JSON（sha256 `3440d93f96a8e1396b2e884667c414d4b11b0f071392073051ffae4feaac05b6`）。
- JSON：schema=1、upstreamCommit=808c8d6…、34 条 Internet checksum、8 条 TCP checksum、8 条 UDP checksum、6 个完整 packet（clientSyn/serverSynAck/clientAck/clientDataHello/serverDataWorld/serverReset）、8 个 scenario 共 69 步、2 个 window vector ×3 阶段。生成时间戳 2026-12-24T16:32:10Z。

### 8.2 Portable 测试（Windows，本轮最终）
命令：`& '%USERPROFILE%\.dotnet\dotnet.exe' test tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj -c Release --nologo`

结果：**通过 62 / 失败 0 / 跳过 0**（98 ms，2026-12-24 本地）。分布：PacketCodecTests 13、EndpointTests 27、KatTests 7、LinuxSupportTests 15。覆盖：校验和（含 odd/all-FF/边界长度与逐字节参考实现）、build/parse 全字段往返、65495/65535 边界、超长/不对齐/畸形/坏校验和/非 TCP 错误枚举、IPv4 选项接受、尾部填充；Endpoint 初始守卫、握手字段/窗口/ID/TTL/无 timestamp、SYN options 回应（含 NOP/零终止/畸形/TS 消费剩余 options）、SYN 重传、数据 seq/ack 前进、乱序/重复不后退 ack、空/max/超长 Seal、服务端 ACK+data、窗口增长 3 阶段、RST 各状态/边界/默认窗口、Reset API、32 位序列号回绕、并发 Seal/OnPacket 连续性（4×100×8 字节）；KAT 全部字节回放（packet 重建字节相等、69 步 states/sends/delivers、窗口 vector SealHex）；LinuxSupport 规则所有权/参数精确性/失败回滚/清理错误、BPF 模拟（固定/IHL=6/仅按端口/协议由用户态拒绝）、PeerTable 上限/TTL/刷新、PlatformNotSupported 与非 Linux 上 portable 仍工作、Linux ABI 常量回归。证据：`docs/dev/evidence/m5-faketcp-linux-raw/portable-tests.log`（本轮正式日志）。

### 8.3 E1 真实 Linux
环境（E1 `<ssh-target>`，Ubuntu 24.04，kernel `7.0.0-1013-oracle` x86_64，无 dotnet，有 python3、/usr/sbin/iptables、/usr/sbin/nft，无 strace/tcpdump）：基线 iptables OUTPUT 只有 `-P OUTPUT ACCEPT` 与 `-A OUTPUT -d 169.254.0.0/16 -j InstanceServices`；nft tables：table ip6 filter、table inet f2b-table、table ip filter、table inet cloudflare-warp；无 /tmp/tsubasa-m5-*。证据 `e1-environment.txt`、`cleanup-verification.txt`。

1) **自环 raw echo：PASS**（`self-echo-pass.log`，2026-12-24 16:53 UTC，root via sudo -n）。`M5FakeTcpHarness self-echo --port 45123 --client-port 45124`：FakeTcpListener.Bind(45123) + FakeTcpConnection.Dial(127.0.0.1:45124 → 127.0.0.1:45123, ISN 0x12345678, timeout 15s)；先 Wireshark 无关噪音全无（BPF 生效），随后 8 个 payload 一一 echo：1、37、137、1200、1400、1460、8192、65495 字节，全部 `sent=recv=size equal=true`，shasum 见日志；最终行 `SELF-ECHO PASS payload_count=8 listener_echoed=8 cleanup=ok scope=loopback-single-flow`。这证明真实 raw socket 内核收发、BPF 过滤、Endpoint 握手和双向数据交付（loopback、单流）。E1 上运行的发布二进制 sha256 `fa0156b73b2e7fe6ef526d1819b57f9582ed5a6e22bb359ae7bc24ef59d155e6`（43 MB 单文件自包含；发布后仅移除了 env 诊断 trace 并在 Dial 中增加 ReceiveError 快失败，本逻辑未变；之后因为停止远端 debug 未重新上传）。
2) **upstream Go CLI 互通：部分 / 未完成**（`upstream-interop-attempt4-wire-watch.log`）。从 `benchmarks/tmp/tsubasa-oracle-m5`（临时副本，go.mod 临时改为 1.27.1）用 `GOTOOLCHAIN=local GOOS=linux GOARCH=amd64 go build -trimpath -o ../../../artifacts/m5/upstream-linux/tsubasa-server ./cmd/tsubasa-server` 构建出 ELF `tsubasa-server`（11039778 字节，sha256 `cffc0a8fa95903982b3328edbc089c9c64a71757ea666820bd5e074634a3144f`）。E1 上：Python UDP echo 127.0.0.1:45129；`TSUBASA_PASSWORD=... tsubasa-server -transport faketcp -listen 127.0.0.1:45125 -upstream 127.0.0.1:45129 -window none -v`；C# harness `upstream --port 45125 --client-port 45126 --password ...`（真实 raw fake-TCP + 现有 TsubasaSharp.Protocol v2 握手 + Session.Send/Open）。线上抓包（raw socket watch）看到完整：C# SYN(45126→45125, seq 305419896, win 64240) → upstream SYN-ACK(45125→45126, seq 3133529929, ack 305419897) → C# ACK(win 1026) → C# PSH+ACK 握手 init(270B 线长) → upstream PSH+ACK 握手应答(284B 线长) → C# Session 数据 PSH+ACK(76B 线长，含 36B v2 数据报文)。C#：`dial-ok ... state=Established`、`handshake-ok attempts=1 version=2 negotiated=0x0`；upstream -v 日志：`session 1657631984 up for 127.0.0.1:45126 -> 127.0.0.1:45129`。但之后没有收到任何报文（UDP echo 日志无转发，C# 10s 后 OperationCanceledException，退出码 1）。因此：**fake-TCP L3/L4 握手 + v2 握手 + upstream session 建立已真实互通；Session 数据回显尚未打通，不能声称 upstream L4 互通或 L4/G2/G7/G8 通过。**
   后续已修复并复测：upstream `link.DecodeOn` 要求 v2 密文内是它的 frame 格式；旧 harness 直接把原始 payload 交给 `Session.Send`，没有包成 frame，所以 server 解密后丢弃。新的 harness 用 `TunnelFrameCodec.BuildData(payload, seq)` 封装并在回包上解析验证 DATA（尺寸 8/17/300/1150，避开 1200 B wire 上限），发布为 `benchmarks/tmp/m5/publish-framed/linux-x64/M5FakeTcpHarness`（42,934,026 B，sha256 `EE66127A3279BF0F73548A3D00F4720BAA673ABB81E1317909A87B436F4C954B`）。2026-12-24 17:03:59–17:04:04 UTC 在 E1 由 `scripts/interop/m5-faketcp/run-e1-framed-interop.ps1` 实跑：`dial-ok state=Established`、`handshake-ok attempts=1 version=2 negotiated=0x0`，四个尺寸 `frame_error=None status=Ok equal=true`，末行 `UPSTREAM INTEROP PASS payload_count=4`、`HARNESS_EXIT=0`；upstream -v 确认 session up，UDP echo 日志确认收到 8/17/300/1150；清理后 `/tmp/tsubasa-m5-framed` 不存在、OUTPUT 规则与基线一致、无相关进程。证据 `upstream-interop-framed-attempt.log`。范围仍只是 C# client → upstream fake-TCP server → UDP echo 单流 loopback；不是 L4/G2/G7/G8 通过。
   复现脚本：`scripts/interop/m5-faketcp/e1-upstream-attempt.sh`（/tmp 路径需先上传；见 scripts README）。
3) **清理**：`cleanup-verification.txt`（2026-12-24 16:58:36 UTC）：删除前列出全部 /tmp/tsubasa-m5-*（harness、upstream、scripts、日志）；`rm -rf /tmp/tsubasa-m5-*` 后无残留；iptables OUTPUT 回到基线且全表 `tsubasa-faketcp-rst-drop` 计数 0；nft tables 与基线相同且 `tsubasa_faketcp` 计数 0；`pgrep` 无 M5FakeTcpHarness/tsubasa-server/udp_echo/raw_watch/sniff_m5/raw_probe/bpf_probe 相关进程。未触碰其他进程/规则。调试中一次 timeout 强杀遗留的两条规则已按精确参数删除并在后续运行恢复基线。

## 9. 已知限制与风险

- 见 §1 非目标；Endpoint 的 ack 只增不减、按最高已见 end 前进，不是完整 TCP 接收窗口/重组；重复/乱序 payload 会重复交付（与上游 fake-TCP 一致），上层需自行处理。
- 窗口计算/增长仅与 KAT 固定向量一致；没有长时间/乱序/丢包下窗口行为验证。
- BPF 仅按目的端口收包；同机其他 TCP 噪音可能进入用户态后被解析/丢弃（E1 基线 ssh 流量被过滤掉；BPF 生效时无噪音）。不支持多本地地址/多端口复用（每 socket 固定一个本地端口）。
- `FakeTcpConnection.SendAsync` 不是真正异步 I/O；发送无队列/背压；接收 channel 满时 DropWrite（丢新 datagram），不通知对端重传。
- `Dial` 超时/取消/Dispose 的并发边界只做了基本逻辑，未做 Linux 上专门的竞态压力测试；RST 抑制规则依赖 iptables/nft 与 CAP_NET_ADMIN，若被强杀可能残留（见 §7）。
- RST 规则只处理 IPv4/TCP OUTPUT 且--sport 为本端端口；不处理 IPv6/INPUT 路径；nft 回退只验证过参数与模拟命令 runner，未在无 iptables 的真实 E1 上实测。
- Linux 以外 raw 传输未实现（PlatformNotSupported 是预期行为）；Windows 不在本轮。
- upstream 仅验证 C# client → upstream fake-TCP server → UDP echo 一个方向的 4 个尺寸（§8.3）；反向、多流、跨主机、E2、性能/吞吐/长稳均未测，L4/G2/G7/G8 未通过。
- 提交与工作树：开始时 HEAD=80215a8；Carrier `c507b8d`，FakeTcp 库/测试/KAT/E1 证据/framed harness 最终提交为 `88cfd13`（Carrier、FakeTcp 已加入 `TsubasaSharp.slnx`，测试 harness 不在解决方案）。E1 自环用较早发布包，framed 复测的发布包由最终清理后源码（提交为 `88cfd13`，含 harness DATA 封装）在本地构建；二者都不是 CI 产物。E1 自环与 framed 运行各自清理了临时文件和自有规则；最终直接只读检查见 M5 报告。`artifacts/m5/upstream-linux/tsubasa-server` 与 `benchmarks/tmp/m5/` 均被 .gitignore 忽略。

