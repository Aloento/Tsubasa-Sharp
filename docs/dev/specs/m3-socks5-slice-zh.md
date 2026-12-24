# M3 第一切片：本地 SOCKS5 CONNECT 服务库设计（中文）

> 状态：库已实现并通过本机回环 Release 测试；随后由 lead 接入 CLI `socks5`/`relay` 子命令与 `TsubasaSharp.Streams` 并加入解决方案，端到端证据见 [M3 报告](../m3-report.md)（仅自研 TSMS/1 回环切片，非上游 streams，G3 未通过）。
> 协议依据：RFC 1928 的无认证协商与 CONNECT；RFC 1929 未实现。

## 1. 目标与边界

本切片提供可独立使用的 C# SOCKS5 服务库，位于 `src/TsubasaSharp.Socks5`，`net11.0`，只引用 BCL，并启用 AOT/trim 分析器。它只负责本地 TCP SOCKS5 入口：

- 接收客户端 TCP 连接，完成无认证（method `0x00`）协商。
- 只支持 `CONNECT`（command `0x01`）；`BIND`、`UDP ASSOCIATE` 及其他命令回复 `0x07`。
- 解析 IPv4、域名、IPv6 目标后，把 `Socks5Target` 交给注入的 `Socks5Connector` 建立出站连接。**目标域名的 DNS 解析完全由 connector 负责**，服务库本身不解析域名。
- CONNECT 成功后双向搬运字节，传播半关闭，并处理错误、取消与清理。

本切片不包含：用户/密码认证、BIND、UDP、TLS、连接数配额、空闲超时、限流，以及 CLI 接线。目标、connector 返回值及运行平台的合约见第 7 节。

## 2. 公共 API

命名空间：`TsubasaSharp.Socks5`（程序集 `TsubasaSharp.Socks5`）。

```csharp
public interface ISocks5Connection : IAsyncDisposable
{
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct);
    ValueTask CompleteWritesAsync(CancellationToken ct);
}

public sealed record Socks5Target(byte AddressType, string Host, int Port);

public delegate ValueTask<ISocks5Connection> Socks5Connector(Socks5Target target, CancellationToken ct);

public sealed class Socks5Server : IAsyncDisposable
{
    public Socks5Server(IPEndPoint listen, Socks5Connector connector, Action<string>? log = null);
    public TimeSpan HandshakeTimeout { get; init; } // 默认 30 秒
    public IPEndPoint BoundEndPoint { get; }
    public Task StartAsync(CancellationToken ct = default);
    public ValueTask DisposeAsync();
}

public sealed class TcpSocks5Connection : ISocks5Connection
{
    public TcpSocks5Connection(TcpClient client);
    public TcpSocks5Connection(Socket socket);
    public static ValueTask<ISocks5Connection> ConnectAsync(Socks5Target target, CancellationToken ct = default);
    // 另实现 ISocks5Connection 的 ReadAsync / WriteAsync / CompleteWritesAsync / DisposeAsync
}
```

语义要点：

- `Socks5Target.AddressType`：`1` = IPv4，`3` = 域名，`4` = IPv6。IP 类型的 `Host` 通过 `IPAddress.ToString()` 规范化（例如 `2001:db8::1`）；域名类型的 `Host` 是原样解码的 UTF-8 字符串（不做 IDNA、大小写或 DNS 语法规范化）。
- `Socks5Server` 构造函数立即创建并 `Bind` TCP socket，因此端口为 `0` 时 `BoundEndPoint` 在 `StartAsync` 之前就已给出内核分配的临时端口。构造函数不调用 `Listen`。
- `StartAsync` 只允许调用一次（即使此后外部生命周期 token 被取消，也不能在同一实例上重启）。`ct` 是**生命周期/停止 token**：取消它会关闭监听、取消正在握手或转发的连接。
- `DisposeAsync` 可重复调用且并发安全；完成后释放监听 socket、等待接受循环与已追踪连接任务结束。重复调用返回同一完成状态。
- `HandshakeTimeout` 是从接受到成功 CONNECT 应答写完的最大时长（包括 greeting、request、connector 调用）；默认 30 秒。必须在 `StartAsync` 时通过验证：正值且不超过 4,294,967,294 毫秒，否则抛出 `ArgumentOutOfRangeException`。
- `TcpSocks5Connection.ConnectAsync` 可直接作为 `Socks5Connector` 使用，作为“在 connector 内解析域名并建立真实 TCP 连接”的便利实现。

## 3. 线协议与状态机

所有多字节协议字段按 RFC 1928 网络字节序（大端）读取。握手阶段使用 `ReadExactAsync` 循环读取精确字节数；底层返回 0（EOF）时抛出 `EndOfStreamException`，随后关闭连接且不发送应答。

### 3.1 方法协商

```
客户端 -> 服务端: VER(1)=0x05 | NMETHODS(1) | METHODS(NMETHODS)
```

| 条件 | 服务端行为 |
|---|---|
| `VER != 0x05`、`NMETHODS == 0` 或读取中途 EOF | 直接关闭，无字节回复 |
| `METHODS` 中至少一个 `0x00` | 回复 `05 00`，进入请求阶段 |
| `METHODS` 中没有 `0x00` | 回复 `05 FF`，随后关闭（不调用 connector） |

`NMETHODS` 的范围是 1..255；`METHODS` 数组只按该计数分配并精确读满，最大 255 字节。`05 FF` 拒绝路径会半关闭写方向并短暂排空（有界，见 5.4），让客户端能完整读到拒绝字节。

### 3.2 CONNECT 请求

```
客户端 -> 服务端: VER(1)=0x05 | CMD(1) | RSV(1)=0x00 | ATYP(1) | DST.ADDR | DST.PORT(2)
```

| ATYP | DST.ADDR 读取与处理 |
|---|---|
| `0x01` | 4 字节；规范化为 IPv4 字符串 |
| `0x03` | 1 字节长度 `L`，随后 `L` 字节；`L` 必须为 1..255；拒绝包含 `0x00` 或不是严格 UTF-8 的内容；成功时按原始 UTF-8 解码 |
| `0x04` | 16 字节；规范化为 IPv6 字符串 |
| 其他 | 回复 `0x08`（Address type not supported），关闭 |

读取目标后统一读取 2 字节端口并解析为无符号大端 16 位整数。处理顺序如下：

1. 请求头 `VER != 5` 或 `RSV != 0`：视为畸形，直接关闭，无回复。
2. 无效 `ATYP`：回复 `0x08`，不调用 connector。
3. 域名长度 0、含 NUL、非法 UTF-8：回复 `0x01`（general failure），不调用 connector。
4. `CMD != 1`（包括 BIND `0x02`、UDP ASSOCIATE `0x03`）：回复 `0x07`（command not supported），不调用 connector。注意命令检查发生在目标语法解析之后：若 `ATYP` 非法仍回复 `0x08`；目标结构完整但命令不支持才回复 `0x07`。
5. 端口为 `0`：回复 `0x01`，不调用 connector。
6. 调用 `Socks5Connector(target, setupToken)` 建立出站连接。

成功时发送固定 10 字节应答：

```
VER=0x05 | REP=0x00 | RSV=0x00 | ATYP=0x01 | BND.ADDR=0.0.0.0 | BND.PORT=0x0000
```

所有失败应答也采用 10 字节格式：`05 <REP> 00 01 00 00 00 00 00 00`。应答后关闭（拒绝路径有短暂排空）。请求畸形/截断时不会发送应答。

### 3.3 connector 异常到 REP 的映射

| connector 抛出的异常 | SOCKS5 REP |
|---|---|
| `SocketException(ConnectionRefused)` | `0x05` connection refused |
| `SocketException(NetworkUnreachable)` | `0x03` network unreachable |
| `SocketException(HostUnreachable)` 或 `SocketException(HostNotFound)` | `0x04` host unreachable |
| `SocketException(TimedOut)` | `0x06` TTL expired |
| 其他 `SocketException` 或其他异常 | `0x01` general failure |

- 服务端生命周期 token 或握手超时 token 触发的 `OperationCanceledException`：**不回复**，关闭客户端。
- connector 在未取消的上下文中自行抛出的 `OperationCanceledException` 不满足上述静默关闭条件，按其他异常回复 `0x01`。
- connector 返回 `null` 是防御性处理：记录日志并回复 `0x01`。

## 4. connector 与 DNS 边界

`Socks5Connector` 接收已解析的 `Socks5Target` 和取消 token，返回一个已连接的 `ISocks5Connection`。契约：

- 每次 CONNECT 调用返回一条独立的连接（或抛异常）；返回的连接归 `Socks5Server` 所有并在转发结束/失败后由服务器 `DisposeAsync`。
- connector 必须遵守取消 token；握手超时或服务器关闭时会取消该 token。
- 域名目标的 DNS 解析由 connector 完成，服务器只传递字符串。测试用 `example.invalid` 加假 connector 收到成功应答，证明服务器没有在本地解析域名（否则会得到 `0x04`）。

`TcpSocks5Connection.ConnectAsync` 是本库提供的真实 connector：

- `AddressType=1/4`：校验 `Host` 能被解析且地址族与 ATYP 一致，然后连接对应 IP。
- `AddressType=3`：校验非空且不含 NUL，调用 `TcpClient.ConnectAsync(host, port, ct)`，因此域名解析发生在此 connector 中（即“在出口解析”）。
- 端口必须在 1..65535；构造的 `TcpClient` 设置 `NoDelay = true`；任何失败都会释放 `TcpClient`。
- 注意：`ConnectAsync` 是独立可调用的便利方法，它自己校验目标并在出错时抛异常，不负责把异常翻译为 SOCKS5 应答；翻译由服务器在 CONNECT 路径上完成。

`TcpSocks5Connection` 包装已有 `TcpClient` 或 `Socket` 时拥有并负责释放它。读取使用 `Socket.ReceiveAsync`；写入循环调用 `SendAsync` 直到整段缓冲区写满；`CompleteWritesAsync` 幂等地调用 `Shutdown(SocketShutdown.Send)`（已关闭/已重置时忽略 `SocketException`/`ObjectDisposedException`）；`DisposeAsync` 幂等并释放底层 socket/TcpClient。

## 5. 转发、半关闭与清理

### 5.1 两个方向的泵

CONNECT 成功应答写出后，每个连接启动两个并发泵：

- `client -> remote`：从客户端 socket 读，写入 connector 返回的连接。
- `remote -> client`：从 connector 返回的连接读，写入客户端 socket。

每个方向每次读取使用从 `ArrayPool<byte>.Shared` 租用的 16 KiB 缓冲区，并明确限制传给 `ReadAsync` 的 `Memory<byte>` 长度为 16 KiB；读到多少就只写出多少。每个连接同时最多持有 2 个 16 KiB 泵缓冲区（实际租用数组可能更大，但可读/可写逻辑长度仍为 16 KiB；返回池时清空）。协议阶段只有 2–255 字节量级的小数组，没有无界缓冲。

### 5.2 半关闭传播

- 客户端方向的读取返回 `0`（EOF）：调用 `remote.CompleteWritesAsync`，让出站连接知道“源端不会再发数据”，但保持反向读取。
- 远端连接读取返回 `0`：调用客户端连接的 `CompleteWritesAsync`。`TcpSocks5Connection` 在这里执行 `Shutdown(SocketShutdown.Send)`，只关闭客户端 socket 的写半边，客户端仍可读到远端已发送的全部数据随后收到 EOF。
- 两个方向都完成后 `RelayAsync` 才返回；随后 `finally` 释放远端连接，`await using` 释放客户端 socket。**任一方向没有结束时不会提前释放另一方向。**

### 5.3 错误/复位中止

共享一个 linked `CancellationTokenSource`（`abortCts`）连接生命周期 token。任一方向读/写抛异常时，该泵取消 `abortCts`，另一泵正在进行的 socket 操作随之取消；`Task.WhenAll` 等待两个泵都结束后异常从转发层传出。外层处理循环按类别捕获异常并记录日志（若服务未在关闭），不向客户端发送第二次应答；`finally` 释放远端连接，客户端 socket 在被追踪的连接任务结束时释放。没有游离的泵任务。

### 5.4 拒绝应答的短暂排空

发送错误应答（`05 FF` 或非零 REP 的 10 字节应答）后，服务端：

1. `CompleteWritesAsync` 半关闭写方向；
2. 在一个最长 250 ms 的独立 timeout 内读取并丢弃客户端后续尾部字节（典型情况是目标地址/端口尚未被解析器读取的后半段）；
3. 超时、EOF 或连接错误后结束并释放 socket。

这样客户端不会因服务端带着未读入站数据关闭 socket 而收到 RST、导致读不到错误应答；同时即使恶意客户端持续发送，排空也由 250 ms 截止时间和单次 256 字节局部缓冲区严格有界，不会无界缓存或挂住清理。

## 6. 服务器生命周期与并发

- 构造函数：创建 TCP socket，`Bind(listen)`，保存 `(IPEndPoint)LocalEndPoint` 快照；绑定失败会释放 socket 并抛出原始异常。
- `StartAsync`：验证 `HandshakeTimeout` 和已启动/已释放状态后调用 `Listen(512)`，创建连接外部 `ct` 与内部 dispose token 的 linked CTS，启动 `AcceptLoopAsync`。
- 接受循环并发处理每个客户端：每个 accepted socket 通过 `HandleClientAsync` 立即独立运行，不阻塞接受下一个连接；连接任务放入受锁保护的 `HashSet<Task>`，完成后的 continuation 将其移除。
- 对 `ConnectionReset`、`NetworkReset`、`OperationAborted`、`Interrupted` 等可恢复 accept `SocketException` 记录日志、等待 50 ms 后重试；监听关闭导致的异常直接退出。
- 所有客户端协议/转发异常按 `IOException`、`SocketException`、`ObjectDisposedException`、`OperationCanceledException` 或兜底 `Exception` 捕获，单个坏客户端不会逃逸到进程或接受循环。用户传入的 `Action<string>` 日志回调自身抛异常也会被吞掉，日志失败不影响服务。
- `DisposeAsync`：幂等地 Cancel 内部 CTS（linked token 会取消全部连接并触发监听关闭）、关闭监听 socket、等待接受循环结束，再等待快照中的所有连接任务结束，最后释放 CTS。并发调用者共享同一完成状态。
- `StartAsync` 传入的 `ct` 被取消时会触发注册回调关闭监听，正在握手的客户端被取消关闭；之后调用 `DisposeAsync` 会等待并完成清理。

## 7. 测试与证据

测试项目：`tests/TsubasaSharp.Socks5.Tests/TsubasaSharp.Socks5.Tests.csproj`（xunit 2.9.3，central package versions，无 `Version` 属性；`IsTestProject=true`、`IsPackable=false`）。

最终 Release 测试命令：

```powershell
dotnet test tests/TsubasaSharp.Socks5.Tests/TsubasaSharp.Socks5.Tests.csproj -c Release
```

环境：Windows，PowerShell 7，`%USERPROFILE%/.dotnet/dotnet.exe`，`DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`。构建启用了仓库统一的 `TreatWarningsAsErrors=true`、nullable、implicit usings、C# 15 与 AOT/trim 分析器。

结果：首次运行 **失败 0，通过 44，跳过 0，总计 44**；随后连续 3 次 `--no-build` 重跑以及 1 次生成 TRX 的运行均为 44/44 通过（共 5 次连续 Release 运行，约 6 秒/次）。TRX 证据位于 `tests/TsubasaSharp.Socks5.Tests/TestResults/m3-socks5-release.trx`（`TestResults/` 被 `.gitignore` 忽略）。测试只使用本机回环 `127.0.0.1:0` 临时端口、真实 loopback TCP 与受控的假 connector/假连接，不访问外网。

覆盖矩阵：

| 测试文件 | 覆盖内容 |
|---|---|
| `GreetingTests.cs` | 多方法中选中 `0x00`；255 个方法中 `0x00` 在最后；无 `0x00` 返回 `05 FF` 并关闭；错误版本/零方法数/截断 greeting 无应答关闭且服务器继续可用；静默客户端握手超时关闭 |
| `ConnectRequestTests.cs` | IPv4、`example.invalid` 域名（假 connector 成功，证明未本地解析）、IPv6 规范化、UTF-8 域名、255 字节最大域名；BIND/UDP 返回 `0x07`；非法 ATYP 返回 `0x08`；空域名、NUL 域名、非法 UTF-8、端口 0 返回 `0x01`；错误版本/RSV/截断请求关闭且服务器继续可用；connector 各 `SocketError` 映射、其他异常与 null 返回映射；connector 被握手超时取消且不发送应答 |
| `RelayTests.cs` | 真实 TCP echo 经 `TcpSocks5Connection.ConnectAsync` 往返 384 KiB（双向完整透传，超过 256 KiB 要求）；半关闭：客户端发 32 KiB 后 `Shutdown(Send)`，远端通过 `CompleteWritesAsync` 看到 EOF，再发送 64 KiB 应答并关闭，客户端收满全部应答并见 EOF；客户端 RST 中断后远端连接被释放且服务器继续服务；16 个并发客户端各自经 echo 往返 48 KiB |
| `LifecycleTests.cs` | 默认 `HandshakeTimeout` 为 30 秒；`DisposeAsync` 幂等/并发调用、关闭空闲客户端、停止监听（新连接被拒绝）、释放后 `StartAsync` 抛 `ObjectDisposedException`；`StartAsync` token 取消停止监听并关闭在途连接；释放时中止活跃转发并只释放远端一次；等待 connector 时释放：connector 被取消、客户端无应答关闭且 `DisposeAsync` 完成 |
| `TcpSocks5ConnectionTests.cs` | 便利 connector 对端口 0、非法 ATYP、地址族不匹配、域名含 NUL 的参数校验 |

辅助设施（`TestSupport.cs`）包括：裸 SOCKS5 wire 请求构造器与应答解析器、`Socks5TestClient`、`TestServer`、记录目标的 `RecordingConnector`、通过 `CompleteWritesAsync` 让 `ReadAsync` 返回 EOF 的 `TestRemoteConnection`、真实 TCP `EchoTarget`、以及必须等客户端 EOF 才释放应答的 `HalfCloseTarget`。每项异步等待均带取消/超时（常规 30 秒，并发测试 60 秒，握手超时测试使用 2 秒设定），以避免 Windows 调度差异导致的悬挂。

`bin/`、`obj/`、`TestResults/` 均在仓库 `.gitignore` 内；本切片没有修改解决方案文件，也没有 git commit/push。

## 8. 限制与未覆盖面

- **协议子集**：仅无认证 `0x00` 与 `CONNECT`。`BIND`/`UDP ASSOCIATE` 固定回复 `0x07`；不支持 RFC 1929 用户名/密码认证、GSSAPI 或任何其他认证方式；版本不是 5 的客户端不会得到回复而是直接关闭。
- **没有接入**：本库尚未接入 `TsubasaSharp.Cli` / Streams / slnx（按任务写入范围，由 lead 集成）；没有与外部 SOCKS5 客户端或 M3 proxy harness 的互操作结果，当前证据仅为本机回环单元/集成测试。
- **取消合约依赖**：`DisposeAsync` 按设计等待所有已追踪的连接任务及两向泵任务。若调用者提供的 connector 或自定义 `ISocks5Connection` 忽略 `CancellationToken`、或在取消后永不结束读写/连接尝试，`DisposeAsync` 可能一直等待；库无法强杀不遵守合约的第三方异步操作。内置 `TcpSocks5Connection` 的读写/连接/释放均使用取消 token 并释放 socket。
- **无解析/规范化职责**：服务器不验证域名的 DNS 语法、IDNA 或标签长度，只拒绝空、NUL、非 UTF-8；域名字符串原样交给 connector。默认 `TcpSocks5Connection.ConnectAsync` 在 connector 侧用平台解析器解析域名；本次单元测试没有真正做外网 DNS 查询，`example.invalid` 的成功只证明服务器未在本地解析。
- **BND 地址固定**：成功应答固定为 `0.0.0.0:0`（按本切片要求），不是 connector 实际本地绑定地址；不向上层暴露 BND.ENDPOINT。
- **资源策略**：每个连接两个 16 KiB 泵缓冲区；但服务器没有最大并发连接数、每 IP 配额、速率限制、relay 空闲超时或总流量上限。取消与错误会清理，但恶意客户端可占住大量连接直到操作系统资源耗尽或外部取消；部署时应自行限制。
- **明文与暴露面**：SOCKS5 流量不加密、不认证，任何能连上监听端点的人都能借 connector 访问其可达目标。调用方应将 `IPEndPoint` 绑定到回环地址或受控接口，并在 connector 内实施出口访问控制；本库不提供这些策略。
- **日志**：日志仅通过同步 `Action<string>` 回调发出英文文本（不含完整目标，只记录异常类型/SocketError 等）；没有结构化日志/ILogger 抽象。若日志回调长时间阻塞，会阻塞对应连接任务或接受循环。
- **平台**：在 Windows / .NET 11 Release 下验证；半关闭依赖平台的 `Shutdown(SocketShutdown.Send)` 语义。尚未在其他 OS 或发布 AOT 产物上单独测试，尽管项目启用了 AOT/trim 分析器且仅用 BCL。
- **生命周期形态**：一个 `Socks5Server` 实例只能 `StartAsync` 一次；外部生命周期 token 取消后不可重启，需要新建实例；`BoundEndPoint` 在释放后仍可读取原快照。

## 9. 文件清单

服务库（`src/TsubasaSharp.Socks5/`）：`TsubasaSharp.Socks5.csproj`、`ISocks5Connection.cs`、`Socks5Target.cs`、`Socks5Protocol.cs`（internal 解析与映射）、`Socks5Server.cs`、`TcpSocks5Connection.cs`。

测试（`tests/TsubasaSharp.Socks5.Tests/`）：`TsubasaSharp.Socks5.Tests.csproj`、`GlobalUsings.cs`、`TestSupport.cs`、`TestAssertions.cs`、`GreetingTests.cs`、`ConnectRequestTests.cs`、`RelayTests.cs`、`LifecycleTests.cs`、`TcpSocks5ConnectionTests.cs`。

本文档：`docs/dev/specs/m3-socks5-slice-zh.md`。
