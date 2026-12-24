# M4 setup 默认配置生成与 padding 设计切片（中文规范）

日期：2026-12-24。任务开始基线：`bbf5198`；证据采集时工作树 HEAD 已由并行工作推进到 `e430cdfd`（非本切片提交，本切片未改 git 历史）。

状态：**配置生成/校验库与只读工具已实现并通过单测；padding 是独立的预算/长度规划设计切片**。两者均未接入现有 CLI/运行时，PLAN 中的 G11 未测。本文档是本切片的约定与边界说明，不把切片写成完整 M4 或可发布默认配置。

## 1. 范围与结论

- 配置：新增 `TsubasaSharp.Config` 类库（net11.0、source-generated JSON、AOT/trim 分析开关）与一个只读 `TsubasaSharp.Config.Tool` 独立可执行项目，生成 china profile 的默认 setup 文档（自有 schema `tsubasa-sharp.setup`，`schemaVersion=1`），严格解析/校验并返回稳定错误码和 JSON 路径。示例见 [china-default.json](../../../src/TsubasaSharp.Config/samples/china-default.json)。
- Padding：在 `src/TsubasaSharp.Config/Padding/` 建立独立 namespace `TsubasaSharp.Padding`，只做“写入长度 → 输出长度/预算/停止状态”的确定性状态机。它没有线格式、没有默认档数值、没有 KAT。
- 明确不做：默认 CLI 集成、运行时 Profile/节点/规则/DNS 配置的完整建模、真实口令的生成/读取/写入、look-site 网络探测、padding capability/摘要/线格式、吞吐基准与 G11 判定。
- 没有复制上游源码；上游只读参考仅用于确认基线、数值和边界（见 §2、§5.6）。

### 1.1 新增文件（写范围）

| 范围 | 文件 |
|---|---|
| 配置库 | [TsubasaSharp.Config.csproj](../../../src/TsubasaSharp.Config/TsubasaSharp.Config.csproj)、[SetupConfig.cs](../../../src/TsubasaSharp.Config/SetupConfig.cs)、[SetupConfigEnums.cs](../../../src/TsubasaSharp.Config/SetupConfigEnums.cs)、[SetupConfigJsonContext.cs](../../../src/TsubasaSharp.Config/SetupConfigJsonContext.cs)、[SetupConfigJson.cs](../../../src/TsubasaSharp.Config/SetupConfigJson.cs)、[SetupConfigGenerator.cs](../../../src/TsubasaSharp.Config/SetupConfigGenerator.cs)、[ConfigValidator.cs](../../../src/TsubasaSharp.Config/ConfigValidator.cs)、[ConfigDiagnostic.cs](../../../src/TsubasaSharp.Config/ConfigDiagnostic.cs)、[StrictStringEnumConverter.cs](../../../src/TsubasaSharp.Config/StrictStringEnumConverter.cs) |
| 示例 | [samples/china-default.json](../../../src/TsubasaSharp.Config/samples/china-default.json) |
| 只读工具 | [tools/TsubasaSharp.Config.Tool/Program.cs](../../../src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/Program.cs)、[TsubasaSharp.Config.Tool.csproj](../../../src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj) |
| Padding | [PaddingPolicy.cs](../../../src/TsubasaSharp.Config/Padding/PaddingPolicy.cs)、[PaddingPolicyValidator.cs](../../../src/TsubasaSharp.Config/Padding/PaddingPolicyValidator.cs)、[PaddingSession.cs](../../../src/TsubasaSharp.Config/Padding/PaddingSession.cs) |
| 测试 | [tests/TsubasaSharp.Config.Tests](../../../tests/TsubasaSharp.Config.Tests/TsubasaSharp.Config.Tests.csproj) 下的 Generator/Json/Validator/Tool/Padding 测试 |
| 证据 | [m4-setup-spec-zh.md](../evidence/m4-setup-spec-zh.md)、`m4-setup-tests.log`、`m4-setup-tool-run.log`、[m4-setup-verify-tool.ps1](../evidence/m4-setup-verify-tool.ps1) 等 |

## 2. 依据、默认值与取舍

本切片依据（均为只读引用）：

- [PLAN §7.1](../../PLAN.md)（1-based 行 496–511）：china 默认 auto 载体、443、streams/FEC/重排/包长发现、look 必须有合格站点、TUN 默认、DNS 与日志策略、32 MB 连接窗口等。
- [PLAN §4.5 的 padding P1](../../PLAN.md)（行 244）与 [G11](../../PLAN.md)（行 646）：默认低开销档、按第 N 次写、数据耗尽提前结束、预算/吞吐回退、capability/摘要/更新；G11 仍需默认档、长短流、吞吐与字节开销验收。
- [ADR D4](../adr/quic-look-first-flight.md)（行 116–123、测试矩阵行 210）：`look=quic` 必须有有效 `look-site`，SNI 与站点主机名一致，look 与 obfs 互斥，无 look 时 look-site 非法，绝不自动静默降级。
- 现有 CLI 的数值基线（只读，未改这些文件）：`--fec-gen` 默认 16、`--fec` 默认 repairs=1、HARQ 默认关；`ReorderConfig.Default` 为 256 / 40 ms / 1000 ms。它们不是新增线协议常量。
- 上游只读 `C:/CaChe/tsubasa-ref`（基线 `808c8d6`）：`sizing/sizing.go:23` 的 `MaxUDPPayload=65507`、`:53` 的 `Window`、`:105` 的 `Plan`；`docs/how-it-works.md:44–60` 是长度窗口/补齐拆分描述。未发现足以安全还原“服务端下发 padding 策略”的线格式证据，因此不实现上游兼容 padding。

### 2.1 生成器的默认值（全部在 `SetupConfigGenerator.CreateChinaDefaults`）

| 字段 | 生成值 | 依据/说明 |
|---|---|---|
| `schema` / `schemaVersion` / `profile` | `tsubasa-sharp.setup` / `1` / `china` | 本库自有版本；只支持 china |
| `metadata.generator` / `generatorVersion` | `TsubasaSharp.Config` / `1.0.0` | 生成器标识，不等于运行时版本 |
| `metadata.generatedAtUtc` | 默认省略；提供 `ChinaDefaultsRequest.GeneratedAtUtc` 时写 UTC 秒精度 | 无隐式时钟；省略时生成字节完全确定 |
| `setup.minimumPasswordBytes` / `serverConfigFileMode` | `32` / `0600` | PLAN 行 201、507；校验器禁止更低或更宽的值 |
| `preferences.capture` | `tun` | PLAN 行 504 推荐 TUN；`system-proxy` 允许用户改选，二者互斥未在此模型中组合 |
| `preferences.dns.fakeIp` / `ipv6` / `hijackPort53` / `proxyFallbackToDirect` | `true` / `false` / `true` / `false` | PLAN 行 505–506；最后一项被校验器强制为 false |
| `preferences.logging.level` / `telemetry` / `recordPayloads` / `recordFullTargets` | `info` / `false` / `false` / `false` | PLAN 行 501、507–508；后三项被校验器强制为 false |
| `server.listen` | 请求的 `ServerListenHost`（默认 `0.0.0.0`）与 `ServerPort`（默认 443） | 具体监听地址 PLAN 未指定，`0.0.0.0` 是本生成请求的保守默认，可改 IPv6 或具体地址；端口 443 来自 PLAN |
| `server.upstream` | **请求必填**（无默认） | 是服务端出站上游端点；也不把样本占位地址当成默认 |
| `server.transport` | `auto` | PLAN 行 498；请求可覆盖 |
| `server.passwordRef` / `client.passwordRef` | 默认同一引用 `environment` / `TSUBASA_PASSWORD` | 只保存引用；请求可替换 provider/name；不生成/读取/比较口令值 |
| `client.listen` | **请求必填**（无默认） | PLAN 未给本地监听默认；示例用 `127.0.0.1:1080` |
| `client.server` | `request.ServerHost` + `ServerPort` | `ServerHost` 必填，允许 IP 或 ASCII DNS；默认端口 443 |
| `client.carrier` | `auto` | PLAN 行 498 的 Windows/Linux 默认；移动端请由调用者设 `udp`（此时服务端 `auto` 仍合法） |
| `transport.obfuscation` | 默认 `mode=quic`，`lookSite=request.LookSite`、`lookName=LookSite.Host`；无前缀 | `LookSite` 在 quic 模式**必填**，缺站点直接抛 `E_LOOK_SITE_REQUIRED`；本库只检查语法/互斥，不探测 HTTP/3 等质量 |
| 显式 obfs 回退 | `mode=obfs` 时必须给 `ObfsPrefix`（`none`/`random`/`tls`），禁止同时给 LookSite/LookName | 由调用者明确选择；无自动降级 |
| `transport.fec` | `sourcesPerGeneration=16`、`repairsPerGeneration=1`、`harq=false` | 现有 CLI 数值（16、`--fec` 的 1、HARQ 默认关）；PLAN 行 205、499 要求 FEC 默认开，因此不能沿用 CLI 的 repairs=0（那是 CLI 的关闭基线）。HARQ 关是保持现有 CLI 基线；不是协议禁止 |
| `transport.streams` | `enabled=true`、`connectionWindowBytes=33554432`（32 MiB） | PLAN 行 206、498–499 的 32 MB 连接窗口，按字节落为 32 MiB；范围为 256 KiB–1 TiB |
| `transport.reorder` | `enabled=true`、`depth=256`、`holdMilliseconds=40`、`lateAcceptMilliseconds=1000` | `ReorderConfig.Default` 的数值；PLAN 行 205 要求默认开。当前 CLI 默认是关闭基线（需要标志开启），生成器遵从 PLAN 的 default-on |
| `transport.sizeDiscovery` | `true` | PLAN 行 205 默认开 |
| `transport.multipath` | `false` | PLAN 行 209、502 默认关；校验器拒绝 true |

关于“32 MB”的具体字节换算：PLAN 写 32 MB，本切片采用现有代码/上游的 32 MiB（`33554432`）口径；它是生成默认值，不改变已确定线协议。

### 2.2 生成请求（`ChinaDefaultsRequest`）

- `ServerHost`、`Upstream`、`ClientListen` 必填；`LookSite` 在 `ObfuscationMode.Quic` 时必填。缺少时生成器抛 `ConfigGenerationException`，其 `Code`/`Path` 与具体原因；其余错误通过完整 `ConfigValidator.Validate` 聚合为 `Diagnostics`。
- `ServerListenHost` 默认 `0.0.0.0`，`ServerPort=443`，`ServerTransport=Auto`，`ClientCarrier=Auto`，`ObfuscationMode=Quic`。请求还接受 `PasswordRef`、`ObfsPrefix`、`GeneratedAtUtc`。
- 生成器会先拒绝明显矛盾的请求：quic + `ObfsPrefix`、obfs + `LookSite`（以及缺必填条件），再生成并完整校验；不会自动清空用户给的字段或切换到另一种模式。
- 示例占位：`vpn.example`、`look-site.example`（均为预留 `.example` 域名），`198.51.100.10:1080`（RFC 5737 TEST-NET-2），客户端监听 `127.0.0.1:1080`。它们只是可解析的示例，不是可用节点；真实使用必须由调用者提供主机/上游并实际部署/探测站点。

### 2.3 时间戳与确定性

- 示例与默认生成不写时间戳（`generatedAtUtc` 为 null 时 JSON 省略该属性），所以同一请求用同一生成器版本重复生成得到相同对象和字节。
- 若调用者给出 `GeneratedAtUtc`，生成器将其转为 UTC 并格式化为 `yyyy-MM-dd'T'HH:mm:ss'Z'`（截去小数秒，不四舍五入），例如 +08:00 的 `2026-12-24T23:59:59.987+08:00` → `2026-12-24T15:59:59Z`。
- 校验器只接受这个精确格式（UTC `Z`、秒精度），不接受本地偏移格式、毫秒或运行时的隐式当前时间。
- JSON 输出固定 LF 换行、camelCase 属性、枚举为 camelCase 字符串、null 属性省略；工具 `sample` 的子进程 stdout 与样本文件逐字节一致（包括末尾 LF）。

## 3. API 与只读工具

### 3.1 库入口

- `SetupConfig` 及嵌套 record：`ServerSetup`、`ClientSetup`、`EndpointConfig`、`CredentialReference`、`ProfilePreferences`、`DnsPreferences`、`LoggingPreferences`、`TransportSetup`、`ObfuscationSetup`、`FecSetup`、`StreamsSetup`、`ReorderSetup`、`SetupPolicy`。全部 `sealed record`，可空 `init` 属性用于让校验器报告缺字段的路径，而不是反序列化即崩。
- `SetupConfigGenerator.CreateChinaDefaults(ChinaDefaultsRequest)` 生成；`SetupConfigExamples.CreateChinaQuicRequest()` / `CreateChinaQuicDefaults()` 提供固定占位示例。
- `SetupConfigJson.Serialize(SetupConfig)` 使用 source-generated context（不依赖反射序列化）；`SetupConfigJson.TryParse(string?, out SetupConfig?, out diagnostics)` 只做严格解析；`SetupConfigLoader.Load(string?)` = 解析 + 校验；`ConfigValidator.Validate(SetupConfig)` 仅校验内存对象并返回 `ConfigValidationResult`。
- `ConfigDiagnostic(string Code, string Path, string Message)`；`Path` 是 camelCase JSONPath（如 `$.transport.obfuscation.lookSite.host`）；`ConfigGenerationException` 带 `Code`/`Path`（有诊断时）与完整 `Diagnostics`。
- 典型往返：`CreateChinaDefaults → ConfigValidator.Validate → SetupConfigJson.Serialize → SetupConfigLoader.Load`，加载对象与生成对象相等，重序列化字节相等（见测试）。

C# 调用示意（`node.example` 仅演示，真实参数必须替换）：

```csharp
ChinaDefaultsRequest request = SetupConfigExamples.CreateChinaQuicRequest() with
{
    ServerHost = "node.example",
};
SetupConfig config = SetupConfigGenerator.CreateChinaDefaults(request);
string json = SetupConfigJson.Serialize(config);
ConfigLoadResult loaded = SetupConfigLoader.Load(json);
// loaded.IsValid、loaded.Config、loaded.Diagnostics
```

### 3.2 只读工具（未接入默认 CLI）

项目：`src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool`。它只读 stdin 或文件，只写 stdout/stderr，不写文件、不读秘密环境变量、不联网、不探测站点。

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$dotnet = '%USERPROFILE%/.dotnet/dotnet.exe'
& $dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release -- sample
& $dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release -- validate src/TsubasaSharp.Config/samples/china-default.json
Get-Content -Raw src/TsubasaSharp.Config/samples/china-default.json | & $dotnet run --project src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj -c Release -- validate -
```

| 命令 | 行为 | 退出码 |
|---|---|---|
| `--help`（或 `-h`、`help`、`/?`） | 帮助写 stdout，stderr 空 | 0 |
| `sample` | 将示例 china/quic 默认 JSON（无时间戳）写 stdout；不写文件 | 0 |
| `validate <path>` | 读指定 JSON 并严格解析/校验 | 合法 0；非法/IO 2 |
| `validate -` | 从 stdin 读取并严格解析/校验 | 合法 0；非法 2 |
| 其他 | stderr 输出 `error[E_USAGE] ...` | 2 |

合法时 stdout 一行：`OK: tsubasa-sharp.setup schemaVersion=1 profile=china`。非法时 stdout 为空，stderr 每个诊断一行：`error[CODE] path: message`。读文件失败为 `error[E_IO] ...`，JSON 语法/类型/未知字段为 `error[E_JSON_INVALID] ...`。该工具不是 `tsubasa-sharp` CLI 的子命令，也未被任何现有可执行项目引用。

## 4. 配置模型、校验与错误

### 4.1 顶层结构与必填性

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `schema` | string | 是 | 必须精确为 `tsubasa-sharp.setup` |
| `schemaVersion` | integer | 是 | 当前只支持 1 |
| `profile` | enum string | 是 | 只支持 `china` |
| `metadata` | object | 是 | `generator`、`generatorVersion` 必填非空；`generatedAtUtc` 可省略，存在则必须符合 §2.3 |
| `setup` | object | 是 | `minimumPasswordBytes` 必填且 ≥32；`serverConfigFileMode` 必填且精确 `0600` |
| `preferences` | object | 是 | `capture`、`dns`、`logging` 都必填；详见 §4.3 |
| `server` | object | 是 | `listen`、`upstream`、`transport`、`passwordRef` 必填 |
| `client` | object | 是 | `listen`、`server`、`carrier`、`passwordRef` 必填 |
| `transport` | object | 是 | `obfuscation`、`fec`、`streams`、`reorder`、`sizeDiscovery`、`multipath` 必填 |

这些字段均在生成样本中出现；对象本身不能为 null 或省略。嵌套 record 的字段也都是必填（见 §4.3 的条件字段例外）。`server.passwordRef` 与 `client.passwordRef` 不要求相同，校验器不比较/不读取秘密值。

### 4.2 端点、端口与主机

- `server.listen`、`server.upstream`、`client.listen` 的 host 必须是 IP 字面量（IPv4 严格分段、无前导零；IPv6 可含冒号）；不接受 DNS 名。`client.server.host` 可为 IP 字面量或 ASCII LDH DNS 名。`lookSite.host` 与 `lookName` 必须是 ASCII LDH DNS 名、不能是 IP 字面量。括号 IPv6、zone id `%`、空白、畸形标签、非 ASCII 名称均拒绝；不做 IDNA 转换。
- 所有 port 必填、整数 1–65535。
- `E_PORT_CONFLICT`（静态）：`server.listen` 与 `server.upstream` 同端口且地址重叠；`client.listen` 与 `client.server` 同端口且目标地址重叠。重叠按地址族、通配监听（`0.0.0.0`/`::`）与通配/回环目标、或相同字面量判断；`client.server.host=localhost`（大小写不敏感）同时按 `127.0.0.1` 和 `::1` 检查。**不解析 DNS、不检查真实端口占用**；`client.server` 为普通 DNS 名时不会静态判定与本地监听冲突。
- `client.server` 允许域名是拨号目标；该库不解析/探测其可达性。`lookSite` 的 DNS 名合法不等于站点通过 ADR 的 HTTP/3、X25519MLKEM768、无 Retry、CID≥8、首飞可解析等质量校验。

### 4.3 偏好、传输与密码引用

- `preferences.capture`：单值枚举 `tun` 或 `system-proxy`，模型里不能同时启用两者；样本选 `tun`。本库不配置真实捕获、权限或二者互斥的运行时状态。
- `preferences.dns`：四个布尔字段必填。`fakeIp`、`ipv6`、`hijackPort53` 可改；`proxyFallbackToDirect` **必须 false**（`E_DNS_DIRECT_FALLBACK_FORBIDDEN`）。
- `preferences.logging`：`level` 为 `debug`/`info`/`warn`/`error`；`telemetry`、`recordPayloads`、`recordFullTargets` **必须 false**（分别 `E_TELEMETRY_FORBIDDEN`、`E_LOG_PAYLOAD_FORBIDDEN`、`E_LOG_FULL_TARGET_FORBIDDEN`）。这些是加载时安全不变量；实现日志是否真的不记录由其他代码/测试负责。
- `server.transport`：`udp`、`fake-tcp`、`auto`；`client.carrier`：`udp`、`fake-tcp`、`auto`。兼容矩阵：client `auto` 只接受 server `auto`；client `udp` 接受 server `udp`/`auto`；client `fake-tcp` 接受 server `fake-tcp`/`auto`；否则 `E_CARRIER_CONFLICT`。这是配置层保守规则，不证明运行时真的会尝试这些载体。
- `transport.fec`：`sourcesPerGeneration` 1–256；`repairsPerGeneration` 0–256；`harq` 必填；`harq=true` 且 repairs=0 为 `E_FEC_HARQ_REQUIRES_FEC`。
- `transport.streams`：`enabled` 必填布尔；`connectionWindowBytes` 必填 long，范围 262144–1099511627776（256 KiB–1 TiB，`E_STREAMS_WINDOW_RANGE`；边界参考上游 `relay/parse.go` 的解析范围，不是本库新增线协议保证）。
- `transport.reorder`：`enabled` 必填；`depth` 1–1048576（`E_REORDER_DEPTH_RANGE`）；`holdMilliseconds` 1–60000（`E_REORDER_HOLD_RANGE`）；`lateAcceptMilliseconds` 0–600000（`E_REORDER_LATE_RANGE`）。`enabled=false` 时数值仍须在范围内（模型无嵌套条件放宽）。
- `transport.sizeDiscovery` 必填布尔；`transport.multipath=true` 必报 `E_MULTIPATH_UNSUPPORTED`（当前切片只支持单路径）。
- `transport.obfuscation.mode` 仅 `quic` 或 `obfs`（不是 `none`；关闭 look 的显式方式是 `obfs` + `obfsPrefix`）。
  - `quic`：`lookSite.host` 必须有效非 IP 的 DNS 名、端口有效，缺 site → `E_LOOK_SITE_REQUIRED`，非法 site → `E_LOOK_SITE_INVALID`；`lookName` 必填有效 DNS 名（缺 → `E_LOOK_NAME_REQUIRED`、非法 → `E_LOOK_NAME_INVALID`）且与 site.host 大小写不敏感相等，否则 `E_LOOK_SNI_MISMATCH`；`obfsPrefix` 必须省略，否则 `E_OBFS_PREFIX_UNEXPECTED`。
  - `obfs`：`obfsPrefix` 必填 `none`/`random`/`tls`（缺 → `E_OBFS_PREFIX_REQUIRED`、非法枚举 → `E_OBFS_PREFIX_UNSUPPORTED`），`lookSite`/`lookName` 必须省略（`E_LOOK_SITE_UNEXPECTED`/`E_LOOK_NAME_UNEXPECTED`）。
- `passwordRef`：`provider` 为 `environment` 或 `secure-store`；`name` 为 1–256 字符、无首尾空白/控制字符，`environment` 引用名不得含 `=`；否则 `E_CREDENTIAL_NAME_INVALID`。未知 provider 报 `E_CREDENTIAL_PROVIDER_UNSUPPORTED`。模型只有 `provider` + `name`，没有口令值字段；不存在 `password`/`secret` 等值字段。`setup` 只规定最小长度和文件模式，不生成口令、不检查真实口令熵、不读取环境变量或安全存储。

### 4.4 严格 JSON 解析

- 使用 `System.Text.Json` source generation；属性 camelCase、大小写敏感，未知属性（根或嵌套）一律拒绝；数字形式的枚举、未知枚举名、错误类型、非对象根、坏 JSON、null/空白文本均为 `E_JSON_INVALID`（无法定位时为 `$`，否则用 `JsonException.Path`）。
- 严格解析成功后校验器按固定顺序遍历（根 → metadata → setup → preferences → server → client → 服务端/客户端兼容性 → transport），同一输入的诊断顺序稳定，且会报告全部可发现的错误而非只报首个（生成器直接拒绝的缺 site 请求是例外，它校验前就因无 site 拒绝）。
- 本 schema 不支持 JSON 注释（严格 JSON）；中文说明即本文档，示例值直接在 JSON 中可读。没有 TOML 支持。

### 4.5 错误码清单

| 类别 | 稳定错误码 |
|---|---|
| 根/元数据 | `E_SCHEMA_REQUIRED`、`E_SCHEMA_UNSUPPORTED`、`E_SCHEMA_VERSION_REQUIRED`、`E_SCHEMA_VERSION_UNSUPPORTED`、`E_PROFILE_UNSUPPORTED`、`E_FIELD_REQUIRED`、`E_METADATA_TIMESTAMP_INVALID` |
| 策略 | `E_PASSWORD_POLICY_WEAK`、`E_CONFIG_MODE_INVALID` |
| 偏好与日志安全 | `E_CAPTURE_UNSUPPORTED`、`E_DNS_DIRECT_FALLBACK_FORBIDDEN`、`E_LOG_LEVEL_UNSUPPORTED`、`E_TELEMETRY_FORBIDDEN`、`E_LOG_PAYLOAD_FORBIDDEN`、`E_LOG_FULL_TARGET_FORBIDDEN` |
| 端点/载体 | `E_HOST_INVALID`、`E_PORT_INVALID`、`E_PORT_CONFLICT`、`E_TRANSPORT_UNSUPPORTED`、`E_CARRIER_UNSUPPORTED`、`E_CARRIER_CONFLICT` |
| 传输数值 | `E_FEC_SOURCES_RANGE`、`E_FEC_REPAIRS_RANGE`、`E_FEC_HARQ_REQUIRES_FEC`、`E_STREAMS_WINDOW_RANGE`、`E_REORDER_DEPTH_RANGE`、`E_REORDER_HOLD_RANGE`、`E_REORDER_LATE_RANGE`、`E_MULTIPATH_UNSUPPORTED` |
| look / obfs | `E_LOOK_SITE_REQUIRED`、`E_LOOK_SITE_INVALID`、`E_LOOK_NAME_REQUIRED`、`E_LOOK_NAME_INVALID`、`E_LOOK_SNI_MISMATCH`、`E_OBFS_PREFIX_UNEXPECTED`、`E_OBFS_PREFIX_REQUIRED`、`E_OBFS_PREFIX_UNSUPPORTED`、`E_LOOK_SITE_UNEXPECTED`、`E_LOOK_NAME_UNEXPECTED`、`E_OBFUSCATION_MODE_UNSUPPORTED` |
| 凭据引用 | `E_CREDENTIAL_NAME_INVALID`、`E_CREDENTIAL_PROVIDER_UNSUPPORTED` |
| JSON / 工具 | `E_JSON_INVALID`、`E_USAGE`、`E_IO` |

## 5. Padding 设计切片（未完成 P1，不是 G11）

### 5.1 状态与目标

PLAN §4.5 的 padding P1 是认证后由服务端下发版本化策略、两端摘要确认、可更新、默认低开销档、预算/吞吐回退自动停用。本切片只完成其中**可独立验证的预算/长度决策核心**：把第 N 次写入、小写阈值、MTU/长度桶、字节预算、空闲心跳和提前结束映射为可测试状态机；没有实现协议、默认档或测量。

上游参考只用于说明差异：`sizing/sizing.go:3–16` 的 `sizing` 是为了避开中间盒的丢弃长度窗口（例如 wire `[312,532]`），对帧做 pad-up/split-down，不是 PLAN §4.5 按第 N 次写、按预算/吞吐回退的服务端下发策略；且上游 `padding lives inside the AEAD`（`sizing/sizing.go:71`）。本库不采用该线格式，也未发现可据以实现的服务端下发 padding 策略格式证据，不能把窗口数值当作 KAT 或兼容承诺。**本切片没有 KAT、没有上游兼容性、没有线字节。**

### 5.2 `PaddingPolicy`（所有数值必须调用者显式给出）

`Version`、`TargetMode`、`MtuBytes`、`SmallWriteMaxBytes`、`MaxConsideredWrites`、`ByteBudget`、`PadIdleKeepalives`、`EarlyEndOnDataExhausted` 为 required；`Buckets` 可选但模式相关。无内置默认预算/默认档——PLAN 未定义的运营数值不编造。

| 字段 | 合法性与含义 |
|---|---|
| `Version` | 仅 1（`PaddingPolicy.CurrentVersion`） |
| `TargetMode` | `Mtu` 或 `Buckets`；其他枚举值校验失败 |
| `MtuBytes` | `Mtu` 模式 1–65507；`Buckets` 模式必须为 0；超出 `MaxUDPPayload=65507` 拒绝 |
| `Buckets` | `Mtu` 模式必须为 null/空；`Buckets` 模式至少一项，每项 1–65507，严格递增 |
| `SmallWriteMaxBytes` | 0–65507；超过该原始长度的数据写入/空闲心跳不规划填充 |
| `MaxConsideredWrites` | ≥0；只限制第 N 次及以后的数据写入，不限制空闲心跳；跳过/超阈值的写入仍消耗写入序号 |
| `ByteBudget` | ≥0 的会话总新增填充字节预算；不限制原始字节 |
| `PadIdleKeepalives` | 是否允许对空闲心跳按阈值/目标/预算规划 |
| `EarlyEndOnDataExhausted` | 为 true 时，输入 `dataExhausted=true` 的那次写入直接不填充（本次 EarlyEnded，不结束会话，不耗预算） |

策略校验错误码：`E_PADDING_VERSION_UNSUPPORTED`、`E_PADDING_TARGET_MODE_UNSUPPORTED`、`E_PADDING_MTU_RANGE`、`E_PADDING_MTU_UNEXPECTED`、`E_PADDING_BUCKETS_REQUIRED`、`E_PADDING_BUCKETS_UNEXPECTED`、`E_PADDING_BUCKET_RANGE`、`E_PADDING_BUCKET_ORDER`、`E_PADDING_SMALL_WRITE_RANGE`、`E_PADDING_WRITE_WINDOW_RANGE`、`E_PADDING_BUDGET_RANGE`。违规带索引路径（如 `$.buckets[1]`）。`PaddingPolicyValidator.Validate` 返回全部违规；`PaddingSession` 构造函数遇到违规抛 `PaddingPolicyException`（带 Violations）。

### 5.3 `PaddingSession` 决策顺序

`PaddingDecision` 字段：`OriginalLength`、`ResultLength`、`PaddingBytes`、`Kind`、`WriteIndex`、`PolicyVersion`、`IsIdleKeepalive`。它只有长度与元数据，不接收/返回字节。会话单线程，线程安全由调用者负责；构造时复制 Buckets 数组以隔离调用者后续修改。

`ConsiderWrite(length, dataExhausted=false)`（`length<0` 抛 `ArgumentOutOfRangeException` 且不改状态）：

1. 已停止（`StopReason != None`）→ `Disabled`，所有计数不变，不推进写入序号。
2. `WriteIndex += 1`（1-based，计入本次）；`WritesObserved` 随之增加。
3. `dataExhausted && EarlyEndOnDataExhausted` → `EarlyEnded`：原始/输出长度不变、不耗预算、`EarlyEndedEvents++`，本次仍计入原始字节和写入序号；**之后会话继续**。此判断在写入窗口判断之前。
4. `WriteIndex > MaxConsideredWrites` → `SkippedWriteLimit`。
5. `length > SmallWriteMaxBytes` → `SkippedLargeWrite`。
6. 进入 Plan（见 §5.4）。

`ConsiderIdleKeepalive(length)`（负值同样抛且不改状态）：已停止 → `Disabled`；`PadIdleKeepalives=false` → `SkippedIdleNotPadded`；`length>SmallWriteMaxBytes` → `SkippedLargeWrite`；否则 Plan。它不推进数据写入序号、不受 `MaxConsideredWrites` 限制；只要未停止，即使被跳过也计入 `IdleKeepalivesObserved` 和 `OriginalBytes`。

### 5.4 Plan 的顺序与预算

1. 选目标：`Mtu` 模式取 `MtuBytes`；`Buckets` 模式取第一个 ≥ 原始长度的桶；找不到（原始长度大于 MTU 或所有桶）→ `Overflow`，不耗预算、会话继续，`OverflowEvents++`。
2. 目标 == 原始长度 → `AlreadyAligned`，padding 0、不耗预算。
3. 计算 `padding = target - length`（本切片只补齐，不拆下）。若 `padding > RemainingBudgetBytes` → `BudgetRejected`：不部分消费、`RemainingBudgetBytes` 保持原值、`BudgetRejections++`、`StopReason=BudgetExhausted`，本次输出仍为原始长度，后续 Disabled。因此剩余预算可以大于 0 但因不足以下一目标而停止。
4. 否则扣减剩余预算、`PaddingBytes += padding`、`PaddedRecords++`，返回 `Padded` 且 `ResultLength=target`。若扣减后剩余为 0，则**本次 Padded 决策之后**置 `StopReason=BudgetExhausted`，下一调用起 Disabled。

`Disable(PaddingStopReason reason)` 是本地停止钩子：reason 不能为 `None`；第一次停止原因生效，后续幂等返回 false；只终止规划，不发送协议消息。可用原因：`BudgetExhausted`（预算自动）、`ThroughputRegression`、`ServerDisabled`。

`GetStats()` 返回快照：`WritesObserved`、`IdleKeepalivesObserved`、`PaddedRecords`、`EarlyEndedEvents`、`OverflowEvents`、`BudgetRejections`、`OriginalBytes`、`PaddingBytes`、`RemainingBudgetBytes`、`StopReason`；`PlannedOutputBytes = OriginalBytes + PaddingBytes`，`OverheadRatio = PaddingBytes / OriginalBytes`（原始字节为 0 时为 null）。`OriginalBytes` 包含所有未停止调用观察到的原始长度（含跳过、EarlyEnded、Overflow、BudgetRejected；也含被观察的空闲心跳），不含已停止后的调用。

单测已验证的规划层不变量：任何一次会话的 `PaddingBytes <= ByteBudget`；`RemainingBudgetBytes + PaddingBytes == ByteBudget`；停止后计数冻结；`ResultLength == OriginalLength + PaddingBytes`；`Padded` 时 `ResultLength == target`；随机化会话同样成立（测试中的具体预算/桶值只是测试参数，不是默认档）。

### 5.5 安全边界与未交付项（必须随代码一起读）

- **不接触认证明文**：`PaddingSession` 不接收/生成/缓存载荷或填充字节，不调用 AEAD/`TunnelFrameCodec`，不改变任何帧。它只返回长度计划；因此不会把填充写进认证明文，也不会把填充写出到任何 wire。
- **不能据此声称协议性质**：上游 `sizing` 的 padding 在 AEAD 内，和本切片不是同一个东西。本切片既没有实现“填充字节不进入认证明文”的线级保证，也没有实现上游兼容的 AEAD padding；若未来集成，必须另外决定填充落在加密内还是外、认证边界、分片/MTU/解码器处理和失败模式，并补安全评审/KAT。不要把本节的 API 边界解释成已实现线级性质。
- 未实现：服务端下发 capability、策略版本协商/摘要确认/服务端更新、服务端关闭信号（`Disable` 只是本地钩子）；默认低开销档的具体阈值/预算/写入次数；按“范围”拆分（只补齐、不拆下）；自动吞吐回归检测/闭环停用（只提供调用者触发钩子）；空闲心跳的 wire 触发/调度；CLI/运行时接入；实际抓包/KAT/上游兼容；长短流吞吐/字节开销测量、G11。
- 无人工延迟：会话没有时钟/定时器，不做 sleep/延迟，也不修改发送计划；这不等于已证明集成后无吞吐回退。

## 6. 测试与可复现证据

测试项目：`tests/TsubasaSharp.Config.Tests/TsubasaSharp.Config.Tests.csproj`（xunit；引用 Config 项目与只读工具项目）。覆盖：

- 生成→校验→序列化→解析/校验→再序列化的对象与字节往返；固定示例与 [china-default.json](../../../src/TsubasaSharp.Config/samples/china-default.json) 字节一致；重复生成确定；时间戳默认省略/UTC 秒规范/非法格式拒绝。
- 缺字段/类型错/大小写/未知字段/数字枚举/坏 JSON/根非对象/null；多诊断顺序；schema/version/profile 校验；所有端口/主机/IP 字面量/DNS/Look SNI/互斥/载体/冲突/FEC/HARQ/窗口/重排/多路径/安全偏好/凭据引用的错误路径与稳定码。
- 生成器拒绝裸 quic（无 site）、拒绝缺 obfsPrefix、拒绝矛盾字段、拒绝 IP look-site、上报校验诊断；显式三种 obfsPrefix 回退通过；移动 UDP-only 在 server auto 下合法。
- 只读工具帮助/ sample 精确输出（LF）/文件与 stdin 校验/错误诊断/退出码。
- Padding 策略校验、Mtu/Buckets、阈值、写入窗口、空闲心跳、数据耗尽提前结束、AlreadyAligned/Overflow、预算拒绝不部分消费、精确耗尽、Disable 幂等、不可变快照、随机化预算/长度不变量。

2026-12-24 实测（Windows 10 x64；`%USERPROFILE%/.dotnet/dotnet.exe`；`DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`）：

| 检查 | 命令/产物 | 实际结果 |
|---|---|---|
| 本切片测试 | `dotnet test tests/TsubasaSharp.Config.Tests/TsubasaSharp.Config.Tests.csproj -c Release --nologo --logger "console;verbosity=minimal"`；`m4-setup-tests.log` | **exit 0；失败 0，通过 94，跳过 0，总计 94**；Config/Tool/Tests 构建成功，输出无 warning/error |
| `sample` 工具 | [m4-setup-verify-tool.ps1](../evidence/m4-setup-verify-tool.ps1) 用 `dotnet run ... --no-build -- sample`；`m4-setup-tool-run.log`、[m4-setup-tool-sample.json](../evidence/m4-setup-tool-sample.json) | exit 0；stdout 与样本文件**逐字节相等**（1696 B，SHA-256 `a004009891393775be7184659db60ede0e4971148df7883957f6636c87c2a88c`），stderr 空 |
| `validate` 文件 | 同上脚本，`validate src/TsubasaSharp.Config/samples/china-default.json`；`m4-setup-tool-validate-valid.stdout.log` | exit 0；`OK: tsubasa-sharp.setup schemaVersion=1 profile=china`；stderr 空 |
| `validate -` stdin | 同上脚本，读同一个样本内容 | exit 0；stdout 与文件校验相同；stderr 空 |
| `validate` 非法样本 | 改动 lookName、telemetry、connectionWindowBytes；[m4-setup-tool-invalid-input.json](../evidence/m4-setup-tool-invalid-input.json)、`m4-setup-tool-validate-invalid.stderr.log` | **exit 2**；stdout 空；stderr 三行稳定诊断：`E_TELEMETRY_FORBIDDEN`、`E_LOOK_SNI_MISMATCH`、`E_STREAMS_WINDOW_RANGE`（各带 `$.` 路径） |
| 帮助 | 同上脚本 `--help`；`m4-setup-tool-help.stdout.log` | exit 0；stderr 空；帮助明确写“未接入默认 CLI” |

证据脚本会以 `dotnet run --no-build` 调构建产物；它先决条件是通过 `dotnet test` 已成功构建工具。脚本自身失败会抛错/非零退出。未运行全仓测试、未做 NativeAOT 发布、未做 CLI 集成端到端或 G11 性能测试；不能把本切片测试通过写成全仓或 G11 通过。

## 7. 已知限制与后续接线点

1. 配置文档是 setup 格式，不是 PLAN §6.2 的运行时 Profile（节点/组/规则/DNS/TUN 捕获偏好完整结构）；现有 CLI/运行时没有加载它。lead 若要接线，应把它作为 setup 输入/生成核心，另做适配与 CLI 集成，而不是声称已经可用。
2. 校验为静态语法/语义：不解析 DNS、不探测 HTTP/3/首飞/证书、不测试端口占用、不读取环境变量或安全存储、不检查口令是否真的 ≥32 字节高熵、不创建文件或 chmod 0600。真实口令生成/安全存储/文件权限落地不在本切片内。
3. 仅 JSON；无非 china profile、无按平台自动候选 carrier、无 TOML/注释；示例里的域名/地址是占位，不能直接用于生产。
4. 配置生成器为了闭合校验需要确定若干默认（FEC repairs=1、HARQ 关、重排 on 及 256/40/1000、32 MiB 窗口）；这些有现有 CLI/PLAN 依据并在 §2 标注，但并未经产品 owner 重新定版，可在接线前调整。
5. Padding 仅为设计切片：没有线协议、默认档、拆分、服务端下发/摘要/更新、真实吞吐回归、G11；`PaddingBytes` 只是预算记账，不是实际网络开销测量结果。

## 8. 冻结判断

本切片是自包含的新库/新测试/新示例/文档，未改共享项目/CLI/slnx/既有文档；94 项单测与只读工具实测通过，**可供 lead 审阅后冻结提交**。但不得把提交说明写成默认 CLI 已集成、默认低开销 padding 档已交付或 G11 已通过。后续接线与 padding 协议/吞吐验收另开变更。
