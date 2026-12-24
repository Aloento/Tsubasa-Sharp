# M6 首个客户端核心切片规范（Profile / 持久化 / 控制状态）

> 这是 M6 的首个纯托管核心切片，**不是完整 M6，不代表 G14、G1、G4 或其他任何门禁通过**。本切片新增独立的 `TsubasaSharp.Client.Core` 库及测试项目；不包含 UI、引擎接线、系统代理或真实凭据读取。解决方案与应用程序的集成由主任务另行完成。

## 1. 范围

新增路径：

- `src/TsubasaSharp.Client.Core/**`：纯托管、无 UI / 网络依赖的客户端核心。
- `tests/TsubasaSharp.Client.Core.Tests/**`：xunit 单元测试。
- 本规范与[证据文档](../evidence/m6-client-core-slice.md)。

本切片提供四项可独立运行和测试的能力：

1. `ClientProfile`：严格的本地连接配置模型与两个命名预设。
2. `ProfileStore`：版本化、严格校验、原子发布的本地 JSON 持久化。
3. `ClientControlModel`：无 UI 依赖、线程安全的连接状态快照。
4. `ShellNavigationModel`：五个顶层页面的本地导航枚举和当前页状态。

项目沿用仓库 `Directory.Build.props` 的 `net11.0`、C# 15、`Nullable=enable`、`ImplicitUsings=enable`、`TreatWarningsAsErrors=true`。核心项目启用 `IsAotCompatible=true`（启用对应分析器；本切片未做 NativeAOT 发布或性能测试）。没有新增运行时包依赖；测试只引用中央包管理已有的 xunit 2.9.3、xunit.runner.visualstudio 3.1.5、Microsoft.NET.Test.Sdk 18.13.0。

## 2. `ClientProfile`：配置与命名预设

命名空间 `TsubasaSharp.Client.Core`。`ClientProfile` 是 `sealed record`，属性均为 `required init`，因此调用方必须填齐，实例构造后不可变；配置里**没有密码 / 密钥字段**。字段名（参数名）与 JSON 名如下：

| 属性 | JSON 名 | 类型 | 校验规则 |
|---|---|---|---|
| `Name` | `name` | `string` | 非空、长度 ≤ 64、本身不含首尾空白、无控制字符（不自动 trim） |
| `ServerHost` | `serverHost` | `string` | 非空、无空白或控制字符；不解析 DNS / IP，也不探测可达性 |
| `ServerPort` | `serverPort` | `int` | 1..65535 |
| `PasswordEnvironmentVariable` | `passwordEnvironmentVariable` | `string` | 仅变量名，匹配 `[A-Z][A-Z0-9_]{0,127}`（最长 128） |
| `FecGeneration` | `fecGeneration` | `int` | 1..256 |
| `FecRepairs` | `fecRepairs` | `int` | 0..256 |
| `Harq` | `harq` | `bool` | `true` 时要求 `FecRepairs > 0`（违规抛出的 `Field` 是 `FecRepairs`） |
| `Reorder` | `reorder` | `bool` | 仅布尔值；本切片不附加组合约束 |
| `ObfsPrefix` | `obfsPrefix` | `ObfsPrefix` | `Off` / `Tls` / `Random`，JSON 必须是字符串 `"off"` / `"tls"` / `"random"` |

`ObfsPrefix` 是枚举，用专用转换器仅接受上述小写字符串；枚举数字、未知字符串、大小写变体在持久化读取时都是格式错误。`ClientProfile` 带 `JsonUnmappedMemberHandling(Disallow)`，未知 JSON 成员（包括任何 `password` 字段）被拒绝。

`ClientProfile.Validate()` 是无副作用的显式校验，按上表顺序发现首个无效字段时抛 `ClientProfileValidationException`（继承 `ArgumentException`，`Field` 为属性名，`ParamName` 同值）。构造对象本身不会自动校验；直接构造或 `with` 产生的无效对象不能用于保存、加载返回或控制模型方法——这些入口都会调用 `Validate()`。直接把 JSON 反序列化为 `ClientProfile` 也不会自动校验；只有 `ProfileStore.Load`、`ProfileStore.Save` 与控制模型的 profile 入口会调用 `Validate()`，上层应只接受经这些入口校验的对象。

`ServerHost` 只做语法约束，因此 IPv4、IPv6 字面量等非空白字符串可通过；本切片不规范化端点，也不判断它是否应该带方括号。

### 2.1 命名预设

| 属性 | `DefaultChinaLossy` | `Basic` |
|---|---|---|
| `Name` | `china-lossy-v1` | `basic-v1` |
| `ServerHost` / `ServerPort` | `127.0.0.1` / `443` | `127.0.0.1` / `443` |
| `PasswordEnvironmentVariable` | `TSUBASA_PASSWORD` | `TSUBASA_PASSWORD` |
| `FecGeneration` / `FecRepairs` | `16` / `8` | `16` / `0` |
| `Harq` | `false` | `false` |
| `Reorder` | `false` | `false` |
| `ObfsPrefix` | `Off` | `Off` |

`DefaultChinaLossy` 是**未自动启用、未验证为全局最优的候选配置**，字段对应 v19 唯一胜出的高丢包 CN–NL 配置：`--fec --fec-gen 16 --fec-repairs 8`，不开 HARQ，未启用重排或混淆。v19 报告该链路三轮中位 goodput 为 Sharp 2.7353 Mbit/s、上游 2.6239 Mbit/s（104.25%），但 RTT p50 为 218.57 vs 194.65 ms、客户端 CPU 为 1.22 vs 0.91 s，均更差；同一报告其余高丢包链路及 E1–E2 未全部达标，G1/G4 均未通过。依据见 [v19 公网实测报告](../benchmarks/public-links-v19-zh.md)。因此：

- 该预设只是**高丢包中国路径的实测候选**，不能外推为所有中国路径都适用，不能当作无损链路预设，也不声称全局最优或性能验收通过。
- 本切片没有重测网络性能，也不根据链路丢包自动选择预设。v19 的旧 CLI 配置只提供候选字段，不代表新客户端引擎已经消费这些字段或能复现吞吐。
- `Basic` 只是无 FEC 修复包的基础对照配置，不是另一个由本切片测得的性能结论。

## 3. `ProfileStore`：严格版本化持久化

```csharp
var store = new ProfileStore(path);       // path 由调用方提供
store.Save(profile);                      // 默认 overwrite: false
ClientProfile loaded = store.Load();      // 未找到/损坏/不支持时抛 ProfileStoreException
```

`FilePath` 是 `Path.GetFullPath` 后的规范路径；空白 `path` 在构造时报参数错误。调用方拥有路径和文件权限；本切片不做目录扫描、自动修复、备份或迁移。

### 3.1 信封和版本

`Schema = "tsubasa-sharp.client-profile"`、`CurrentVersion = 1`、`MaxDocumentBytes = 16384`。系统保存的 UTF-8（无 BOM）文档形如：

```json
{
  "schema": "tsubasa-sharp.client-profile",
  "version": 1,
  "profile": {
    "name": "china-lossy-v1",
    "serverHost": "127.0.0.1",
    "serverPort": 443,
    "passwordEnvironmentVariable": "TSUBASA_PASSWORD",
    "fecGeneration": 16,
    "fecRepairs": 8,
    "harq": false,
    "reorder": false,
    "obfsPrefix": "off"
  }
}
```

保存时字段顺序、缩进和末尾换行由序列化器确定；读取不要求字段顺序或缩进，但必须是严格 RFC 8259 JSON（拒绝注释、尾随逗号等）。信封必须恰好包含一次 `schema`、`version`、`profile`，`profile` 必须恰好包含上表九个字段（不允许多余、缺失或重复成员，键区分大小写）。

`Load()` 用 `JsonDocument` 先验证信封形状、重复键、schema 与整数版本，再用 System.Text.Json **源生成**的上下文反序列化 `ClientProfileDocument`，最后调用 `ClientProfile.Validate()`。反序列化没有运行时反射回退；源生成上下文和文档模型是 `internal`，公开门面只有 `ProfileStore` / `ClientProfile`。本项目通过 `IsAotCompatible` 的构建分析器，但没有 NativeAOT 成品验证。

### 3.2 失败分类

所有预期失败都以 `ProfileStoreException` 抛出，调用方用 `Error` 分支处理，消息供诊断，`InnerException` 保留底层原因：

| `ProfileStoreError` | 触发条件 |
|---|---|
| `NotFound` | 文件不存在（含目录不存在或读取时消失） |
| `DocumentTooLarge` | 文件长度或实际读取字节数 > 16384 |
| `InvalidJson` | JSON 语法错误、非 JSON 文本、多个顶层值等解析失败 |
| `InvalidFormat` | 信封形状/类型错误、重复或多余成员、字段缺失、JSON 值可解析但字段类型或枚举值不合法 |
| `UnsupportedSchema` | `schema` 是字符串但不等于本 schema |
| `UnsupportedVersion` | `version` 是整数但不等于 1 |
| `InvalidProfile` | 结构可读且版本受支持，但 `ClientProfile.Validate()` 失败（内层为 `ClientProfileValidationException`） |
| `AlreadyExists` | `Save(..., overwrite: false)` 发现目标文件已存在（含检查后、移动前被并发创建的竞态） |
| `IoFailure` | 其他读写、建目录、替换失败或不受支持的文件操作 |

当前没有 v0 读取或 v2 迁移：其他版本明确返回 `UnsupportedVersion`，不会猜测字段。`Load()` 从不写入文件；损坏或不支持的文件会原样保留。

### 3.3 保存和不覆盖保证

`Save(ClientProfile profile, bool overwrite = false)` 的顺序：

1. 校验参数和 `profile.Validate()`；生成信封并检查序列化字节数 ≤ 16384。此阶段失败不触碰文件系统。
2. 默认 `overwrite=false`：目标已存在就抛 `AlreadyExists`，无论旧文件有效、损坏还是其他内容都不覆盖。并发下若目标在检查后出现，`File.Move(..., overwrite: false)` 的失败映射为 `AlreadyExists`。
3. 必要时创建父目录；在**目标同目录**用随机名字 `.目标名.<guid>.tmp` 以 `CreateNew` 新建临时文件，写入全部字节，`Flush(flushToDisk: true)` 后关闭。
4. 仅用一次 `File.Move(tempPath, FilePath, overwrite)` 发布目标。成功前读取者看到旧目标（或默认模式下目标不存在），不会看到写入一半的文件。任何可归类为 I/O 的失败会尽力删除临时文件，再抛 `IoFailure` / `AlreadyExists`；失败清理本身也失败时仍保留原始异常给调用方。
5. `overwrite: true` 是**显式替换**，允许直接替换已有有效或无效文件；它不是默认行为。试图保留无效旧文件用于取证时不要传该参数。不提供并发编辑锁、冲突检测或读—改—写事务；多写者场景由上层排序调用。

“原子”指同文件系统内由单次重命名发布，以及可避免部分写入被读取；它不是断电一致性或网络文件系统保证：没有 fsync 父目录，未测试进程崩溃/断电、分布式文件系统或跨卷移动，也不声称对其他进程的权限/ACL 异常有额外恢复。测试覆盖了默认拒绝覆盖、显式替换、无效配置不落盘，以及移动失败时临时文件清理。

## 4. `ClientControlModel`：连接状态快照

纯 C#，无 Avalonia、定时器、线程启动或事件接口。所有方法同步；调用者从 UI/控制层线程调用，实际的异步连接由未来引擎负责。

```csharp
public enum ClientConnectionState { Disconnected, Connecting, Connected, Error }
public enum ClientTransitionStatus { Succeeded, InvalidTransition, ProfileMismatch }
public readonly record struct ClientTransitionResult(ClientTransitionStatus Status, ClientControlSnapshot Snapshot);
public sealed record ClientControlSnapshot(long Revision, ClientConnectionState State, ClientProfile? Profile, string? SessionId, string? ErrorMessage);
```

- 新模型：`Revision=0`、`State=Disconnected`，其余字段均为 `null`。
- `Snapshot` 每次都返回当前不可变快照对象；一次接受的转换只产生一个新快照并让 `Revision` 精确加一。被拒绝的转换返回原快照、状态和 `Revision` 不变。`Revision` 是进程内单调事件计数，不是持久化时间戳，也不是跨重启的唯一标识。
- 所有状态读写都在同一私有锁内。并发 `Snapshot` 不会观察到部分更新。测试提供并发冒烟（32 个并发 `BeginConnect` 仅一个成功；`Fail`/`Disconnect` 竞态保持合法快照和计数），但不是形式化并发证明。

### 4.1 转换规则

下表是成功结果；“非法”统一返回 `InvalidTransition` 且不修改模型。`p` 表示传入的 `ClientProfile`。

| 当前状态 | `BeginConnect(p)` | `MarkConnected(p, sessionId?)` | `Fail(message?)` | `Disconnect()` |
|---|---|---|---|---|
| `Disconnected` | → `Connecting` | 非法 | 非法 | 非法 |
| `Connecting` | 非法 | p 值相等 → `Connected`；否则 `ProfileMismatch` | → `Error` | → `Disconnected` |
| `Connected` | 非法 | 非法 | → `Error` | → `Disconnected` |
| `Error` | → `Connecting`（重试） | 非法 | 非法 | → `Disconnected` |

- `BeginConnect` 只有在 `Disconnected` 或 `Error` 时接受；成功时记下 profile 引用、清空旧会话和错误，进入 `Connecting`。不能从 `Connected` 直接重启。
- `MarkConnected` 只接受 `Connecting` 且传入 profile 与当前 profile **按 record 值相等**（所有字段相等；不要求同一实例）。先检查状态再比较配置；不是 `Connecting` 时配置不等仍返回 `InvalidTransition`。失败不改变待连接快照。成功时 `SessionId` 去除首尾空白，空白或 `null` 规范化为 `null`；不校验会话标识格式或长度，它是上层提供的关联标签，不是认证结果。
- `Fail` 只接受 `Connecting` 或 `Connected`；进入 `Error` 时清除 `SessionId`、保留 profile，并设置净化后的错误。`Error` 上重复 `Fail` 非法，必须先重试或断开。
- `Disconnect` 接受除 `Disconnected` 外所有状态（包括 `Error`）；成功时四类状态数据（profile、session、error）均清空，回到 `Disconnected`。重复断开非法，不递增计数。
- `BeginConnect` / `MarkConnected` 在检查状态**之前**校验传入 profile；无效对象抛 `ClientProfileValidationException`（不是转换结果），模型保持原样。`null` 抛 `ArgumentNullException`。只接受有效且已规范化的命令；模型不自行修复配置。

`ClientTransitionResult.Succeeded` 仅当 `Status == Succeeded`；调用方应同时检查 `Status`，并可使用返回的快照或再次读取 `Snapshot`（两者一致）。

### 4.2 错误文本净化与边界

`Fail` 只保存清洗后的文本，绝不读取环境变量值或保存凭据：

1. `null`、空串或全空白 → 固定 `"Connection failed."`。
2. 去除 `Bearer <token>` 形态（大小写不敏感，替换为 `Bearer [REDACTED]`）；隐藏 URL `scheme://user:password@host` 中的用户信息（替换为 `scheme://[REDACTED]@host`）。
3. 对 `password/passwd/pwd/passphrase/secret/token/api_key/api-key/authorization` 及当前 profile 的 `PasswordEnvironmentVariable` 名（作为赋值键，大小写不敏感），把 `key: value` / `key=value` 的带引号或不带引号值替换成 `key=[REDACTED]`。
4. 合并连续空白为单个空格并去除首尾空白；若超过 `MaxErrorMessageLength = 512` 个 UTF-16 码元，则截到 511 并追加 `…`，且不把高代理项留在截断末尾。

这是**模式匹配式的尽力净化，不是秘密防泄漏保证**：任意裸密码、未知格式的 token、被编码或拆分的秘密，以及错误对象 `ToString()`/堆栈中的敏感信息并不保证被识别。调用方仍应避免把凭据放入错误文本，并在未来引擎边界采用结构化错误和受控日志；本切片不负责日志。快照不会携带 profile 的密码值，因为该值从未进入配置模型或本库。

## 5. `ShellNavigationModel`：本地五页导航

`ShellPage`：`Dashboard=0`、`Nodes=1`、`Connections=2`、`Logs=3`、`Settings=4`。新模型 `CurrentPage=Dashboard`；`Navigate(page)` 同步、加锁：相同页面返回 `false`，切换成功返回 `true`；未定义的枚举值抛 `ArgumentOutOfRangeException` 且不修改当前页。它只保存页面选择，不定义页面内容、路由参数、历史、权限或 UI 绑定。

## 6. 测试与验证

测试项目 `tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj` 使用 xunit；覆盖预设值与边界、全部校验分支、JSON 往返及枚举字符串、严格信封/重复键/未知字段/超长文档、版本与 schema、默认不覆盖及显式覆盖、无效配置不落盘、移动失败清理、生命周期与拒绝转换、配置值匹配、会话规范化、文本净化与截断、Revision 单调、并发冒烟和导航。理论样例按 xunit 用例数计数。

Windows 本机使用的验证命令（SDK 不在 `PATH`，用用户目录下的 SDK）：

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj -c Release --nologo --verbosity minimal
```

独立测试项目的 Release 构建与测试结果、环境、实际覆盖范围及未验证项见[切片证据](../evidence/m6-client-core-slice.md)。主任务把库接入解决方案/UI 后的集成结果不在本记录的独立测试结论内。

## 7. 明确未包含与集成边界

- **不是完整 M6，也不声明任何门禁通过**。本独立切片不含 Avalonia；主任务后续仅在 Settings 页接入本地档案加载/首次保存/错误显示（未把 `ShellNavigationModel` 等接到 UI），未实现主题/双语资源、可访问性或移动生命周期验收。
- 无网络客户端、协议握手、会话、FEC/HARQ/reorder/obfs 引擎实现或调用、节点/连接/延迟列表、日志、传感器、订阅、规则或 DNS。Profile 是配置意图，不是引擎当前协商值；没有真实连接建立、吞吐或可靠性验证。
- 无系统代理、TUN、Android `VpnService` / 前台服务。
- 无密码解析/读取、环境变量管理、密钥存储、认证或秘密零化。`PasswordEnvironmentVariable` 只是合法的变量名。未来引擎必须负责解析并只把失败在脱敏后送入 `Fail`。
- 无 UI 通知/变更事件或异步调度。未来控制器负责在线程安全的边界外执行连接，并只在成功结果返回时调用 `MarkConnected`；**模型信任调用方，单独存在时不能证明网络真的连通，不能凭手动调用宣称 G14 的“无假 Connected”已验收**。
- 无配置编辑器、导入/导出向导、v0/v2 迁移、自动回退、远程配置或跨进程锁；当前仅 v1。
- 无性能验收、跨 OS/ARM/Android 实机测试、NativeAOT 发布、崩溃安全或长时间稳定性结论。
- 本切片只交付新增路径；由主任务修改解决方案/接入应用，且不在本切片中提交或推送。

后续集成的最小契约：UI/控制器仅使用 `ClientProfile.Validate` 接受并保存的配置；持久层错误按 `ProfileStoreError` 展示且保留损坏文件；只有实际连接成功才能让控制器调用 `MarkConnected`；断开、重试、失败分别由真实引擎事件驱动并最终反映到快照。
