# M7 基础切片规范：规则引擎、代理组与匹配解释（TsubasaSharp.Rules）

> 状态：**纯托管基础库已实现，[m7 规则测试套件](../../../tests/TsubasaSharp.Rules.Tests/) 全绿**；本切片**不是完整 M7**：不包含网络、DNS、远程订阅、真实 GeoIP/GeoSite 数据下载、持久化格式、UI 或代理引擎接线。解决方案入口（`TsubasaSharp.slnx`）与包清单的最终集成由主任务完成，本切片未修改它们。

## 1. 范围与不变量

新增：

- `src/TsubasaSharp.Rules/**`（命名空间 `TsubasaSharp.Rules`）：零第三方运行时依赖、无 I/O、无网络、无反射发射的 AOT/trim 友好库；沿用 `net11.0`、C# 15、Nullable、ImplicitUsings、`TreatWarningsAsErrors`，开启 AOT/trim 分析器。
- `tests/TsubasaSharp.Rules.Tests/**`：xunit 测试（沿用中央包版本的 xunit 2.9.3 / runner 3.1.5 / Test.Sdk 18.13.0，无新增包）。

核心不变量：

1. **自有文本规则语言**，不解析 Clash/Mihomo YAML，也不接受其 rule-provider 格式。
2. **编译全有或全无**：`RuleEngine.Compile` 失败时 `Engine == null`；`ReloadableRuleEngine.Reload` 失败时旧的 `Current` 实例完全不受影响；成功时换入新的不可变实例。
3. **只使用调用方给定的事实**：引擎从不做 DNS 查询、探测、抓取、下载或执行代码。缺少匹配材料时 `Skipped` 记录原因后继续扫描，绝不触发解析。
4. **不可用即失败关闭（fail closed）**：`MatchOutcome.Unavailable` 永远不会自动等同于 `DIRECT`；`Direct`/`Reject`/`Proxy` 才是 `Available`。
5. **可并发读取**：`RuleEngine`、`ProxyGroup`、数据集、`RuleRuntimeState` 编译/构造后不可变；`Match` 不使用共享可变状态。

## 2. 文本语法

文档是 UTF-8 文本。可选的开头 BOM 与 `CRLF`/`CR`/`LF` 行尾均被接受。`#` 位于行首（前面可有空白）或紧跟空白字符时开始注释；token 内部的 `#`（例如 `a#b.test`）不是注释。空行与仅含注释的行被忽略。

```ebnf
document  = { line } ;
line      = group-line | rule-line | blank | comment ;
group-line = "GROUP" name { attr } ;
attr       = "type=" ("manual" | "latency" | "fallback")
           | "nodes=" name { "," name }
           | "selected=" name ;
rule-line  = "RULE" ( rule-type "," value "," action [ "," option ]
                    | "MATCH" "," action ) ;
action     = "DIRECT" | "REJECT" | "PROXY(" name ")" ;
option     = "no-resolve" ;
```

- 关键字、规则类型、动作、属性名、选项与 GROUP 类型大小写不敏感；`GROUP`/`RULE` 行的字段前后空白与 `PROXY( name )` 括号内空白会被去除。
- **group 名与 node 名大小写敏感**，形式为 `[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}`。`DIRECT` 和 `REJECT` 在任何大小写下都保留，不能作 group 名或 node 名。
- GROUP 与 RULE 行可以交错出现，group 可以先使用后定义（两遍编译）。RULE 行顺序决定规则索引；`RuleIndex` 从 0 开始，只统计 RULE 行，不统计 GROUP 行。
- GROUP 属性以空白分隔，顺序任意；`type` 与 `nodes` 各必须且只能出现一次，`selected` 可选且只允许用于 `manual`；重复属性、未知属性和缺失属性都是诊断。
- `nodes=` 是逗号分隔的节点列表，**逗号后不能有空白**（`nodes=n1,n2` 合法，`nodes=n1, n2` 会产生语法诊断）；至少一个节点；同一 group 内节点不得重复；`selected` 必须是该 group 的成员。每个 group 至少有一个节点。
- 不允许嵌套：任何 group 的节点名都不得等于任一已定义 group 的名字（大小写不敏感比较），否则 `group-nesting`。节点仅来自 GROUP 声明；DIRECT/REJECT 不是节点也不允许出现在 `nodes=` 中。
- RULE 行的`raw text`（`RawRule`）是从 `RULE` 关键字到注释/行尾之前的原文（去除首尾空白）。`RULE` 关键字的列号保存在 `CompiledRule.Column` / `ParsedRule.Column`；诊断列指向具体出错的字段。

### 2.1 规则行与取值

```text
RULE <TYPE>,<value>,<ACTION>
RULE <TYPE>,<value>,<ACTION>,no-resolve
RULE MATCH,<ACTION>
```

`MATCH` 是唯一不带 value 的类型；给它多余字段、给其他类型缺少字段都会报错（`unexpected-field` / `missing-field`）。

| 类型 | value 规则 | 规范化后的 `CompiledRule.Value` |
|---|---|---|
| `DOMAIN` | ASCII 域名（字母/数字/`-`/`_`，标签 1..63，总长 ≤253，不得有前导点、空标签或尾随点之外的多余点；尾随点被接受） | 小写、无尾随点 |
| `DOMAIN-SUFFIX` | 同上，但允许且忽略一个前导 `.` | 小写、无前导/尾随点 |
| `DOMAIN-KEYWORD` | 1..253 个非空白、非控制、非逗号字符 | 小写 |
| `IP-CIDR` | **仅 IPv4**，必须带显式 `/prefix`（0..32），点分十进制严格解析 | 主机位清零的规范 CIDR |
| `IP-CIDR6` | IPv6，必须带显式 `/prefix`（0..128），严格解析 | 主机位清零的规范 CIDR |
| `DST-PORT` | 单个十进制端口 1..65535 | 十进制字符串 |
| `GEOIP` | 国家/地区代码：1..16 个 `[A-Za-z0-9_-]` | 大小写不敏感匹配，规范化为大写 |
| `GEOSITE` | site 名：`[A-Za-z0-9][A-Za-z0-9._-]{0,63}` | 小写 |
| `RULE-SET` | 数据集名：`[A-Za-z0-9][A-Za-z0-9._-]{0,63}` | 保留原文写法（查找大小写不敏感） |
| `PROCESS-NAME` | trim 后 1..260 个字符，不含控制字符（其余字符按原样、包括逗号不可在规则行表达） | 小写 |
| `MATCH` | 无 value | 空字符串 |

`IP-CIDR` 收到 IPv6 会报 `invalid-cidr` 并提示使用 `IP-CIDR6`；`IP-CIDR6` 只接受 IPv6。前缀边界按位精确匹配，IPv4 与 IPv6 不跨族匹配。`PROXY(group)` 的 group 名必须已在 GROUP 行中定义，动作大小写不敏感但 group 名大小写敏感。`no-resolve` 只允许出现在 `IP-CIDR`、`IP-CIDR6`、`GEOIP`、`RULE-SET` 上，其他类型出现该选项是 `option-not-allowed`，未知选项是 `invalid-option`。

### 2.2 完整示例

```text
# 注释；GROUP 与 RULE 可以交错
GROUP manual type=manual nodes=hk-1,jp-1 selected=jp-1
GROUP fast type=latency nodes=hk-1,jp-1,us-1
GROUP backup type=fallback nodes=us-1,jp-1

RULE DOMAIN-SUFFIX,example.org,PROXY(fast)
RULE DOMAIN-KEYWORD,ads,REJECT
RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve
RULE GEOSITE,example,PROXY(manual)
RULE GEOIP,CN,DIRECT
RULE PROCESS-NAME,curl.exe,PROXY(backup)
RULE DST-PORT,22,REJECT
RULE MATCH,PROXY(fast)
```

## 3. 诊断与编译结果

`RuleDiagnostic(int Line, int Column, string Code, string Message)`：

- 行列均为 **1 起始的 UTF-16 列号**（原始源文本；tab 算 1 列），指向出错字段的起点。`MATCH` 的缺失/重复/位置类诊断位于该 `RULE` 关键字（或 EOF 位置）；`unknown-group` 在 `PROXY(...)` 的组名处，`unknown-dataset` 在 value 字段处。
- `Line == 0, Column == 0` 表示与某行无关的**选项级**诊断（`RuleEngineOptions` 中为 null 的数据集列表/条目、跨列表重名数据集）。
- 结果按 `(Line, Column, Code, Message)` 序数排序并去重；同一输入总是产生同样的诊断序列。`Message` 给人读，**只有 `Code` 是稳定契约**（常量见 `RuleErrorCodes`）。
- `RuleParser.Parse(string? source)` 是公开的纯解析入口：`RuleParseResult { Groups, Rules, Diagnostics, HasErrors }`。语法有错的行不会进入 `Groups`/`Rules`；解析器不会因任意畸形输入抛出异常（`null` 源产生 1:1 的 `invalid-source`）。语义校验（MATCH 位置、组引用、数据集引用等）在 `RuleEngine.Compile` 中完成。

`RuleErrorCodes` 一览（全部为 `public const string`）：

| 分组 | 代码 |
|---|---|
| 词法/行结构 | `invalid-source`, `unknown-statement`, `missing-field`, `unexpected-field`, `invalid-option`, `option-not-allowed` |
| 规则类型/动作 | `unknown-rule-type`, `unknown-action`, `invalid-action`, `invalid-value` |
| 值校验 | `invalid-domain`, `invalid-keyword`, `invalid-cidr`, `invalid-port`, `invalid-country-code`, `invalid-site`, `invalid-dataset-name`, `invalid-process-name` |
| GROUP | `invalid-group-name`, `invalid-group-type`, `unknown-group-attribute`, `duplicate-group-attribute`, `missing-group-attribute`, `duplicate-group`, `invalid-node-name`, `duplicate-node`, `group-nesting`, `selected-not-allowed`, `selected-not-member`, `reserved-name` |
| 引用与数据集 | `unknown-group`, `unknown-dataset`, `duplicate-dataset`, `invalid-dataset` |
| MATCH 校验 | `match-missing`, `match-duplicate`, `match-not-last` |

编译期强制（任一失败则整个结果失败，不返回部分引擎）：

- 必须**有且仅有一个 `MATCH`**，且必须是最后一条 RULE（`match-missing` 报在 EOF 位置；每个多余的 `MATCH` 报 `match-duplicate`；任何非末位的 `MATCH` 报 `match-not-last`）。
- 每个 `PROXY(group)` 的 group 必须由 GROUP 行定义（`unknown-group`）；每个 `GEOIP` 国家码、`GEOSITE` site、`RULE-SET` 数据集名必须在当前 `RuleEngineOptions` 中存在（`unknown-dataset`）。
- 数据集列表中的 null / null 元素报 `invalid-dataset`，同名的重复数据集（跨三类列表、大小写不敏感）报 `duplicate-dataset`，均在 `(0,0)`。
- 所有语法、值、GROUP、引用与 MATCH 诊断一起按确定顺序返回；语法层已丢弃的行不会继续产生级联引用错误（但 GROUP 名在名称语法有效时仍被记录，以免后续 `PROXY(name)` 再报未知组）。

`RuleCompileResult`：成功时 `Success == true`、`Engine != null`、`Diagnostics` 为空；失败时 `Success == false`、`Engine == null`、`Diagnostics` 非空且只读。

## 4. 匹配上下文与结果

### 4.1 `RuleMatchContext`

`sealed record RuleMatchContext(string? Domain = null, IPAddress? IpAddress = null, int? Port = null, string? ProcessName = null, bool IpWasResolved = false)`

- 构造与 `Match` 都校验 `Port` 只能为 null 或 1..65535（否则 `ArgumentOutOfRangeException`）。`Match(null, ...)` 抛 `ArgumentNullException`；未知 `RoutingMode` 枚举值抛 `ArgumentOutOfRangeException`。
- 工厂：`FromDomain(domain, port = null, processName = null)`、`FromIp(ipAddress, port = null, processName = null, domain = null)`、`WithResolvedIp(ipAddress)`（设置 IP 并把 `IpWasResolved` 置 true）。`IpWasResolved` 是调用方提供的来源标记，只用于披露（`KnownFields` 的 `IpResolved` 位），不改变匹配。
- `KnownFields`（`[Flags] MatchContextFlags`：`None, Domain, IpAddress, Port, ProcessName, IpResolved`）描述已知材料；仅空白的 domain/process 不算已知。
- `Match` 内规范化：domain 去首尾空白、去尾随点、小写（空白→未知）；process 去首尾空白、小写（空白→未知）；IP 去掉 IPv4-mapped IPv6 外壳（`::ffff:127.0.0.1` → `127.0.0.1`），剥离 IPv6 scope id，其余按原值；端口原样。

### 4.2 每条规则的求值

按 `RuleIndex` 升序扫描，**首个命中的规则决定结果**。需要但未知的材料导致该条规则被**跳过**（记录到 `Skipped`）而不是判 false：

| 规则 | 需要的事实 | 已知时的命中条件 / 匹配字段 |
|---|---|---|
| `DOMAIN` | Domain | 规范化后完全相等；`MatchedField.Domain = 规范化 domain` |
| `DOMAIN-SUFFIX` | Domain | `d == value` 或 `d.EndsWith("." + value)`（点边界；`badexample.com` 不匹配 `example.com`） |
| `DOMAIN-KEYWORD` | Domain | 规范化 domain 的子串包含；不要求点边界 |
| `IP-CIDR` / `IP-CIDR6` | IpAddress | 同地址族且位于前缀内；`MatchedField.IpAddress = 规范化 IP 文本` |
| `DST-PORT` | Port | 精确等于；`MatchedField.Port = 十进制端口` |
| `PROCESS-NAME` | ProcessName | 规范化后完全相等、**所有平台都大小写不敏感**；不做 basename、去 `.exe` 或路径拆分；`MatchedField.ProcessName` |
| `GEOIP` | IpAddress | 选项中的 `GeoIpDatasets` 按列表顺序查找，任一数据集中该国家码的前缀包含 IP；命中字段为 IpAddress（值是该 IP），不是国家码 |
| `GEOSITE` | Domain | 任一 `GeoSiteDatasets` 中存在属于该 site 的条目（Domain 精确 / DomainSuffix 点边界 / DomainKeyword 子串）匹配 domain；命中字段为 Domain（值是规范化域名） |
| `RULE-SET` | 视条目而定 | 数据集中条目**按存储顺序**用与规则相同的叶求值器逐条求值，首个命中条目决定；`MatchedField`/`MatchedValue` 来自该条目 |
| `MATCH` | 无 | 无条件命中；`MatchedField` 与 `MatchedValue` 均为 null |

缺少材料时跳过的原因（`SkippedRule.Reason`，稳定前缀）：

- `"domain is unknown"`
- `"destination IP is unknown; the engine never resolves DNS"`；带 `no-resolve` 的规则为 `"no-resolve: destination IP is unknown and resolution is disabled for this rule"`
- `"destination port is unknown"`
- `"process name is unknown"`

未知进程名永远不会被当成 DIRECT：引用它的规则被跳过并记录，扫描继续，最终仍由后面的规则（通常是 MATCH）给出动作。`no-resolve` **不改变**“引擎永不解析”这一事实，也不把 IP 规则变成 false 终局；它只改变解释文本前缀（且对 `RULE-SET` 会传播到其 IP 条目）。带不带该选项，缺 IP 的 IP 规则都会被跳过。

`RULE-SET` 的部分求值：逐条求值过程中若无条目命中、但至少有一个条目因缺材料被跳过，则整条 RULE-SET 规则计为**跳过**，原因为 `"RULE-SET '<rule.Value>': <跳过原因，去重后以 \"; \" 连接>"`；若所有条目都完成求值且都不命中，则该规则是普通未命中（不进入 `Skipped`），继续下一条规则。条目顺序就是 `RuleSetDataset.Entries` 的顺序，匹配是线性的，无递归/嵌套数据集（条目类型仅限 DOMAIN、DOMAIN-SUFFIX、DOMAIN-KEYWORD、IP-CIDR、IP-CIDR6、DST-PORT、PROCESS-NAME）。

GEOIP/GEOSITE 的数据集查找在选项给出的列表内按顺序进行，任一项命中即命中；列表替换是**整体替换**而非追加。

### 4.3 模式、保护与私有默认

引擎先分类目标 IP（见 §5），再按以下顺序决定：

1. **Direct 模式**（最先短路）：`Kind = ModeDirect`，`Outcome = Direct`，`Action = Direct`，`RuleAction`、规则字段、组字段、`MatchedField`、`MatchedValue`、`Skipped` 均为 null/空；`ProtectedOverride` 与 `PrivateDefault` 均为 false（即使 IP 属于受保护范围），`Scope` 仍按分类器填写。`Reason` 说明 Direct 模式绕过规则与组。
2. **受保护目标**（Rule/Global 模式）：`Kind = ProtectedOverride`，`Outcome = Direct`，`Action = Direct`，`ProtectedOverride = true`；不扫描规则、不查询 group/global group，`RuleIndex/RawRule/RuleType/RuleValue/RuleAction/Group/ChosenNode/Selection` 均为 null，`Skipped` 为空，`MatchedField = IpAddress`，`MatchedValue` 为规范化 IP，`Reason` 包含命中的受保护 CIDR。**保护覆盖优先于 Global 模式和所有规则，永远不会被代理。**
3. **Global 模式**（未受保护）：不读取规则。若 `Scope == Private`：`Kind = PrivateDefault`、`Outcome = Direct`、`Action = Direct`、`MatchedField = IpAddress`、`MatchedValue = 规范化 IP`，`Reason` 以 `global mode: ` 开头，不要求也不查询全局组（即使没配全局组也仍是 DIRECT）。否则读取 `RuleRuntimeState.GlobalGroup`：
   - 未设置/null/空白：`Kind = ModeGlobal`、`Outcome = Unavailable`、`Action = null`、`Group = null`，`Reason` 含 `no global proxy group` 与 `fail closed`；
   - 指定了不存在的 group：`Kind = ModeGlobal`、`Outcome = Unavailable`、`Action = RuleAction = Proxy(该名字)`、`Group = 该名字`、`Selection = null`，说明未定义；
   - group 存在：用 §6 选择节点；成功则 `Outcome = Proxy`、`Action = Proxy(group.Name)`、`Group = group.Name`、`ChosenNode`、`Selection` 均给出；无可用节点则 `Outcome = Unavailable`（`Group` 与 `Action = Proxy(name)` 保留，`ChosenNode = null`，`Selection.Status = Unavailable`）。`Kind` 始终为 `ModeGlobal`，`RuleAction` 为 null（Global 没有声明规则），规则相关字段均为 null，`Skipped` 为空。`Reason` 以 `global mode: ` 开头。domain-only 等 `Scope == Unknown` 的流在 Global 模式下不使用私有默认，按上述全局组路径处理。
4. **Rule 模式**：按 §4.2 扫描规则。命中后：
   - `DIRECT` → `Kind = Rule`、`Outcome = Direct`、`Action = RuleAction = Direct`（即便是 `MATCH` 也是显式规则直接命中，`PrivateDefault = false`）；`REJECT` → `Kind = Rule`、`Outcome = Reject`、`Action = RuleAction = Reject`（对私有目标同样如此）。
   - `PROXY(group)` 且 `rule.Type == MATCH` 且 `Scope == Private`：**私有默认**。`Kind = PrivateDefault`、`Outcome = Direct`、`PrivateDefault = true`、`Action = Direct`，但 `RuleIndex/RawRule/RuleType/RuleValue` 保留该 MATCH 规则，`RuleAction = Proxy(group)` 保留其声明动作，`Group/ChosenNode/Selection` 为 null，`MatchedField/MatchedValue` 为 null。即：结尾的全捕获 `MATCH,PROXY(g)` 不算“显式命中私有网段的规则”。
   - `PROXY(group)` 的其他情形（包括**非 MATCH** 的显式规则命中私有网段，或目标为 Public/Unknown）：用 §6 选择节点。成功 → `Kind = Rule`、`Outcome = Proxy`、`Action = RuleAction = Proxy(group.Name)`、`Group = group.Name`、`ChosenNode`、`Selection`；group 不可用 → `Kind = Rule`、`Outcome = Unavailable`、`Action = RuleAction = Proxy(group.Name)`、`Group = group.Name`、`ChosenNode = null`、`Selection = Unavailable 的选择对象，`Reason` 说明失败关闭（绝不降级为 DIRECT）。
5. **防御性 `Unmatched`**：若引擎没有匹配的规则（经验证的编译结果不可能发生，因为 MATCH 必须最后存在），返回 `Kind = MatchKind.Unmatched`、`Outcome = MatchOutcome.Unmatched`、`Available = false`，并携带 `Skipped` 与说明，调用方不应把它当 DIRECT。

补充：

- `Skipped` 只包含**匹配成功/终止之前**实际扫描过且因缺材料跳过的规则，按规则顺序排列；在 Direct 模式、受保护覆盖与 Global 模式下为空。
- 显式规则命中私有网段的 `PROXY`（如 `IP-CIDR,10.0.0.0/8,PROXY(g)`、`DST-PORT,443,PROXY(g)`）不受私有默认影响，这是“除非显式规则命中”的体现。只有 `MATCH,PROXY` 例外（见上）。
- **`Unavailable` 必须被视为失败关闭**：`Available` 为 false 时，调用方不得回退为直连。只有 `Direct/Reject/Proxy` 可执行。

`RuleMatchResult`（`sealed record`）字段：`Mode, Kind, Outcome, Scope, RuleIndex, RawRule, RuleType, RuleValue, RuleAction, Action, Group, ChosenNode, Selection, MatchedField, MatchedValue, Skipped, Reason`。其中：

- `RuleAction` 是**声明**的动作（Global/Direct/保护/私有默认覆盖时可能为 null 或与 `Action` 不同）；`Action` 是**实际生效**的动作。
- `RuleIndex` 是 0 起始的 RULE 序号；`RawRule` 是原文；`RuleType`/`RuleValue` 是规范化后的类型与值。
- 计算属性：`Available`（Outcome ∈ {Direct, Reject, Proxy}）、`ProtectedOverride`（Kind == ProtectedOverride）、`PrivateDefault`（Kind == PrivateDefault）。
- `SkippedRule(int RuleIndex, string RawRule, RuleType RuleType, string Value, string Reason)`。

## 5. 目标分类器（`DestinationClassifier`）

纯语法、无查表、无 DNS。输入 IP 先做 IPv4-mapped IPv6 解包和 scope id 剥离（与匹配一致）；`null` 为 `Unknown`。按顺序先查受保护集合、再查私有集合，其余为 `Public`：

| `DestinationScope` | 范围 |
|---|---|
| `Protected`（永远 DIRECT） | `0.0.0.0/8`（含 unspecified）、`127.0.0.0/8`、`169.254.0.0/16`、`224.0.0.0/4`（multicast）、`255.255.255.255/32`（broadcast）、`::/128`、`::1/128`、`fe80::/10`、`ff00::/8` |
| `Private`（默认 DIRECT） | `10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`、`100.64.0.0/10`、`fc00::/7` |
| `Public` | 上述之外的一切地址 |
| `Unknown` | 未提供 IP（例如只有 domain 或 process） |

- 公开 API：`Classify(IPAddress?)`、`IsProtected(IPAddress?)`、`IsPrivate(IPAddress?)`、`DescribeProtection(IPAddress?)`（返回命中的受保护 CIDR 文本或 null）。
- 只有上表列出的范围被识别：例如 `240.0.0.0/4`、IPv6 文档范围不属于 Protected/Private，分类为 Public。`IsPrivate` 只对 Private 为 true，对 Protected 为 false。
- 分类只看 IP。仅给出 `localhost` 这类域名而 IP 未知时是 `Unknown`，保护/私有默认不会触发，规则照常扫描（引擎不会解析该域名）。`IpWasResolved` 不影响分类。
- 保护覆盖与私有默认的完整优先级见 §4.3。分类结果也写入每个结果的 `Scope`。

## 6. 代理组与选择（`ProxyGroup` / `ProxyGroupSelector`）

`ProxyGroup { Name, Type (Manual|Latency|Fallback), Nodes (声明顺序的只读列表), SelectedNode }`。节点只能是 GROUP 声明中列出的名字；**组里永远没有 DIRECT/REJECT、数据集或其他组**（嵌套在编译期被拒绝）。`Groups` 按声明顺序暴露，`TryGetGroup(name, out group)` 大小写敏感，null 参数抛 `ArgumentNullException`。

选择输入是每次 `Match` 传入的不可变 `RuleRuntimeState`：

```csharp
var runtime = RuleRuntimeState.Empty
    .WithNode("hk-1", healthy: true, latency: TimeSpan.FromMilliseconds(42))
    .WithNode("jp-1", new NodeState(healthy: false))
    .WithManualSelection("manual", "jp-1")   // null 显式清除选择
    .WithGlobalGroup("fast");                // 仅 Global 模式使用；null/空白等价于未设置
```

- `RuleRuntimeState` 字段：`Nodes`（节点 → `NodeState(bool Healthy, TimeSpan? Latency = null)`）、`ManualSelections`（group 名 → 节点名或 null）、`GlobalGroup`。用 `With*` 生成新快照，不修改原对象。`NodeState` 的负延迟抛 `ArgumentOutOfRangeException`；节点名 null 抛 `ArgumentNullException`。未出现在 `Nodes` 的节点视为不健康且无延迟。`NodeState` 为不可变（get-only）记录。
- `Manual`：先看 `ManualSelections` 是否**存在**该 group 的键：存在则用其值（值为 null 表示明确没有选择；不合法成员也直接不可用），**不**回退到 GROUP 的默认 `selected`；键不存在时才用 GROUP 行的 `selected=`。没有任何候选时必须不可用，**不会**自动挑一个健康节点。**手动选择完全不看健康/延迟**（选中的节点可以是不健康或没有状态的）。
- `Latency`：只考虑 `Healthy == true` 且 `Latency != null` 的节点；取延迟最小者；并列取声明顺序靠前者；负延迟在 `NodeState` 构造时被拒；`TimeSpan.Zero` 是合法样本。不健康的节点即使延迟最低也不参与；无健康且有样本的节点 → 不可用。
- `Fallback`：按 `Nodes` 声明顺序取第一个 `Healthy == true` 的节点，忽略延迟大小；全部不健康/无状态 → 不可用。
- 任何类型没有可用节点时 `Status = GroupSelectionStatus.Unavailable`、`ChosenNode = null`、`IsAvailable = false`；`Selection` 仍返回完整候选解释。
- 选择结果 `GroupSelection { GroupName, GroupType, Status, ChosenNode, Reason, Candidates, IsAvailable }`；`GroupCandidate(Node, Healthy, Latency, Eligible, Note)`。`Eligible` 表示满足该策略的候选条件：manual 只有被选中的节点为 true；latency 为“健康且有延迟样本”；fallback 为“健康”（选中节点之后的健康节点也 Eligible=true，但 `Note` 说明排在其后）。`Note` 说明未选原因（不健康、无延迟样本、延迟更高、非成员等）。`Reason` 说明选择或不可用的原因。
- `ProxyGroupSelector.Select(group, runtime)` 可直接调用（`runtime == null` 等价 `RuleRuntimeState.Empty`；`group == null` 抛 `ArgumentNullException`）。`RuleEngine.Match` 内部用同一入口。

## 7. 数据集（本地、内容寻址、不可变）

没有任何网络下载、远程订阅、订阅 URL 或代码执行；`Metadata.Source` 只是描述性字符串，不会被访问。数据集只能由调用方在代码中构造并通过 `RuleEngineOptions` 传入。

### 7.1 元数据

`DatasetMetadata(string name, string version, string source, string sha256, string license)`，只读属性 `Name, Version, Source, Sha256, License`：

| 字段 | 规则 |
|---|---|
| `Name` | `[A-Za-z0-9][A-Za-z0-9._-]{0,63}`；跨 GEOIP/GEOSITE/RULE-SET 三类列表**大小写不敏感唯一**；查找 RULE-SET 时大小写不敏感 |
| `Version` | trim 后 1..64 个可打印字符（无控制字符） |
| `Source` | trim 后 1..512 个可打印字符；描述用，不抓取 |
| `Sha256` | 恰好 64 个十六进制字符；构造时 trim 并转小写；必须等于数据集的规范内容哈希 |
| `License` | trim 后 1..256 个可打印字符 |

`DatasetMetadata.ComputeSha256Hex(IEnumerable<string> canonicalLines)`：用 `\n` 连接各行（无尾随换行）、UTF-8 编码后取 SHA-256，输出小写十六进制。空列表的哈希即空字符串的 SHA-256（`e3b0c442…`）。`DatasetMetadata.IsSha256Hex(string?)` 只接受 64 个小写十六进制字符。

### 7.2 规范内容哈希

每个数据集类都提供 `ComputeContentHash(entries)` 与 `Create(name, version, source, license, entries)`（后者按内容算哈希并构造元数据）。`Create`/`ComputeContentHash` 的 `entries` 为 null 抛 `ArgumentNullException`；列表中有 null 条目抛 `RuleDatasetException`。任何元数据/内容校验失败都抛 `RuleDatasetException`（`sealed`，`Exception` 子类）；元数据为 null 或 entries 为 null 的构造调用抛 `ArgumentNullException`。

规范行格式（每行 UTF-8；条目按**序数**排序后以单个 `\n` 连接，无尾随换行）：

| 数据集 | 规范行 |
|---|---|
| `GeoIpDataset`（`GeoIpEntry`） | `GEOIP:<大写COUNTRY>:<规范CIDR>` |
| `GeoSiteDataset`（`GeoSiteEntry`） | `GEOSITE:<小写site>:<Domain\|DomainSuffix\|DomainKeyword>:<规范化值>` |
| `RuleSetDataset`（`RuleSetEntry`） | `RULESET:<大写规则类型关键字>:<规范化值>`，如 `RULESET:IP-CIDR:203.0.113.0/24` |

- 哈希与条目录入顺序无关（排序后计算），但 `Entries` 保留传入顺序（RULE-SET 求值顺序、GeoSite 条目顺序即此顺序）。
- `new XxxDataset(metadata, entries)` 在加载时重新计算内容哈希并与 `metadata.Sha256` 比较，不匹配即抛 `RuleDatasetException`（消息含 `integrity`、数据集名和期望哈希）；任何元数据/条目被改动而元数据未同步都会在构造时被拒。`Metadata`、`Entries` 均为只读视图；数据集实例不可变。
- `GeoIpDataset.ContainsCountry(country)`（大小写不敏感）、`GeoIpDataset.Matches(country, IPAddress?)`；`GeoSiteDataset.ContainsSite(site)`（大小写不敏感）、`Matches(site, domain?)`（domain 先规范化，再按 site 精确相等过滤后按条目的 Domain/DomainSuffix/DomainKeyword 语义匹配）；`RuleSetDataset.Entries` 提供 `RuleSetEntry { Type, Value }`。

条目构造校验（都抛 `RuleDatasetException`，除了 null CIDR 对象抛 `ArgumentNullException`）：

- `GeoIpEntry`：`IpCidr` 或 CIDR 字符串（严格，前缀必须显式；主机位清零）；国家码 1..16 个 `[A-Za-z0-9_-]`，规范化为大写。
- `GeoSiteEntry(site, GeoSiteMatchKind, value)`：site 同 §2.1 的 site 规则并小写；`Domain` 值同 DOMAIN（不允许前导点）；`DomainSuffix` 同 DOMAIN-SUFFIX（允许一个前导点）；`DomainKeyword` 同 DOMAIN-KEYWORD；值规范化为小写；未知枚举值抛异常。
- `RuleSetEntry(RuleType, value)`：仅允许 `Domain, DomainSuffix, DomainKeyword, IpCidr, IpCidr6, DstPort, ProcessName`（`Match/GEOIP/GEOSITE/RULE-SET` 及其他值均拒绝）；值校验与规范化同 §2.1（包括 IP-CIDR 仅 IPv4、IP-CIDR6 仅 IPv6、端口 1..65535）。

### 7.3 配置与内置数据集

`RuleEngineOptions { GeoIpDatasets, GeoSiteDatasets, RuleSets }` 三个 `IReadOnlyList<...>`；默认值分别是 `BuiltInDatasets.GeoIpDatasets` / `.GeoSiteDatasets` / `.RuleSets`（`RuleEngineOptions.Default` 等价于无参 `Compile`）。所有列表整体替换、不追加。选项在编译时快照为数组，因此之后的列表变更不影响已编译引擎。

`BuiltInDatasets`（全部 `Version = "1"`、`Source = "builtin:tsubasa-sharp/rules"`、`License = "AGPL-3.0-only"`；内容只使用 RFC 2606 域名与文档 IP 段）：

| 数据集名 | 内容 |
|---|---|
| `builtin-geoip` | `CN: 203.0.113.0/24`，`US: 198.51.100.0/24`，`DE: 192.0.2.0/24`，`JP: 2001:db8:1::/48` |
| `builtin-geosite` | site `example`：`example.test`（Domain）、`example.org`（DomainSuffix）、`example-docs`（DomainKeyword）；site `ads`：`ads.example.test`（DomainSuffix） |
| `builtin-example` | `DOMAIN-SUFFIX ads.example.test`；`IP-CIDR 203.0.113.0/24` |

内置列表与其中 `Entries` 都是只读集合（尝试修改抛 `NotSupportedException`）。内置数据只是可运行的示例，不是真实 GeoIP/GeoSite 数据库；接入真实数据的责任在调用方（构造本地数据集），不在本库。

## 8. 运行时重载与并发

```csharp
var holder = new ReloadableRuleEngine(RuleEngine.Compile(source).Engine!);
RuleCompileResult result = holder.Reload(newSource, options);
RuleEngine active = holder.Current;               // 完整、不可变的引擎实例
RuleMatchResult match = active.Match(context, RoutingMode.Rule, runtime);
```

- `ReloadableRuleEngine(RuleEngine engine)` 不接受 null（`ArgumentNullException`）；`Current` 通过 `Volatile.Read` 读取；`Reload` 先完整编译（不触碰 `Current`），只有 `result.Success` 才用 `Volatile.Write` 一次性换入新引擎，然后返回该 `RuleCompileResult`。失败时候选引擎根本没被发布，旧引擎及其所有快照原样可用。
- 每次 `Reload` 使用**该次调用**传入的 `options`（缺省用默认内置数据集）；选项不跨调用记忆。失败的重载不会改变当前引擎或其选项。
- `RuleEngine.Match` 无锁、无共享可变缓存，可在任意多线程上并发调用。读线程应先把 `holder.Current` 读入局部变量并在同一次决策中一直使用该快照，避免两次读取之间发生重载导致结果拼接；一个快照的匹配结果永远只属于该快照的规则与选项。
- 多个线程同时 `Reload` 时每次成功写入都是原子的完整引擎，最终 `Current` 是其中某次成功编译的结果；库不保证并发重载的调用顺序（需要顺序语义的调用方应自行串行化 `Reload`）。读线程始终只会看到完整引擎（旧的或新的），不会看到半构造状态。
- 旧引擎实例在重载后仍可继续用于已持有它的调用方；`RuleMatchResult` 中嵌入的 `Selection`/`Skipped` 均为只读快照。

## 9. 公共 API 速查（`namespace TsubasaSharp.Rules`）

| 类型 | 要点 |
|---|---|
| `RuleEngine` | `static Compile(string? source, RuleEngineOptions? options = null)`；`Rules`、`Groups`（只读）、`TryGetGroup`、`Match(RuleMatchContext, RoutingMode mode = Rule, RuleRuntimeState? runtime = null)` |
| `RuleCompileResult` | `Engine`、`Diagnostics`、`Success` |
| `RuleParser` / `RuleParseResult` / `ParsedGroup` / `ParsedRule` | 公开的纯解析入口与结构化结果；`RuleParser.Parse(string? source)` |
| `RuleDiagnostic` / `RuleErrorCodes` | 诊断记录与稳定代码常量 |
| `CompiledRule` | `Index, Type, Value, Action, NoResolve, RawRule, Line, Column, Cidr, Port` |
| `RuleMatchContext` / `MatchContextFlags` | 输入事实、`KnownFields`、三个工厂 |
| `RuleMatchResult` / `SkippedRule` | 完整解释（见 §4） |
| `RoutingMode` / `MatchKind` / `MatchOutcome` / `DestinationScope` / `MatchField` | 枚举（见 §4–§5） |
| `RuleType` / `RuleAction` / `RuleActionKind` | `RuleAction.Direct`、`RuleAction.Reject`、`RuleAction.Proxy(name)` |
| `IpCidr` | `TryParse` / `Parse`（抛 `FormatException`）、`Network, PrefixLength, IsIPv4, IsIPv6, Contains(IPAddress?)` |
| `DestinationClassifier` | `Classify` / `IsProtected` / `IsPrivate` / `DescribeProtection` |
| `ProxyGroup` / `ProxyGroupType` / `ProxyGroupSelector` | 见 §6 |
| `GroupSelection` / `GroupCandidate` / `GroupSelectionStatus` / `NodeState` / `RuleRuntimeState` | 选择结果与运行时输入 |
| `DatasetMetadata` / `RuleDatasetException` | 元数据与异常 |
| `GeoIpDataset` / `GeoIpEntry` / `GeoSiteDataset` / `GeoSiteEntry` / `GeoSiteMatchKind` / `RuleSetDataset` / `RuleSetEntry` | 本地数据集（§7） |
| `BuiltInDatasets` / `RuleEngineOptions` | 内置示例数据与编译选项 |
| `ReloadableRuleEngine` | `Current`、`Reload(source, options = null)` |

`IpCidr.Parse` 对非法文本抛 `FormatException`（仅该低层解析 helper；`RuleEngine.Compile`/`RuleParser.Parse` 对任意源文本不抛异常）。`RuleDatasetException` 的公开构造器为 `(string message)` 与 `(string message, Exception innerException)`。其余构造器参数的空值会在 XML 注释或异常中说明：`Match(null)` → `ArgumentNullException`、`ProxyGroupSelector.Select(null, ...)` → `ArgumentNullException`、`RuleAction.Proxy(null/空白)` → `ArgumentException`。

## 10. 测试与验证

测试项目 `tests/TsubasaSharp.Rules.Tests`（xunit，启用 `TreatWarningsAsErrors`），覆盖：

- **ParserTests**：注释/空白/BOM/CRLF、大小写、GROUP 属性与列号、字段缺失/多余、PROXY 语法与保留名、`no-resolve` 允许/禁止、值格式、tab 列号、确定性排序、畸形输入不抛异常。
- **ValidationTests**：未知类型/动作/组/数据集；MATCH 缺失、重复、非末尾；重复 group、节点嵌套、`selected` 约束；选项级数据集列表校验；错误定位到列。
- **MatchingTests**：全部 11 种规则的正反例；首命中；后缀点边界；IPv4/IPv6 CIDR 边界（含 /0、/32、/128 与主机位规范化）；IPv4-mapped IPv6 与 scope id；端口边界；进程名大小写与未知进程；`no-resolve` 跳过及解释；GEOIP/GEOSITE/RULE-SET 的内置与自定义数据集、部分求值跳过；上下文字段与校验。
- **GroupSelectionTests**：manual/latency/fallback 的选择、不可用、全部不健康、无延迟样本、并列、未知节点、空运行时、运行时覆盖/清除、不可变运行时辅助。
- **ModeAndProtectionTests**：分类器边界表（Protected/Private/Public）、受保护覆盖在 Rule/Global 模式下的优先级、Direct 模式、Global 模式各分支（已配置/未配置/未知全局组/组不可用/私有默认）、Rule 模式私有默认、MATCH PROXY/DIRECT/REJECT、显式私有规则、`Skipped` 报告。
- **DatasetTests**：元数据合法/非法、哈希已知向量、三种数据集的规范行/排序无关哈希、篡改内容或元数据在构造时失败、条目校验、只读暴露、内置数据、自定义选项与重复数据集诊断。
- **ReloadAndConcurrencyTests**：成功/失败重载、旧引擎不变、重复失败诊断一致、按调用传选项；只读引擎表面；共享引擎 6000 次并发匹配；并发读 + 重载（读线程只会看到完整引擎，且其结果与该快照的规则一致）；并发重载后 `Current` 是完整引擎。
- **FuzzTests**：1500 个确定性随机/畸形源（含有效文档）的解析与编译不抛异常、诊断行列结构化、成功引擎不变量成立；300 个随机有效文档在三种模式与随机运行时/上下文下的匹配结果和解释一致。

本地验证命令（Windows，.NET SDK 11.0.101）：

```bash
~/.dotnet/dotnet.exe build src/TsubasaSharp.Rules/TsubasaSharp.Rules.csproj -c Debug --nologo
~/.dotnet/dotnet.exe test tests/TsubasaSharp.Rules.Tests/TsubasaSharp.Rules.Tests.csproj -c Debug --nologo
```

结果：库 Debug 构建 0 warning / 0 error；测试 **342 通过，0 失败，0 跳过**（2026-12-25，本切片开发分支）。未进行 NativeAOT 实际发布（项目已开启 AOT/trim 分析器）、未做性能基准。

## 11. 明确未做 / 边界

- **远程 RULE-SET 与任何订阅下载明确不在范围内**：没有 URL 拉取、定时更新、签名订阅、缓存目录或文件加载器；RULE-SET 只能引用 `RuleEngineOptions.RuleSets` 中的本地不可变数据集。数据集通过代码构造；`Source` 字段不触发任何网络行为。
- 不支持 Clash/Mihomo YAML 或 rule-provider 文本；本库的语法就是 §2 的自有文本格式。不解析代理协议、不管理代理节点本体（节点只是名字）。
- 不实现 DNS、连接跟踪、进程嗅探/MAC 识别、真实 GeoIP/GeoSite 数据库（内置仅是文档示例，不是真实地理数据）。没有 DNS 缓存或延迟/健康探测：延迟与健康状态由调用方通过 `RuleRuntimeState` 提供，库不做探测或定时器。
- 不提供结果缓存或记忆化；每次 `Match` 都线性扫描规则与数据集条目（设计目标是正确、可解释与确定性，未做性能调优）。
- 不包含持久化/序列化（规则文本或数据集的文件、JSON、数据库读写）与 UI/应用接线；`TsubasaSharp.slnx` 未由本切片修改，集成方需要把 `src/TsubasaSharp.Rules/TsubasaSharp.Rules.csproj` 与 `tests/TsubasaSharp.Rules.Tests/TsubasaSharp.Rules.Tests.csproj` 加入解决方案。未修改 `Directory.Build.props`、`Directory.Packages.props`、`docs/PLAN.md` 或 `PROJECT-CARDS.md`。
- 仅列出的受保护/私有范围参与分类（见 §5）；其他特殊用途地址段（如 240/4、IPv6 文档段）不特殊对待。仅 IP 可分类；domain-only 不触发保护/私有默认。
- `no-resolve` 不会触发 DNS（引擎永远不触发）；其唯一可观察差异是跳过原因前缀及对 RULE-SET 条目求值的传播。不实现“解析后重试”之类的两阶段语义。
- `Unmatched` 是防御性分支，合法编译结果不可达（MATCH 必须在最后且恰好一次）；测试直接覆盖的是其他不可达防御语义（如缺失全局组时 Unavailable），`Unmatched` 的引擎级触发未通过公开入口可达，仅由代码路径与不变量保证。
- 并发：`Match` 与 `Current` 读线程安全；并发 `Reload` 不提供顺序保证（见 §8）。
