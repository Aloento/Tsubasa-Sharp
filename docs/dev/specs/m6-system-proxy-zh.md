# M6 系统代理宿主与可逆还原账本（跨平台库切片）

> 后续更新（2026-12-25 收尾）：本页正文保留为首片规范；系统代理已接入 UI 生命周期，后续实机验证（WinINet HTTP、真实 CLI 引擎/relay，均为 opt-in）已通过。Windows 后端现在仅声明 Http|Https 角色并使用 per-protocol `http=...;https=...`；macOS/GNOME 报 All。以代码和 [全计划推进证据](../evidence/plan-progress-2026-12-25-zh.md) 为准。

> 状态：纯新增库与测试切片，**未接入 UI / 控制器，未做真机系统设置变更验证**。本切片新增 `TsubasaSharp.SystemProxy`、`TsubasaSharp.SystemProxy.Tests` 与本规范。解决方案清单（`TsubasaSharp.slnx`）与 CI 条目由主任务补充；没有改动任何既有文件、中央包版本或 `docs/PLAN.md`。

## 1. 范围与结论

目标：把客户端监听地址以**操作系统手动代理**的方式写入系统，并在关闭或下次启动时可靠还原原设置。系统代理只影响读取系统代理的程序（见 `docs/PLAN.md` §6）；TUN、辅助服务恢复日志编排与 DNS 不在本切片范围。

- 新增库：`src/TsubasaSharp.SystemProxy/**`，命名空间 `TsubasaSharp.SystemProxy`，目标 `net11.0`（沿用仓库构建设置：Nullable、ImplicitUsings、TreatWarningsAsErrors、`IsAotCompatible=true`）。为 `LibraryImport` 开启 `AllowUnsafeBlocks`。**没有新增 NuGet 包**，测试只使用仓库中央包管理已有的 xunit / Test SDK。
- 新增测试：`tests/TsubasaSharp.SystemProxy.Tests/**`。
- 公开 API 与行为由 `SystemProxyManager` 收口；平台后端均通过抽象注入，**默认测试全部使用内存/伪实现，不读写真实注册表、不调用真实 WinINet / gsettings / networksetup**。
- **真实执行情况**：Windows 后端有真实实现（注册表 `Microsoft.Win32.Registry` + WinINet `InternetSetOptionW` P/Invoke），但本切片只在伪注册表上测试；Windows 真机 live smoke 默认跳过且**未运行**。Linux / macOS 后端是真实命令行调用实现，只有伪进程运行器测试；**未在真实 Linux 桌面或 macOS 上运行过**。AOT 只启用了分析器并通过编译，未做 NativeAOT 发布验证。

## 2. 公共契约

### 2.1 端点与快照

```csharp
public sealed record SystemProxyEndpoint
{
    public SystemProxyEndpoint(string host, int port); // host 非空、≤253 字符、无空白/控制字符/;/[]@ 等；IPv6 不带括号；port 1..65535
    public string Host { get; }
    public int Port { get; }
    public static SystemProxyEndpoint Loopback(int port); // 127.0.0.1
    public override string ToString(); // host:port，IPv6 为 [addr]:port
}

public enum SystemProxyState { Disabled, Enabled, Unsupported }

public sealed record SystemProxySnapshot
{
    public required SystemProxyState State { get; init; }
    public required string BackendName { get; init; }
    public SystemProxyEndpoint? Endpoint { get; init; }
    public SystemProxyError? LastError { get; init; }
    public bool Supported { get; } // State != Unsupported
    public bool Enabled { get; }   // State == Enabled
    public string? Host { get; }
    public int? Port { get; }
}
```

`Host`/`Port` 在无端点（Disabled / Unsupported / 出错后）时为 `null`。`State=Enabled` 表示本次 `EnableAsync` 已成功完成且管理器认为账本处于活动状态；它不等于实时轮询操作系统当前值。

### 2.2 稳定错误码

`SystemProxyErrorCode` 的枚举名与数值顺序固定：`Unsupported`、`NotApplied`、`SettingsUnavailable`、`LedgerCorrupt`、`LedgerUnavailable`、`ApplyFailed`、`RestoreFailed`。

```csharp
public sealed record SystemProxyError(SystemProxyErrorCode Code, string Message);
public sealed class SystemProxyException : Exception
{
    public SystemProxyException(SystemProxyErrorCode code, string message, Exception? innerException = null);
    public SystemProxyErrorCode Code { get; }
    public SystemProxyError Error { get; } // new(Code, Message)
}
```

| 错误码 | 触发条件（摘要） |
|---|---|
| `Unsupported` | 当前环境无后端；或已经有账本但当前环境无法恢复（账本保留） |
| `NotApplied` | `DisableAsync` 时账本不存在 |
| `SettingsUnavailable` | 读取当前系统设置失败/输出无法解析；恢复流程中的比较也映射到此码 |
| `LedgerCorrupt` | 账本不符合 schema、字段缺失、未知成员、平台段不匹配或后端名不匹配；**文件绝不修改** |
| `LedgerUnavailable` | 账本读写删的 I/O 失败（含目录不可写、路径被目录占用） |
| `ApplyFailed` | 写入系统代理失败（或应用失败后的自动回滚/清理也失败） |
| `RestoreFailed` | 还原原设置失败，或还原成功后删除账本失败 |

### 2.3 后端接口与注入点

```csharp
public interface ISystemProxyBackend
{
    string Name { get; }
    bool IsSupported { get; }
    SystemProxyOriginalSettings CaptureOriginal();
    SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger); // Applied / Original / Modified
    void Apply(SystemProxyEndpoint endpoint);
    void Restore(SystemProxyOriginalSettings original);
}

public static class SystemProxyBackendFactory { public static ISystemProxyBackend CreateDefault(); }
public sealed class UnsupportedSystemProxyBackend : ISystemProxyBackend
{
    public const string BackendName = "unsupported";
    public UnsupportedSystemProxyBackend(string? reason = null);
    public string Reason { get; }
    // 所有操作抛 SystemProxyException(Unsupported)，IsSupported=false
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
public interface IProcessRunner { ProcessResult Run(string fileName, IReadOnlyList<string> arguments); }
public sealed class ProcessRunner : IProcessRunner
{
    public ProcessRunner(TimeSpan? timeout = null); // 默认 30 秒；超时杀进程树并抛 TimeoutException
    public TimeSpan Timeout { get; }
    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments);
}
```

`CreateDefault()` 按 `OperatingSystem.IsWindows/IsLinux/IsMacOS` 选择后端：Windows 用默认 `WindowsSystemProxyBackend`；Linux 构造 `GsettingsSystemProxyBackend`（构造时探测）；macOS 构造 `MacOsSystemProxyBackend`（构造时探测）；其余平台返回 `UnsupportedSystemProxyBackend`。构造函数不会修改系统设置。

```csharp
public interface IWindowsRegistry
{
    WindowsRegistryValue? GetValue(string valueName); // 缺失返回 null
    void SetValue(string valueName, WindowsRegistryValue value);
    void DeleteValue(string valueName); // 缺失不报错
}
public interface IWinInetNotifier { void NotifySettingsChanged(); void Refresh(); }
public sealed partial class WinInetNotifier : IWinInetNotifier; // [SupportedOSPlatform("windows")]
```

后端实现名：`windows-registry`、`linux-gsettings`、`macos-networksetup`、`unsupported`。

### 2.4 账本与存储

```csharp
public sealed class SystemProxyLedgerStore
{
    public const string FileName = "system-proxy-ledger.json";
    public SystemProxyLedgerStore(string? appDataDirectory = null); // null → 默认目录；空白字符串抛 ArgumentException
    public string DirectoryPath { get; }
    public string LedgerPath { get; }
    public bool Exists { get; }
    public static string GetDefaultDirectory();
    public SystemProxyLedger? Read(); // 不存在返回 null；损坏抛 LedgerCorrupt；I/O 失败抛 LedgerUnavailable
    public void Write(SystemProxyLedger ledger); // 先校验再原子写入
    public void Delete(); // 不存在也成功
}

public sealed record SystemProxyLedger
{
    public required string BackendName { get; init; }
    public required SystemProxyEndpoint Endpoint { get; init; }
    public required SystemProxyOriginalSettings Original { get; init; }
    public required DateTimeOffset AppliedAtUtc { get; init; }
}
```

默认目录：`Path.Combine(LocalApplicationData, "TsubasaSharp")`；Windows 即 `%LocalAppData%\TsubasaSharp`，Linux 通常为 `$XDG_DATA_HOME/TsubasaSharp` 或 `~/.local/share/TsubasaSharp`，macOS 通常为 `~/Library/Application Support/TsubasaSharp`。`LocalApplicationData` 为空时回退到用户目录，再回退到临时目录。调用方可传入自己的应用数据目录；管理器构造时不会读取或创建目录/文件。

原始设置模型是平台标签的不可变记录（均带 `JsonUnmappedMemberHandling.Disallow`）：

- `WindowsProxySettings`：`ProxyEnable` / `ProxyServer` / `ProxyOverride` / `AutoConfigUrl`，各为 `WindowsRegistryValue?`。`WindowsRegistryValue` 为 `(WindowsRegistryValueKind kind, string? stringValue = null, int? dwordValue = null)` 的 record；`Kind` ∈ `String=0, ExpandString=1, DWord=2`；工厂 `FromString(value, expandable=false)`、`FromDWord(value)`。捕获保留注册表值类型，**缺失的原始值以 `null` 表示并在还原时删除**。
- `LinuxProxySettings`：`Mode`、`IgnoreHosts[]`、`Http` / `Https` / `Socks`（`LinuxProxyProtocolSettings { Host, Port }`）。
- `MacOsProxySettings { Services[] }`；`MacOsServiceProxySettings { ServiceName, Web, SecureWeb, Socks, AutoProxy, BypassDomains[] }`；`MacOsProxyEndpointSettings { Enabled, Server, Port }`；`MacOsAutoProxySettings { Enabled, Url }`。
- `SystemProxyOriginalSettings { Windows?, Linux?, MacOs? }`，账本中**恰好一个**平台段非空。

### 2.5 管理器

```csharp
public sealed class SystemProxyManager : IDisposable
{
    public SystemProxyManager(string? appDataDirectory = null);
    public SystemProxyManager(ISystemProxyBackend backend, SystemProxyLedgerStore ledgerStore);
    public SystemProxySnapshot Current { get; }
    public bool IsSupported { get; }
    public string BackendName { get; }
    public SystemProxyLedgerStore LedgerStore { get; }
    public Task<SystemProxySnapshot> EnableAsync(SystemProxyEndpoint endpoint, CancellationToken cancellationToken = default);
    public Task<SystemProxySnapshot> DisableAsync(CancellationToken cancellationToken = default);
    public Task<SystemProxyRecoveryResult> RecoverIfNeededAsync(CancellationToken cancellationToken = default);
    public void Dispose();
}

public enum SystemProxyRecoveryOutcome { NothingToRecover, Restored, AlreadyRestored, SkippedUserModified }
public sealed record SystemProxyRecoveryResult { public required SystemProxyRecoveryOutcome Outcome { get; init; } public required SystemProxySnapshot Snapshot { get; init; } }
```

构造时的初始快照：受支持后端为 `Disabled`（无错误）；不支持的后端为 `Unsupported` 且 `LastError = (Unsupported, 原因)`。`Current` 只在操作成功完成或失败记录错误时更新，不会主动轮询。公开方法抛 `SystemProxyException` 时（除 `Dispose`）同时把 `LastError` 设为同一错误，快照原有 `Enabled`/`Endpoint` 保持不变，直到下次成功；成功会清空 `LastError`。`OperationCanceledException` **不**更新 `LastError`。释放后 `EnableAsync` / `DisableAsync` / `RecoverIfNeededAsync` 抛 `ObjectDisposedException`。
## 3. 管理器行为（账本规则）

所有 `EnableAsync` / `DisableAsync` / `RecoverIfNeededAsync` 由 `SemaphoreSlim(1,1)` 串行化；`Dispose()` 同步等待门。后端同步调用经 `Task.Run` 执行；取消令牌在等门以及每个后端步骤开始前检查，**已开始的后端步骤不被打断**（完成后的状态照常提交，例如已在写注册表的 Apply 即使此时取消也会完成并报告 Enabled）。若在写入账本后、`Apply` 开始前被取消：账本保留、系统设置仍是原值，下次 `EnableAsync` / `RecoverIfNeededAsync` 按 `Original` 分支清掉旧账本。

### 3.1 `EnableAsync`

1. 不支持后端 → `Unsupported`。读取账本（损坏/不可读按稳定错误抛出；文件保留）。
2. 账本的后端名与当前后端不一致 → `LedgerCorrupt`，不做任何系统修改。
3. `CompareWithLedger` 比较当前系统设置：
   - `Applied` 且端点相同 → **幂等空操作**：返回 `Enabled` 快照，不重写注册表、不重写账本、不重新捕获原值（`AppliedAtUtc` 不变）。
   - `Applied` 且端点不同 → 先用账本原值还原系统设置，成功后删旧账本，再进入第 4 步（因此切换端点时保存的始终是最初的原始设置，不会被上一次应用值覆盖）。
   - `Original`（上次已还原但账本未删）→ 只删旧账本，不改系统。
   - `Modified`（用户在上次应用后改过设置）→ **不覆盖用户设置**，只删旧账本；随后第 4 步把用户当前设置当作新的“原始值”捕获，再应用调用方本次明确要求的新端点。
4. 捕获当前设置为 `original` → 原子写入新账本 `{ BackendName, Endpoint, Original, AppliedAtUtc = UtcNow }` → **之后才**调用 `Apply(endpoint)`。写入失败 → 抛 `LedgerUnavailable`，完全不改系统设置。
5. 成功 → 返回并保存 `Enabled` 快照。

**应用失败自动回滚**：`_backend.Apply` 抛 `SystemProxyException`（典型为 `ApplyFailed`）时，管理器立刻用第 4 步捕获的 `original` 调用 `Backend.Restore`：

- 回滚成功：快照置 `Disabled`，删除账本，然后重新抛出原异常（`Current.LastError.Code = ApplyFailed`）。
- 回滚失败：抛 `ApplyFailed`，消息包含两次失败并说明账本已保留；`InnerException` 为 `AggregateException(applyFailure, rollbackFailure)`；账本保留，`Current` 为 `Disabled + LastError`，下次 `RecoverIfNeededAsync` / `DisableAsync` 可继续恢复。
- 回滚成功但删账本失败：抛 `ApplyFailed`，`InnerException = AggregateException(applyFailure, deleteFailure)`，账本保留（此时系统已是原值，下次恢复得到 `AlreadyRestored` 并删账本）。

回滚是避免“半应用状态”残留的最佳努力；若 `Apply` 失败发生在已部分写入之后且回滚也失败，账本务必保留。`Dispose` / `DisableAsync` 无条件还原账本原值，不会因为当前值不符合“已应用”而跳过。

### 3.2 `DisableAsync`

- 不支持后端 → `Unsupported`（已有账本保留）。无账本 → `NotApplied`。后端名不符 → `LedgerCorrupt`（文件保留）。
- **无条件**用账本原值还原（即使当前值被用户改过，也回到本应用应用前的原始设置），成功后快照 `Disabled` 并删除账本。
- 还原失败 → `RestoreFailed`，账本保留、快照保持原状态、`LastError` 记录；可重试。还原成功但删账本失败 → `RestoreFailed`（账本保留、系统已是原值；下次 `RecoverIfNeededAsync` 得到 `AlreadyRestored`）。

### 3.3 `RecoverIfNeededAsync`（启动恢复）

在显示状态前调用；新进程/新管理器构造不会自动恢复，必须显式调用。

| 账本 | Compare 结果 | 动作 | Outcome |
|---|---|---|---|
| 无 | — | 不动系统；受支持时快照 `Disabled`，否则保持 `Unsupported` 初始快照 | `NothingToRecover` |
| 有，但后端不支持 | 不比较 | 不碰系统，**保留账本**，抛 `Unsupported` 并记录 `LastError` | 抛异常 |
| 有，后端名不符 / 文件损坏 | 不比较 | 不碰系统，**保留账本**，抛 `LedgerCorrupt` | 抛异常 |
| 有 | `Applied` | 还原账本原值 → 删账本 → 快照 `Disabled` | `Restored` |
| 有 | `Original` | 不写系统，只删账本 → 快照 `Disabled` | `AlreadyRestored` |
| 有 | `Modified` | **不覆盖当前设置**，只删账本 → 快照 `Disabled` | `SkippedUserModified` |

`CompareWithLedger` 读取失败/意外异常 → 映射为 `SettingsUnavailable`（账本保留）；还原失败 → `RestoreFailed`（账本保留）；还原成功后删账本失败 → `RestoreFailed`（账本保留）。所有异常路径都保留文件，便于人工检查或重试。

**不覆盖用户修改的规则**：只要当前系统设置既不等于“本应用写入的已应用状态”，也不等于账本原始值，就视为用户后来改过——恢复流程绝不复写，只清掉过期账本并返回 `SkippedUserModified`。因此如果 `Apply` 在中途崩溃只写了一部分值，下次恢复无法把它与“用户改过”区分，同样按 `Modified` 跳过（不自动修复）；此时调用方显式 `DisableAsync` 可用账本原值完整还原，或再次 `EnableAsync`（把当前值捕获为新原始值后重新应用）。这是已知边界，见 §6。

### 3.4 `Dispose`（正常退出路径）

同步等待进行中的操作，之后不再接受新操作；`_disposed` 标记后重复调用为空操作。后端不支持时直接返回（已有账本不删除）。读取账本失败（如 `LedgerCorrupt` / `LedgerUnavailable`）→ 只记录 `LastError`，返回，不删除文件。有账本时**无条件**还原（与 `DisableAsync` 相同），成功后快照 `Disabled` 并删账本。任何失败都不抛出（`SystemProxyException` 或意外异常均记录为 `LastError`，后者包装为 `RestoreFailed`），账本保留给下次启动的 `RecoverIfNeededAsync`；删账本失败也记录为 `RestoreFailed`。

## 4. 平台后端

### 4.1 Windows（真实实现；测试仅伪注册表）

- 键：`HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings`（仅当前用户）。只读写四个值：`ProxyEnable`（DWORD）、`ProxyServer`（REG_SZ `host:port`）、`ProxyOverride`（REG_SZ 或 REG_EXPAND_SZ）、`AutoConfigURL`（REG_SZ）。值类型 `String` / `ExpandString` / `DWord` 精确保留；缺失值记 `null`，还原时删除。其它注册表类型出现在这四个值上时读取会失败 → `SettingsUnavailable`（不尝试修改）。
- 固定绕过列表 `DefaultBypassList`：`localhost;127.*;10.*;172.16.*;172.17.*;…;172.31.*;192.168.*;<local>`——列出全部 16 个 `172.16.*`–`172.31.*` 条目（共 21 项，不使用区间语法），覆盖本机、回环、私有 IPv4 与 `<local>`。
- `Apply(endpoint)` 写入顺序：`ProxyServer=endpoint.ToString()` → `ProxyOverride=DefaultBypassList` → `ProxyEnable=DWord(1)` → 删除 `AutoConfigURL`（禁用 PAC）→ `NotifySettingsChanged()`（`INTERNET_OPTION_SETTINGS_CHANGED=39`）→ `Refresh()`（`INTERNET_OPTION_REFRESH=37`）。`Restore(original)` 按 `ProxyServer`、`ProxyOverride`、`ProxyEnable`、`AutoConfigURL` 顺序写回/删除，然后同样依次通知 39、37。
- 捕获/比较/写入失败映射：`CaptureOriginal`/`CompareWithLedger` → `SettingsUnavailable`；`Apply` → `ApplyFailed`；`Restore` → `RestoreFailed`。失败时可能已有部分写入（例如写 `ProxyEnable` 失败前已写 `ProxyServer`/`ProxyOverride`）；管理器负责立即回滚。
- 构造：`WindowsSystemProxyBackend(IWindowsRegistry? registry = null, IWinInetNotifier? notifier = null)`。在 Windows 上：默认两者都用真实实现；只注入 `registry` 时未注入的 notifier 为静默空实现（测试因此永远不会调用 WinINet）；只注入 notifier 时仍用真实注册表。非 Windows 且未注入 registry → `IsSupported=false`，操作抛 `Unsupported`。注入 registry 时可在任意 OS 上运行（单元测试如此）。
- WinINet 通过 `[LibraryImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]` 调用 `InternetSetOptionW(IntPtr.Zero, option, IntPtr.Zero, 0)`，返回 false 抛 `Win32Exception`（被 Apply/Restore 包装为 `ApplyFailed`/`RestoreFailed`）。
- 注意：仅改当前用户的手动代理，不处理 WinHTTP、WinINet 连接级设置、PAC 文件/WPAD、自动检测（AutoDetect）、`ProxySettingsPerUser=0` 的机器策略（此时 HKCU 设置可能不生效）。

### 4.2 Linux：GNOME gsettings（真实命令行实现；仅伪 runner 测试）

- 支持探测：构造时运行一次 `gsettings get org.gnome.system.proxy mode`；退出码非 0 或抛异常（如找不到可执行文件）→ `IsSupported=false`，构造不抛异常；此后任何 Capture/Compare/Apply/Restore 抛 `Unsupported` 且不再启动进程。
- 读 8 项：`org.gnome.system.proxy` 的 `mode`、`ignore-hosts`，以及 `org.gnome.system.proxy.http` / `.https` / `.socks` 各自的 `host`、`port`。`GVariant` 文本解析：单/双引号字符串与转义、数组字面量（可带 `@as` 注解、允许尾逗号）、端口（可带 `uint32 ` 前缀，0..65535）；格式错误 → `FormatException` 被包装为 `SettingsUnavailable`。写回用 `gsettings set` 带 `FormatString` / `FormatStringArray`（单引号转义）。
- `Apply` 顺序：http host、http port、https host、https port、socks host、socks port、ignore-hosts、`mode` **最后**设为 `'manual'`。默认忽略主机 `DefaultIgnoreHosts`：`localhost`、`127.0.0.0/8`、`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`、`::1`、`fc00::/7`、`fe80::/10`。
- `Restore`：写回原始 http/https/socks 的 host 与 port，原始 ignore-hosts，最后才写原始 `mode`（如 `none`、`auto` 或 `manual`）。不触碰 `ftp`、`use-same-proxy`、`autoconfig-url` 及 per-protocol `enabled`（GNOME 的该键未使用；host 非空且端口非 0 即生效）。
- 命令非 0 退出或 runner 异常：Capture/Compare → `SettingsUnavailable`，Apply → `ApplyFailed`，Restore → `RestoreFailed`；消息包含失败的 gsettings 动作/参数与退出码或 stderr。`CompareWithLedger` 仅当 mode=manual、ignore-hosts 等于默认列表且三种协议 host/port 都等于账本端点时返回 `Applied`；次之与账本原始记录逐字段（含数组顺序）相等返回 `Original`；否则 `Modified`。
- 仅 GNOME/GTK 的 gsettings 后端；KDE、Xfce、环境变量代理、桌面 portal 或其他桌面未实现。无 gsettings schema 的环境探测失败 → Unsupported。

### 4.3 macOS：networksetup（真实命令行实现；仅伪 runner 测试）

- 支持探测：`networksetup -listallnetworkservices` 退出码 0；否则 `IsSupported=false`，操作抛 `Unsupported`。捕获**仅启用的网络服务**（忽略首行“An asterisk … denotes … disabled”与 `*` 开头的禁用服务行），因此不会修改被禁用的服务。
- 每个启用服务捕获 5 条命令输出：`-getwebproxy`、`-getsecurewebproxy`、`-getsocksfirewallproxy`、`-getautoproxyurl`、`-getproxybypassdomains`。解析 `Enabled: Yes|No`、`Server`、`Port`、`URL`（`(null)` 归一为 `""`）、bypass 域列表（空提示文本归一为 `[]`）。输出不完整/非法 → `FormatException` → `SettingsUnavailable`。
- `Apply` 对每个启用服务依次执行：`-setautoproxystate <svc> off` → `-setwebproxy <svc> host port` → `-setsecurewebproxy` → `-setsocksfirewallproxy` → 三条 `-set…state <svc> on` → `-setproxybypassdomains <svc> <默认域…>`。默认域 `DefaultBypassDomains`：`localhost`、`127.0.0.1`、`::1`、`*.local`、`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`、`169.254.0.0/16`。至少一个启用服务，否则 `ApplyFailed`。
- `Restore` 按账本记录的原服务列表（**不重新列出服务**，避免把应用后新增的服务也改掉）逐服务执行：对 Web、Secure Web、SOCKS 三种手动代理，若原 `Server` 非空先 `-set…proxy <svc> server port`，随后**总是**执行 `-set…proxystate <svc> on|off`；若原 `Server` 为空则只执行 state 命令。然后恢复绕过域（原列表非空则逐个传入；为空则传 `Empty`），最后恢复自动代理：若原 `Url` 非空先 `-setautoproxyurl <svc> url`，然后总是 `-setautoproxystate <svc> on|off`。
- 失败映射：列出/读取/格式错误 → `SettingsUnavailable`（Apply 的列出错误 → `ApplyFailed`），设置命令失败 → `ApplyFailed` / `RestoreFailed`；消息包含动作、服务与退出码/stderr。`CompareWithLedger`：当前启用服务名集合与账本原服务集合（顺序无关、数量相同）一致，且每个服务的 Web/SecureWeb/Socks 都 `Enabled=true`、`Server` 等于 endpoint.Host（忽略大小写）、`Port` 等于 endpoint.Port，且 `AutoProxy.Enabled=false`、`BypassDomains` 与默认列表逐项相同 → `Applied`；否则按原始记录语义相等 → `Original`；否则 `Modified`。
- **networksetup 能力限制**：CLI 无法在不禁用代理的情况下清除已禁用代理的服务器字段（`-set…proxy` 会开启代理，再 `-set…state off` 才能关闭）。因此：① 原为禁用且 `Server` 非空的服务，还原后保留其旧 server/port 且为 off；② 原为禁用且 `Server` 为空的服务，`Apply` 后其 server/port 变为本次端点，`Restore` 只能把状态切回 off，**server/port 会残留为本次端点**（仍禁用）。为让“已还原”仍比较为 `Original`，比较器对**禁用**的手动代理只比较 `Enabled`（忽略 server/port）；启用状态仍逐项精确比较。
- 其他限制：解析假定英文 `networksetup` 输出（非英文系统可能解析失败并报 `SettingsUnavailable`，或空提示文本不匹配导致把提示当绕过域）；不处理 `-getproxyautodiscovery` / `-setproxyautodiscovery`、不处理 FTP 代理/认证字段；新增的启用服务会使 Compare 变为 `Modified`（恢复不会改动它）；未在真实 macOS 验证任何 networksetup 行为/输出格式。
## 5. 账本格式与原子性

账本 JSON 由源生成 `JsonSerializerContext`（camelCase、缩进、忽略 null）序列化/反序列化；`Read` 先做严格 `JsonDocument` 校验（拒绝注释、尾逗号、重复属性、尾随内容、超深嵌套），再反序列化到 `SystemProxyLedgerDocument`，要求 `schema = "tsubasa.system-proxy.ledger"`、`version = 1`，并调用与 `Write` 相同的结构校验：后端名非空且 ≤128，恰好一个平台段且与已知后端名匹配，Linux/Mac 的端口范围、非空服务名/不重复。

Windows 段示例（字段名 camelCase；`kind` 为枚举数值；注意 DWORD 载荷属性名为 `dWordValue`）：

```json
{
  "schema": "tsubasa.system-proxy.ledger",
  "version": 1,
  "backendName": "windows-registry",
  "endpoint": { "host": "127.0.0.1", "port": 7890 },
  "original": {
    "windows": {
      "proxyEnable": { "kind": 2, "dWordValue": 0 },
      "proxyServer": { "kind": 0, "stringValue": "old.proxy.example.test:3128" },
      "proxyOverride": { "kind": 1, "stringValue": "<local>;*.example.test" },
      "autoConfigUrl": { "kind": 0, "stringValue": "http://pac.example.test/proxy.pac" }
    }
  },
  "appliedAtUtc": "2025-01-02T03:04:05+00:00"
}
```

- **写入**：先 `SystemProxyLedgerValidation.Validate`（不合法直接 `LedgerCorrupt`，不触碰磁盘）→ 创建目录 → 在**同一目录**写唯一临时文件 `.<FileName>.<guid>.tmp`（`FileOptions.WriteThrough`，写入后 `Flush(flushToDisk: true)`）→ `File.Move(temp, LedgerPath, overwrite: true)` 原子替换 → 成功/失败都清理临时文件。写临时文件、替换、删除临时文件失败均报 `LedgerUnavailable`，已有账本在替换前不会被破坏。
- **读取**：接受 UTF-8 BOM；损坏/不符合 schema/未知成员/平台段或后端不匹配 → `SystemProxyException(LedgerCorrupt)`，**文件保持原样**；文件不存在 → `null`；I/O 错误（包括 `LedgerPath` 实际是目录）→ `LedgerUnavailable`。读取前不会自动删除或重命名损坏账本。
- **删除**：`File.Delete`；不存在视为成功；失败 → `LedgerUnavailable`。
- 说明：原子性是“同目录临时文件落盘 + 重命名”层面的；未对目录项做跨平台 `fsync`，不能绝对保证掉电后文件系统元数据状态。JSON 源生成避免反射序列化；`Read` 的校验仍使用 `JsonDocument`。

## 6. 已知边界与未验证项

- **真实系统未验证**：Windows 真机注册表读写、WinINet 通知效果、实际代理流量是否走监听器；Linux 真机 gsettings（各发行版/GNOME 版本的 GVariant 输出差异）；macOS 真机 networksetup 输出与设置行为。均只有伪实现/解析器测试。
- Windows 真机 live smoke（`tests/.../WindowsLiveSmokeTests.cs`）受 `TSUBASA_SYSTEM_PROXY_LIVE=1` 门控；默认跳过，**本切片未运行**，需要显式批准后在真实 Windows 会话执行。该测试只操作当前用户代理并尝试原样还原，仍可能短暂改变系统代理并影响正在使用网络的程序。
- 半应用崩溃状态：`Apply` 中断只写一部分后若进程直接死亡（无机会自动回滚），下次 `CompareWithLedger` 看到的值既不等于完整已应用状态也不等于原始值，会按 `Modified` 处理（`SkippedUserModified`、删账本、不自动恢复）。只有完整写入后的设置才满足 `Applied` 并自动还原；如需恢复半应用状态，用户/控制器应显式调用 `DisableAsync`（在账本被清掉前）。
- macOS 禁用代理的 server/port 残留与上述语义比较（§4.3）；macOS 解析只支持英文输出。
- 作用域外：TUN、代理端口监听、SOCKS/HTTP 服务器本身、UI、PAC 内容处理、系统代理之外的网络配置、自动发现（AutoDetect/WPAD）、WinHTTP、防火墙、提权、多用户会话切换、机器级策略。
- 无内置回退（例如 macOS 没有 networksetup 时不会改用 gsettings；Linux 无 gsettings 时只报 Unsupported）。
- 只做 AOT 兼容性分析器检查，未实际 `dotnet publish -p:PublishAot=true`；无性能/并发压测。另：还原成功后删账本失败、回滚成功后删账本失败、Dispose 成功后删账本失败这三个分支由代码保证但没有注入测试（账本存储是具体类，未提供故障注入点）；`Dispose` 中后端名不符只经 `LedgerFromAnotherBackend` 测试覆盖。

## 7. 测试与验证

测试项目 `tests/TsubasaSharp.SystemProxy.Tests`（xunit）：

| 文件 | 覆盖 |
|---|---|
| `SystemProxyModelAndLedgerStoreTests.cs` | 端点校验/格式化/JSON；枚举/快照/错误；账本三种平台往返、BOM、各类损坏文档保留字节、原子替换与临时文件清理、I/O 错误、读写删与默认目录 |
| `WindowsSystemProxyBackendTests.cs` | 伪注册表捕获四值及类型、PAC/绕过列表/禁用状态精确保原；写/删/通知顺序与 WinINet 39→37；Compare 四种篡改；错误映射与失败注入；默认构造与平台门控 |
| `GsettingsGVariantTests.cs` | 字符串/数组/端口 GVariant 解析与格式化往返、非法输入 |
| `GsettingsSystemProxyBackendTests.cs` | 伪 gsettings 探测失败 Unsupported；8 项读取顺序、Apply 命令顺序（mode 最后）、轮转还原、默认忽略列表、IPv6、篡改检测、各类失败映射与重试 |
| `NetworkSetupOutputTests.cs` | 启用服务过滤、proxy/autoProxy/bypass 文本解析与坏输出 |
| `MacOsSystemProxyBackendTests.cs` | 伪 networksetup 探测/捕获顺序、禁用服务不触碰、Apply/Restore 精确命令序列、默认绕过域、PAC 捕获与禁用、Compare 篡改、各类失败与重试、禁用代理残留语义、错平台账本 |
| `SystemProxyManagerTests.cs` | 初始快照；写入账本先于 Apply；幂等同端点；换端点只保留最初原值；陈旧账本 Applied/Original/Modified 分支；应用失败自动回滚（成功/回滚失败保留账本）；捕获/账本写入失败；Disable 无条件还原与 NotApplied/失败重试；Recover 五种结果、失败保留与重试；损坏/异后端账本保留；Unsupported（有无账本）；Dispose 正常/失败/损坏/无账本/幂等与释放后异常；预取消、等待时取消、进行中不中断、并发 Enable 串行化 |
| `WindowsLiveSmokeTests.cs` | `[WindowsLiveFact]`：仅当 Windows 且 `TSUBASA_SYSTEM_PROXY_LIVE=1` 才运行；默认跳过。**未运行** |

验证命令：

```bash
~/.dotnet/dotnet.exe test tests/TsubasaSharp.SystemProxy.Tests/TsubasaSharp.SystemProxy.Tests.csproj -c Debug --nologo
~/.dotnet/dotnet.exe build src/TsubasaSharp.SystemProxy/TsubasaSharp.SystemProxy.csproj -c Release --nologo
```

结果：Debug 测试 202 总计，201 通过、1 跳过（live smoke）且 0 失败；Release 构建 0 警告 0 错误。默认测试在 Windows 开发机执行；测试代码只使用跨平台 API 与伪后端，预期同样适用于 Linux CI（未在本切片内实际跑 Linux）。

## 8. 集成提示

- 主任务需在 `TsubasaSharp.slnx` 添加两个项目入口：`src/TsubasaSharp.SystemProxy/TsubasaSharp.SystemProxy.csproj` 与 `tests/TsubasaSharp.SystemProxy.Tests/TsubasaSharp.SystemProxy.Tests.csproj`；无需新增包引用。
- UI/控制器建议：启动时先 `await manager.RecoverIfNeededAsync()`，用 `Outcome` / `Snapshot` 更新状态；点击启用调用 `EnableAsync(endpoint)`，异常按 `Code` 与 `Current.LastError` 展示并刷新 `Current`；关闭/退出调用 `DisableAsync()`（或在宿主退出时 `Dispose()`）。
