# M7 DNS 基础库规范（wire codec / 缓存 / fake-IP / 策略 / 传输）

- 状态：库级实现与单元测试通过；**未接入 TUN、CLI、路由或 `SetupConfig.DnsPreferences`，不代表 M7 端到端完成**。
- 代码：`src/TsubasaSharp.Dns/`；测试：`tests/TsubasaSharp.Dns.Tests/`；命名空间：`TsubasaSharp.Dns`。
- 依赖：仅 BCL，无新 NuGet 包；`IsAotCompatible`/`IsTrimmable` 与 AOT/Trim analyzer 已启用，构建零警告。
- 未修改 `TsubasaSharp.slnx`、`Directory.Build.props`、`Directory.Packages.props`、`docs/PLAN.md` 或其他项目；解决方案入口由集成方添加。

## 1. 范围与安全不变量

本库对应 `docs/PLAN.md` §6.5 的纯库部分：DNS wire codec、TTL/负面缓存、fake-IP 分配器、与路由解耦的 DNS 策略解析器、解析流水线，以及 UDP/TCP/DoH/DoT 客户端。TUN 的 53 端口监听、包路由、flow 集成和配置接线不在本切片内。

核心不变量：

1. **Proxy 解析失败绝不回落 Direct。** 每个 transport 声明 `Tier`；`DnsResolver` 构造时校验 transport 列表的 Tier 是否与池匹配，不匹配直接抛 `ArgumentException`。Proxy 池耗尽返回 `Outcome.Failure` + `SERVFAIL`，并记录 `LastProxyDnsFailure`。
2. **fake-IP 命中不发任何上游查询。** 测试用 recording fake 断言 transport 调用数为 0。
3. **静态 hosts 优先于策略与 Block；IPv6 关闭时 AAAA 在任何 transport/hosts/策略之前返回非肯定空响应。**
4. **缓存/日志/分配器均有界。** 无后台定时器；过期条目惰性清理（lookup、写入时批次扫描、显式 `PurgeExpired`）。
5. **恶意 wire 数据只会得到 `DnsFormatException`/失败结果，不越界、不死循环。** 压缩指针必须指向前方字节，另有跳转次数上限。
6. **诊断不记录负载、客户端地址或任意异常文本。** 查询日志只保留时间、规范域名/QTYPE、结果与来源；代理失败详情使用固定文案。

## 2. Wire codec 与模型

`DnsCodec`（静态类）：

```csharp
public static DnsMessage Parse(ReadOnlySpan<byte> packet);
public static bool TryParse(ReadOnlySpan<byte> packet, out DnsMessage? message, out DnsFormatException? error);
public static byte[] Serialize(DnsMessage message);
```

- 支持 DNS header/question/RR 的解析与序列化；标志位 `IsResponse / OpCode / AuthoritativeAnswer / Truncated / RecursionDesired / RecursionAvailable / AuthenticatedData / CheckingDisabled / RCode`。
- RR 类型：A、AAAA、NS、CNAME、PTR、DNAME、MX、SOA、SRV、TXT（原始字节分块，含空分块与二进制）、OPT/EDNS0（UDP size、扩展 RCODE、版本、DO、任意 option 原始字节）。其余类型用 `RawRData` 原样保留并可 round-trip。
- `DnsMessage` 辅助：`FindOpt()`、`FullRCode`（OPT 扩展 RCODE 拼接）、`FirstAnswer(type)`、`AnswersOfType(type)`、`GetAddresses(type)`、`FindCnameTarget(name)`、`GetCnameChain(name, maxHops)`（遇重复即停）、`HasCnameLoop(name, maxHops)`、`MinimumAnswerTtl()`、`Copy()`、`CreateQuery(...)`、`CreateResponse(...)`。
- `DnsName`：大小写不敏感规范化（ASCII 小写 + 单个尾点）、解析/格式化、`\DDD`/`\x` 转义、长度上限（label 63、名称 255 wire bytes）、`MatchesSuffix`。
- 序列化使用确定性名称压缩（DNAME 与 SRV target 按 RFC 不压缩）；消息上限 65535 字节；超过 chunk 上限或缺失必需字段抛 `DnsFormatException`。
- 解析拒绝：头过短、计数所需最小字节不足、任意越界、尾随字节、保留 label 前缀、自指/前向/越界压缩指针、超过 255 字节或 127 label 的名称、已知类型的畸形 RDATA（A 非 4 字节、AAAA 非 16 字节、TXT 字符串越界、OPT owner 非根等）。
- `DnsFormatException.Error` 为 `DnsFormatError`，可带 `Offset`；`DnsCodec.TryParse` 对任意输入不抛异常。
- **限制**：不解释 DNSSEC 类型（如 RRSIG/DNSKEY/DS）、HTTPS/SVCB、CAA、NAPTR 等，它们作为未知 RR 原样保留；不验证 DNSSEC 签名；EDNS 仅基本字段/option 容器，不实现 Cookie、TSIG、EDE 语义；class 值可为任意 `DnsClass` 数值，只有 DNS 解析流水线限制为 IN。

## 3. TTL 缓存

`DnsCache`（线程安全，单锁），可注入单调毫秒时钟（默认 `Environment.TickCount64`）：

```csharp
public DnsCache(DnsCacheOptions? options = null, Func<long>? clock = null);
public bool TryGet(DnsCacheKey key, out DnsMessage message);
public bool TryStore(DnsCacheKey key, DnsMessage response);
public bool Remove(DnsCacheKey key);
public void Clear();
public int PurgeExpired();
public DnsCacheStatistics GetStatistics();
public int Count { get; }
// 均有 string name/type/class 便利重载；DnsCacheKey.Create(...) 规范化 qname。
```

- 键：规范化 qname（ASCII 大小写不敏感、带尾点）+ QTYPE + QCLASS，两者都参与区分。
- 选项：`MaxEntries=1024`、`MaxTtlSeconds=86400`、`MaxNegativeTtlSeconds=3600`、`Enabled=true`；`MaxEntries>=1`、`MaxTtlSeconds>0`；`MaxNegativeTtlSeconds=0` 等价于拒绝全部负面缓存。
- 正向：仅缓存 QR=1、非 TC、OpCode=Query、RCODE=NOERROR 且答案含 QTYPE 的响应；TTL 取**所有 answers 记录的最小 TTL**并受 `MaxTtlSeconds` 限制。
- 负面（RFC 2308）：RCODE=NXDOMAIN，或 NOERROR 但 answers 不含 QTYPE；必须能在 Authorities 找到 SOA；TTL = min(SOA 记录的 TTL, SOA MINIMUM)，受 `MaxNegativeTtlSeconds` 限制；无 SOA 的负面响应不缓存。
- 不缓存 SERVFAIL/REFUSED/FORMERR/其他 RCODE、TC 响应、查询/非 Query OpCode、TTL 为 0、无法计算 TTL、从 key 域名出发的 CNAME 环（`HasCnameLoop` 固定上限 32；`TryStore` 用 32 而非 resolver 的 `MaxCnameHops`）。
- 命中返回副本；所有非 OPT 记录的 TTL 减去自存储起的整秒数，并受条目剩余寿命限制；OPT 记录原样返回且不参与 TTL 计算。
- LRU：命中移到最新，写入放最新；超过 `MaxEntries` 时从最旧开始淘汰（已过期的淘汰记入 `Expirations`，否则记入 `Evictions`）。
- 过期条目在 lookup 时立即删除；`PurgeExpired()` 全量扫描；写入时每 64 次全量扫描、否则检查最旧 4 个；`Count` 在无人访问/清理时可能包含已过期条目，但条目总数永不超过 `MaxEntries`。
- 到期边界为 `now >= expiresAt`，时钟倒退（`now < storedAt`）按过期处理。统计：`Entries/Hits/Misses/Stores/Evictions/Expirations/Rejected`。
- 存入使用调用者给的 key，**不校验响应的 question 是否等于 key**；resolver 总是传对应 key。首次上游答案不经缓存改写（SOA TTL 保持上游原值），只有缓存命中才递减。

## 4. Fake-IP 分配器

`FakeIpAllocator`（线程安全，单锁；可注入毫秒时钟）：

```csharp
public FakeIpAllocator(FakeIpOptions? options = null, Func<long>? clockMilliseconds = null);
public FakeIpLease? TryAcquire(string domain);
public FakeIpLease Acquire(string domain); // 无可用项时抛 FakeIpCapacityException
public bool TryGetDomain(IPAddress address, out string domain);
public string? FindDomain(IPAddress address);
public bool TryGetAddress(string domain, out IPAddress address);
public FakeIpMappingInfo? GetMapping(string domain);
public int ReferenceCount(string domain);
public int PurgeExpired();
public void Clear();
```

- 选项：`Cidr=198.18.0.0/16`（RFC 2544 基准网段）、`ExcludedCidrs=[]`、`Ttl=5min`、`GracePeriod=30s`、`MaxEntries=4096`；`AnswerTtlSeconds = ceil(Ttl.TotalSeconds)`（至少 1）。
- IPv4 CIDR 解析（`Ipv4Cidr`）；前缀 <= /30 时排除网络地址与广播地址；/31 与 /32 按 RFC 3021 全部可用；`ExcludedCidrs` 支持 CIDR 或单个地址，扣除后无可用地址则构造失败。
- `Capacity = min(MaxEntries, UsableAddressCount)`；默认 `/16` 有 65534 个可用地址、容量 4096。
- 映射内域名规范化为 ASCII 小写、无尾点的非根 DNS 名。相同域在映射存活期间返回同一地址；`TryAcquire/Acquire` 引用计数 +1 并把 TTL 滑到 `now + Ttl`；`FakeIpLease.Dispose()` 只生效一次，释放到 0 时设 `GraceUntil = releaseTime + GracePeriod`。
- 有引用时永不过期/不被淘汰；引用为 0 后，条目在 `now < ExpiresAt` **或** `now < GraceUntil` 时仍存活（即活到 max(TTL 到期, grace 到期)，grace 不是额外叠加到 TTL 上）。过期/宽限后被 forward/reverse/Get/ReferenceCount/新 Acquire 惰性清理，或由 `PurgeExpired()` 清理。
- 容量已满：先清过期；仍满则淘汰**引用为 0**、`ExpiresAt` 最早、并列时分配序号最小的映射（确定性）；全部被引用则 `TryAcquire` 返回 null，`Acquire` 抛 `FakeIpCapacityException`，不会超容量。
- 地址按 CIDR 顺序使用轮转游标分配；`Clear()` 清空映射、反查表并重置游标；未释放的旧 lease 在 Clear 后变惰性（id 校验），不会影响同域新映射。
- 反向查找接受 IPv4 与 IPv4-mapped IPv6；正向查找/`ReferenceCount` 对非法域名安静返回未命中/0。
- **限制**：只分配 IPv4；全内存不持久化，重启全部丢失；没有后台回收定时器；resolver 应答 fake-IP 时只短暂 Acquire 后立即 Dispose，因此 resolver 本身不持有引用（`ReferenceCount` 为 0，映射靠 TTL/grace 存活）。需要连接期钉住映射的 flow 层必须自行持有 `FakeIpLease` 或重新 Acquire；没有使用时，连接可能映射过期。

## 5. DNS 策略（与路由解耦）

`DnsPolicy` 仅处理 DNS 的 `Block / Direct / Proxy`，不读取任何路由表或 flow 状态：

```csharp
public enum DnsPolicyAction { Block, Direct, Proxy }
public enum DnsPolicyMatch { Suffix, Exact, Wildcard }
public sealed record DnsPolicyRule(string Pattern, DnsPolicyAction Action, DnsType? Type = null, DnsPolicyMatch Match = DnsPolicyMatch.Suffix);
public DnsPolicy(IEnumerable<DnsPolicyRule> rules, DnsPolicyAction defaultAction = DnsPolicyAction.Proxy);
public DnsPolicyDecision Evaluate(string name, DnsType? type = null);
```

- 规则按提供顺序 first-match-wins；`Pattern` 校验为合法 DNS 名；`*.` 前缀只允许用于 `Wildcard`。
- `Suffix`（默认）匹配自身及所有子域；`Exact` 只匹配自身；`Wildcard` 匹配恰好一个额外 label（`a.example.test` 匹配 `*.example.test`，`b.a.example.test` 不匹配）。
- 大小写不敏感、尾点无关；`Type` 设定的规则只对同 QTYPE 生效（`Evaluate` 的 type 为 null 时类型规则不匹配）。
- 未匹配时用 `DefaultAction`（默认 Proxy，fail-closed，未知域名不会意外走 direct）。`Rules` 返回原始规则。
- 非法规则在 `DnsPolicy` 构造时抛参数异常；运行时 `Evaluate` 对非法查询名返回默认决策。

## 6. 解析流水线

`DnsResolver`（构造可注入 `DnsCache`、`FakeIpAllocator`、UTC 时钟 `Func<DateTimeOffset>`）：

```csharp
public DnsResolver(DnsResolverOptions options, DnsCache? cache = null, FakeIpAllocator? allocator = null, Func<DateTimeOffset>? utcNow = null);
public Task<DnsResolution> ResolveAsync(DnsMessage query, CancellationToken cancellationToken = default);
public Task<DnsResolution> ResolveAsync(DnsQuestion question, CancellationToken cancellationToken = default);
public Task<DnsResolution> ResolveAsync(string name, DnsType type, CancellationToken cancellationToken = default);
public DnsPolicy Policy { get; }
public DnsCache Cache { get; }
public FakeIpAllocator Allocator { get; }
public DnsResolverStatistics GetStatistics();
public IReadOnlyList<DnsQueryLogEntry> GetQueryLog();
public void ClearQueryLog();
public void Clear(); // 清 cache + fake-IP 映射，保留计数与日志
```

`DnsResolverOptions` 默认：`FakeIpEnabled=true`、`Ipv6Enabled=false`、`DefaultPolicyAction=Proxy`、`PolicyRules=[]`、`Hosts=[]`、`DirectTransports=[]`、`ProxyTransports=[]`、`HostTtlSeconds=60`、`MaxQueryLogEntries=256`、`BlockedRCode=Refused`、`MaxCnameHops=16`。校验：日志容量 0..1,000,000（0 关闭）、`MaxCnameHops` 1..64、`BlockedRCode` 仅 Refused/NXDOMAIN。

一次查询的确定性顺序：

1. `IsResponse` 或 OpCode 非 Query → NOTIMP，`Failure/Local`。问题数 ≠ 1 → FORMERR；非法 qname → FORMERR；class 非 IN → NOTIMP。均不调用 transport，不进入缓存。
2. `AAAA` 且 `Ipv6Enabled=false` → NOERROR 空响应，`Empty/Local`；不查 hosts/策略/transport。
3. 静态 hosts（构造时合并同名条目、去重、校验非根名与 IPv4/IPv6 地址）→ 匹配 A/AAAA 的地址合成肯定答案（TTL=`HostTtlSeconds`，AA=1），其他类型/地址族得到 NODATA；`Source=Hosts`；不调用 transport，不受 Block 影响。
4. 策略 `Block` → RCODE=`BlockedRCode`（默认 REFUSED；可设 NXDOMAIN），`Outcome.Blocked`、`Source.Blocked`、`IsFailure=true`；显式失败，不调用 transport。
5. 策略 `Proxy` + fake-IP 开启 + `A` → 分配器应答（`Source=FakeIp`），**零 transport 调用**；容量耗尽 → SERVFAIL，`Failure/FakeIp`，记录 `LastProxyDnsFailure`。
6. 策略 `Proxy` + fake-IP 开启 + `AAAA`（仅在 IPv6 开启时可到达）→ NOERROR 空响应，`Empty/FakeIp`，不走 transport，不回落 direct。
7. TTL 缓存按规范化 qname+QTYPE+QCLASS 命中 → 递减 TTL 的响应，`Source=Cache`，`CacheHits++`；NXDOMAIN 缓存命中返回 `Outcome.NameError`。
8. 上游：`Direct` → 只使用 `DirectTransports`；`Proxy` → 只使用 `ProxyTransports`。按列表顺序尝试；某 transport 返回后再次验证响应（QR/ID/OpCode/question 名/类型/class），跳过 TC 响应、非 NOERROR/NXDOMAIN 的 RCODE（SERVFAIL、REFUSED、FORMERR、NOTIMP 等）、含 CNAME 环的答案，并继续同层下一个 transport。超时、连接失败、I/O、协议错误、HTTP 状态错误、TLS 认证失败（以 `DnsTransportException` 或意外 `IOException` 形式到达时）也视为该 transport 失败，继续同层下一个；调用者取消时立刻向上传播 `OperationCanceledException`。
9. 某一 transport 成功：把响应适配到请求（保留答案/权威/附加 section，写入请求 ID/RD/CD、QR=1、RA=1、Questions=请求问题），尝试按缓存规则存入；`Source=Direct` 或 `Proxy`，`Outcome` 由 RCODE/answers 分类（NXDOMAIN → NameError；无答案 → Empty；否则 Success）。首次回答的 TTL 保持上游原值。
10. 该层全部失败或无 transport → 构造 SERVFAIL（保留请求 ID/问题），`Outcome.Failure`、`Source=Direct|Proxy`；proxy 层（以及上面 fake-IP 容量失败）更新 `LastProxyDnsFailure`。direct 失败不会设置 proxy 失败记录。

其他边界：

- 单问题流水线；多问题查询仅得到 FORMERR。原始 TUN 报文可由 `DnsCodec.TryParse` → `ResolveAsync(DnsMessage)` → `DnsCodec.Serialize(resolution.Response)` 处理；本库不含 TUN 服务端。
- 没有 query coalescing；并发相同问题各自解析（缓存/分配器线程安全）。
- 响应中若上游返回的 CNAME 环被拒：不算一次被接受答案，不缓存，尝试同层下一 transport；全部失败则 SERVFAIL。
- `DnsPolicy` 判定 Proxy 且 fake-IP 开启时，A 永远合成 fake-IP（即使规则本来期望真实解析）；需要真实解析的域名必须策略 Direct 或关 fake-IP（或改用非 A 记录/其他策略）。
- `DnsResolver.Clear()` 清空缓存与 fake-IP 映射；不清统计与查询日志（日志另用 `ClearQueryLog()`）。

### 结果、统计与查询日志

- `DnsQueryOutcome`: `Success`（有 answer）、`Empty`（非肯定空答案）、`NameError`（NXDOMAIN）、`Failure`（本地/传输失败）、`Blocked`。`DnsResolution.IsFailure` 对 `Failure` 与 `Blocked` 为 true。
- `DnsQuerySource`: `Hosts / FakeIp / Cache / Direct / Proxy / Blocked / Local`。
- `DnsResolverStatistics`：`Queries`（所有请求，含畸形/阻塞）、`CacheHits`、`Blocked`、`FakeIpAnswers`（仅合成 A 成功）、`HostAnswers`（hosts 分支，包括 hosts NODATA）、`DirectAnswers`/`ProxyAnswers`（上游被接受的结果，含其 NXDOMAIN/NODATA）、`EmptyAnswers`（Outcome.Empty 的次数）、`Failures`（仅 Outcome.Failure，**不含 Blocked**）、`LastProxyDnsFailure`。
- `LastProxyDnsFailure`：`Timestamp`（该次请求开始时的注入 UTC 时钟）、`Domain`、`Type`、`Transport`（最后一个尝试的 transport 名）、`Error`、`RCode`、`Detail`（固定安全文案）。fake-IP 容量失败时为 `Transport=null, Error=null, RCode=ServerFailure, Detail="fake-IP capacity exhausted"`。被接受的 NXDOMAIN 不是失败，不更新记录。
- `DnsQueryLogEntry`：`Timestamp, Domain, Type, Outcome, Source`。固定容量环形缓冲，`GetQueryLog()` 按时间从旧到新；容量 0 时不记录。Domain 通常为规范化域名；畸形请求可能保留原始 question 名（例如 `bad..name`），但绝不记录原始 wire 字节、客户端地址或 payload。
- 计数器与日志均线程安全；日志有界且 `ClearQueryLog` 可清空。

## 7. Transport 契约与实现

```csharp
public interface IDnsTransport {
    string Name { get; }
    DnsTransportTier Tier { get; }       // Direct | Proxy
    DnsTransportProtocol Protocol { get; } // Udp | Tcp | DnsOverHttp | DnsOverTls
    ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default);
}
public static class DnsTransportValidator { public static void EnsureValidResponse(DnsMessage query, DnsMessage response); }
public enum DnsTransportError { Timeout, ConnectionFailed, Io, Protocol, HttpStatus, TlsAuthentication }
```

- `DnsTransportValidator.EnsureValidResponse`：QR=1、ID/OpCode 相同、问题数量相同且逐个规范化名称+type+class 相同；否则抛 `DnsTransportException(Error.Protocol, ...)`。transport 把 DNS 的 SERVFAIL/NXDOMAIN 等 RCODE 当普通响应返回，不抛异常；由 resolver 判定是否可重试。
- `DnsTransportException`：`Error`、`HttpStatusCode?`、`InnerException`；消息是固定安全文案（可含 SocketError 名/HTTP 状态码），不包含 DNS 负载字节。调用者取消不是 transport 失败，`OperationCanceledException` 原样传播。
- 通用校验：`Timeout > 0 && <= 1 day`，`MaxAttempts` 1..16；`Name` 非空白。每次尝试使用独立 linked `CancellationTokenSource.CancelAfter(Timeout)`；每层重试都重新建立调用，总尝试次数有界。
- 默认值/校验汇总：

| transport | 默认 Timeout / Attempts | 其他默认 | 注入缝 |
|---|---|---|---|
| `UdpDnsTransport` | 3s / 2 | `MaxResponseBytes=4096`（12..65535）、`EdnsUdpSize=1232`（null 关闭）、`MaxDatagramsPerAttempt=8`（1..64）、`Tier=Direct`、`Name="udp"` | `Func<IDnsDatagramSocket>`；接口 `IDnsDatagramSocket` |
| `TcpDnsTransport` | 5s / 2 | `Tier=Direct`、`Name="tcp"` | `Func<IPEndPoint, CancellationToken, ValueTask<Stream>>` |
| `DohDnsTransport` | 5s / 2 | `MaxResponseBytes=65535`（12..65535）、`Tier=Proxy`、`Name="doh"`、`PinnedAddress=null` | `HttpMessageHandler`；`IDisposable` |
| `DotDnsTransport` | 5s / 2 | `Port=853`（1..65535）、`ServerName=null`（TLS 用 `Host`）、`PinnedAddress=null`、`Tier=Proxy`、`Name="dot"` | `Func<DotDnsTransportOptions, CancellationToken, ValueTask<Stream>>` |

### UDP

- 每次尝试新建 socket（默认 `SocketDnsDatagramSocket`，实际 `Socket` Dgram；接收缓冲不超过 `MaxResponseBytes`），发送序列化查询；若 `EdnsUdpSize` 非 null 且查询没有 OPT，则追加仅含 UDP size 的 OPT 后发送；否则原样发送（已有 OPT 不重复添加）。
- 只接受来源端点等于 `Server` 的数据报；其他来源的数据报忽略，同一次尝试最多读取 `MaxDatagramsPerAttempt` 个，用尽按超时报错并进入下一 attempt。
- 对来自 Server 的数据报按“本次实际发送的查询（含 OPT）”解析与校验；接收长度超出缓冲/负值视为 Protocol。返回的 TC 响应原样交给 resolver（resolver 可再尝试同层 TCP）。
- 重试：超时（含错误来源占满预算）、`OperationCanceledException`（自己的 timeout）、`SocketException`、`IOException`；协议错误/畸形 DNS 立即抛出，不重试。socket 每次 `Dispose`。

### TCP

- 每次尝试 `await using` 新 Stream，写入 2 字节大端长度前缀 + 消息、flush；读取 2 字节长度前缀和载荷（循环处理短读，最多 65535）。
- 长度 0 或 > 允许上限 → Protocol，不重试；前缀前 EOF 或帧体短读 → `Io`，可重试；载荷解析/响应校验失败 → Protocol，不重试。
- 重试：超时、`SocketException`、`IOException`（包括 factory 抛出的），以及 framing 定义的 Io 错误；每次尝试新 stream 并释放旧 stream。
- 默认连接器使用 `TcpClient` 连接 `Server`；默认不做 TLS。

### DoH

- Endpoint 必须是绝对 `https` URL；请求固定为 `POST`，`Content-Type: application/dns-message`，`Accept: application/dns-message`，body 为序列化查询。
- 只接受 HTTP 200；`Content-Type` 的媒体类型必须为 `application/dns-message`（允许大小写和 `; charset=...` 参数；缺失/错误即 Protocol）。响应体用 `ReadAsStreamAsync` 流式读取并硬限制 `MaxResponseBytes`（0 字节 → Protocol；超限 → Protocol，不继续读）。
- 重试：`429`、`500..599`、超时、`HttpRequestException`、`IOException`；其余 HTTP 状态（3xx/4xx）与协议/大小/内容类型/畸形 DNS 错误立即失败。所有尝试耗尽时抛最后一次可重试错误（例如 `Error=HttpStatus`, `HttpStatusCode` 为最后状态）。
- 构造 `HttpClient`（`Timeout=Infinite`，每个请求自行取消）；默认 handler：`SocketsHttpHandler { AllowAutoRedirect=false, UseCookies=false, AutomaticDecompression=None, ConnectTimeout=Timeout, PooledConnectionLifetime=2min }`。注入 handler 时由调用者拥有，transport 不 Dispose 它；`DohDnsTransport` 本身实现 `IDisposable` 释放 `HttpClient`。
- `PinnedAddress` 只被**默认 handler**使用：`ConnectCallback` 将 TCP 连到固定 IP（端口取 URL 端口），TLS SNI 与证书校验仍使用 URL host；注入的 handler 负责自己的连接/固定 IP 逻辑。

### DoT

- `Host` 必填（非空白）；`Port=853`；`ServerName`（非空白或 null）作为 TLS `TargetHost`，默认 `Host`；`PinnedAddress` 可选。
- 默认连接器：`TcpClient` 连 `PinnedAddress`（有则用）或 `Host`（否则 OS 解析），再 `SslStream` + `AuthenticateAsClientAsync(TargetHost=ServerName ?? Host)`，使用系统默认信任链与主机名校验；**没有关闭证书校验的选项**。`AuthenticationException` → `TlsAuthentication`，不重试。
- 在线路上使用 2 字节大端长度 framing（与 TCP 相同）；解析/校验/重试语义同 TCP。
- 注入的 `streamFactory` 必须返回**已建立且已完成所需 TLS/传输保护的 Stream**（库对注入 stream 只做 framing/写/flush/读，不会再次套 TLS）；默认 factory 才负责 TCP+TLS。该 seam 允许调用者把 DoT 跑在经过 carrier/受保护 socket 的 TLS 流上。

### 传输安全层级与 bootstrap 边界（重要）

- `Tier` 是**声明式标签**：resolver 只检查它是否与注册的池匹配，不验证 transport 实际如何连接。内置 UDP/TCP/DoH/DoT 的默认实现使用系统网络栈，**没有绑定物理出接口、没有绑定代理载体、没有防直连探测**。真实集成中，Proxy 池必须由调用者注入经隧道/载体保护的 transport（例如 `DohDnsTransport(..., handler)`、自定义 `IDnsTransport`、或 DoT/TCP 注入受保护 Stream/自定义 socket factory）；在这之前不要把默认实现的 Proxy 池当作带内泄漏保护。
- 没有内置 bootstrap DNS。`PinnedAddress` 是显式可选的固定地址接口，避免 DoH/DoT 上游主机名走 OS 解析；未指定 pin 时，默认 DoH handler/DoT 连接器用 OS resolver 解析其主机名。若 Proxy 池要避免 DNS bootstrap 泄漏，集成方必须给 DoH/DoT 设置 `PinnedAddress`（DoT 配 `ServerName`）或注入受保护的 handler/factory。库不声称解决了完整 bootstrap 解析。
- DoH `PinnedAddress` 只在默认 `SocketsHttpHandler` 的 ConnectCallback 生效；注入 handler 后该字段只是原样存在的选项，由 handler 自己实现固定连接。
- DoT `PinnedAddress` 只影响 TCP 连接地址；TLS 证书/SNI 仍用 `ServerName ?? Host`，因此证书校验保持有效。
- 没有任何真实 DoH/DoT 网络调用测试；loopback 真正 socket 测试只覆盖 UDP 与 TCP（默认 `SocketDnsDatagramSocket` 与 TCP 连接器，127.0.0.1 临时端口）。DoH/DoT 的 HTTP/TLS 流测试全部用注入 fake。默认 DoT TLS 连接器与 `PinnedAddress` 的端到端行为未验证。

## 8. 验证与测试覆盖

测试命令：`dotnet test tests/TsubasaSharp.Dns.Tests/TsubasaSharp.Dns.Tests.csproj -c Debug --nologo`，当前 **132 个用例全部通过**（0 失败、0 跳过），库与测试项目零警告构建。

文件与主要内容：

- `DnsCodecTests.cs`：手写 wire 向量（请求/带压缩指针响应）、所有支持 RR 类型 round-trip、未知类型/EDNS option 保留、TC、扩展 RCODE、CNAME 链/环辅助、压缩偏移、畸形包（越界/截断/尾随/保留 label/自指/前向/越界指针/超长名字/坏 RDATA）、1200 个确定性变异（成功解析 → 重序列化 → 再解析稳定）、500 个随机字节包 `TryParse` 不抛异常。
- `DnsCacheTests.cs`：键规范化与 type/class 分离、正/负面 TTL 与递减、边界到期、min TTL、上限截断、LRU、过期清理/Purge/陈旧写入扫描、RFC 2308（SOA minimum/TTL、无 SOA 不缓存、负面上限）、拒绝条件、Remove/Clear/Enabled、容量与并发有界（8 线程×250 写读）。
- `FakeIpAllocatorTests.cs`：默认范围/容量、顺序分配、稳定映射与引用、耗尽/确定性淘汰、不可淘汰 pinned、排除 CIDR、/31 /32、TTL/grace/引用语义、滑动 TTL、反查（含 IPv4-mapped）、Clear 后旧 lease 惰性、参数校验、并发引用计数与有界分配。
- `DnsPolicyTests.cs`：first-match、Suffix/Exact/Wildcard、类型约束、大小写/尾点、默认动作、非法规则。
- `DnsResolverTests.cs`：fake-IP 零 transport 泄漏、真实代理/直接解析与缓存、hosts 优先、IPv6 开关、策略阻断、Block 不查 transport、proxy 失败且 direct 可用时不回落、同层回退顺序、UDP TC 后转 TCP、缓存正/负面递减、CNAME 环拒绝、恶意/不支持查询、容量失败、并发 fake-IP、日志环形与 Clear/ClearQueryLog。
- `UdpDnsTransportTests.cs` / `StreamDnsTransportTests.cs` / `DohDnsTransportTests.cs`：注入 socket/stream/handler 验证请求 framing（UDP OPT 追加与已有 OPT 保留、TCP/DoT 2 字节长度前缀、DoH POST 方法与头/体）、分片读取、错误分类、同层/内部重试、超时、取消传播、响应校验（ID/QR/问题）、大小上限、选项校验。
- `LoopbackDnsTransportTests.cs`：真实 UDP/TCP 客户端 + 真实 `SocketDnsDatagramSocket`/TCP 默认连接器，对绑定 127.0.0.1 临时端口的测试服务器完成一次查询；不访问外部网络。

## 9. 未实现 / 集成方需补齐

- `TsubasaSharp.slnx` 入口未加（本切片禁止修改）；需加入 `src/TsubasaSharp.Dns/TsubasaSharp.Dns.csproj` 与 `tests/TsubasaSharp.Dns.Tests/TsubasaSharp.Dns.Tests.csproj`。
- 尚未实现 TUN 侧 UDP/TCP 53 监听与 DNS 报文收发、DNS dispatcher 服务端、DoH/DoT 服务端（仅客户端），也未接入 `SetupConfig` 的 `DnsPreferences`、`TUN` 路由、flow 生命周期和 CLI/UI。
- 生产用 Proxy-tier transport 必须由集成方注入受保护 socket/stream/handler（见 §7 边界）；默认 UDP/TCP/DoH/DoT 工厂没有绑定物理接口/载体。
- bootstrap 解析/固定 DNS 上游地址由调用者通过 `PinnedAddress` 或注入 handler/factory 负责；库不提供 bootstrap 解析器。
- fake-IP 引用计数需要 flow 层持有 `FakeIpLease`；resolver 只短暂取 lease。
- 未实现 DNS query coalescing、后台过期定时器、缓存持久化、serve-stale、预取、DNSSEC 验证、DNS-over-QUIC、EDNS Cookie/TSIG/EDE 语义。
- 多问题查询、非 IN class 被 resolver 明确拒绝（FORMERR/NOTIMP），未实现递归迭代解析（使用配置的上游）。
- 未对真实公网 DoH/DoT 端点、证书链或 `PinnedAddress` 做在线集成测试；DoH/DoT 错误路径与 framing 仅由注入 fake 覆盖。
