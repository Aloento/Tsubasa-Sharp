# 故障排查

> 最后更新：2026-12-25 · 状态：预览版手工排查；有离线 `doctor` 与只读 `status` 基线，**没有自动诊断或自动修复**

**简体中文** · [English](../en/troubleshooting.md)

## 先分清症状属于哪一层

当前没有安装后的服务、TUN 或系统 Helper；`doctor` 只做离线预检，`status` 只读状态文件，都不能检查这些项。先确认问题发生在：SDK 构建、CLI 参数、档案校验、UI 启动子进程、本地 SOCKS5/HTTP/relay 网络，还是系统代理管理。按下面的步骤检查；不要为了“让预览像产品一样工作”去手工创建 TUN、路由或防火墙规则。

## 常见症状速查

| 症状 | 先检查什么 | 处理/边界 |
|---|---|---|
| `unknown command '…'` 或记错命令 | 已提交命令为 `client`/`server`/`relay`/`socks5` 与 `version`/`doctor`/`status`（以及顶层 `--version`） | `--help` 查看真实命令；已交付面没有 `setup`/`upgrade`/`rollback`。工作树未提交预览可能出现在帮助中，但未验收，也不当作可用命令 |
| 退出码 `2` | 缺少必需选项、未知选项、无效端口/数值、缺少口令或参数格式 | 看 stderr 的首行错误和通用帮助；IPv6 地址要写 `[host]:port` |
| 退出码 `1` | 运行时致命错误（端口占用、口令缺失、档案无效、网络/监听失败），或 `doctor` 任一已执行检查失败 | 查看 stderr 与 doctor 报告；仅诊断时可设 `TSUBASA_DEBUG=1` 打印异常堆栈；不要把未审查日志公开 |
| 构建失败 | `dotnet --version` 是否为 [global.json](../../global.json) 中的 11.0.101 系列 | 用匹配的 SDK；若 `dotnet` 不在 PATH，使用实际 SDK 路径 |
| UI 提示找不到 CLI | 是否已构建 CLI、`TSUBASA_CLI_PATH` 是否指向真实文件 | 构建后重启 UI，或指向 `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll`（或 `.exe`） |
| UI 启动时提示需要口令 | 仪表盘内存口令或档案指定环境变量是否为空 | 在掩码输入框保存，或设置正确的环境变量；改口令后先停止再启动 |
| 档案列表出现“无效/已跳过” | JSON 字段、版本、枚举大小写、重复键、字节大小 | 依据错误修正或从备份恢复；不要把有效档案覆盖成无效内容 |
| 会话一直 Connecting 或报超时 | UI 日志中 CLI 启动失败/端口占用/就绪事件；默认 ready 超时 10 秒 | 查 CLI 是否能直接 `--help`；查端口与档案端点；停止后重试，见[客户端界面](client-ui.md) |
| 本地 SOCKS5/HTTP 客户端连上却无法访问网站 | relay 是否启动、UDP 是否可达、口令/混淆是否一致、应用是否真的使用代理、目标端口/类型 | SOCKS5 仅 CONNECT，HTTP 仅 CONNECT 或单请求 absolute-form 明文 HTTP；不支持 keep-alive/升级。DNS 不接管；UDP 被阻断时此载体可能不可用；见[代理模式](proxy-modes.md) |
| 设置页系统代理出错或状态异常 | 后端是否支持、恢复账本是否损坏、系统代理是否被其他程序改了、捕获是否已武装但等待引擎就绪 | 不要手工删账本；先读[恢复说明](uninstall-recovery.md)，检查系统代理实际设置。真实 OS 行为未实测 |
| 找不到 TUN/DNS/规则开关 | 当前没有产品接线 | 见 [TUN、DNS 与规则](tun-dns-rules.md)；没有可修复的“隐藏选项” |

## 定位步骤

### 1. 用帮助与退出码确认命令面

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --help
```

帮助返回 0，列出当前可用选项。无参数、未知命令或解析错误返回 2，stderr 会先给出具体原因；致命错误返回 1。顶层 `--version`（等同 `version` 命令）现在可用，只报告版本信息，不检查更新。若退出码与帮助提示都正常，再排查运行时监听与网络。

### 2. 用 `version`/`doctor`/`status` 缩小范围

- `version` 查看版本、构建提交与运行时；`doctor --check` 是命令执行入口（也可先用 `doctor --help` 查看参数）。`doctor` 默认做运行时/可执行文件/密码学等离线自测；显式提供 `--profile PATH` 可做严格档案只读校验，提供 `--listen ADDR` 可做默认 UDP 或指定协议的本机绑定预检。`--check` 只输出报告而不执行修复。退出码 0 表示已执行检查通过，1 表示任一失败，2 是用法错误。它不会访问网络、读取档案命名的口令环境变量、检查系统服务或证明安装完整。
- `status` 只读状态文件：默认文件缺失时输出 `stopped`/`state_file_missing`，**不是**对真实进程、端口或 systemd 的探测；已提交基线没有服务写入该文件。工作树未提交的 `serve` 预览自称会写它，但尚未验收、不是已交付服务管理。只有其他程序用该约定写入状态时，它才报告文件内容。
- 如果 `doctor` 的某项为 `skipped`/`notRun`，表示未请求或当前运行时无法检查，不等于通过。完整字段与退出码见 [CLI 的 doctor](cli.md#doctor离线预检)与 [status](cli.md#status只读状态文件)。

### 3. 处理档案与密码

档案文件有效期会被严格检查：`schema` 必须是 `tsubasa-sharp.client-profile`，`version` 必须是 1，字段为 camelCase 且不可多、不可重、不可缺，上限 16 KiB；`harq: true` 时 `fecRepairs` 必须大于 0；口令环境变量名必须匹配 `[A-Z][A-Z0-9_]{0,127}`。完整约束见[配置与本地数据](configuration.md)。

如果 `socks5 --profile PATH` 报口令缺失，它只会读取档案指定的环境变量（或在显式 `--password` 时使用该值），不会自动回退到 `TSUBASA_PASSWORD`。检查当前终端/应用进程的环境变量是否已设置且非空。任务级的临时变量在新终端中通常不存在，需要在启动 UI 的环境中重新设置。

UI 目录中损坏的档案会被显示并跳过，其他有效档案仍可用；应用不会静默覆盖。若必须手工修复，先保留原文件副本，并不要写入真实口令。

### 4. 检查会话启动

UI 的“启动”会经 CLI 定位顺序启动本地 `socks5 --profile … --control` 子进程。确认：

- 当前有活动档案且档案有效；
- CLI 可被发现（构建后在仓库的 `src/TsubasaSharp.Cli/bin/Release/net11.0` 中，或设置 `TSUBASA_CLI_PATH`）；
- 档案监听端口未被其他程序占用，默认本地监听为 `127.0.0.1:1080`；
- UI 日志里有 `ready` 与端点；若 10 秒内没有 ready，会失败并显示错误；
- 连接建立后修改口令或档案不会自动重启，需要先停止再启动。

命令行运行时，结构化的 `ready`/`stats`/`stopped` 只在 `socks5 --control` 的 stdout 出现；普通日志总在 stderr。不要依赖 stdout 抓日志。

### 5. 检查混合代理与 relay 实验链路

- 两个进程使用同一口令与同样的混淆设置；一边 `--obfs` 一边未开、或 `--obfs-prefix` 不同都会失败。
- `socks5` 用 UDP 连接 `--server` 指定的 relay；检查地址/端口、UDP 防火墙与是否被网络阻断。`relay` 用 TCP 向目标发起连接。
- 客户端要配置为显式使用该本地代理地址；例如 HTTP 代理的 HTTPS 流量应走 `CONNECT`，普通 HTTP 只能是单请求 absolute-form。许多应用会默认本地解析域名；当前没有 TUN/DNS 接管，无法强制应用把域名交给代理。真实浏览器、系统代理与 HTTP 桥的端到端兼容尚未验收。
- SOCKS5 只支持 TCP CONNECT，HTTP 支持 CONNECT 与单请求明文 HTTP；两者都没有客户端认证，BIND/UDP ASSOCIATE、keep-alive 与协议升级会被拒绝/不支持。不要把无认证监听绑定到非回环地址。
- 如果 `--profile` 的 FEC/HARQ/重排设置没有加速，这是预期：这些字段在本地 SOCKS5/HTTP 代理流模式下被忽略并在 stderr 警告。当前也没有已交付的自动载体切换或产品级性能保证。

本地双进程拓扑示例见 [CLI 命令参考](cli.md)；未通过真实端到端网络验收时，不要把“本机端口在监听”当作互联网可用。

### 6. 系统代理异常与恢复

已提交协调器在停止时开启只会武装下一次会话的捕获，引擎就绪后才应用，并在停止/失败/释放时尝试恢复。若状态为“不支持”，该构建/环境没有可用后端；若出现恢复提示或错误，按[卸载、清理与恢复](uninstall-recovery.md)处理：**不要直接删除 `system-proxy-ledger.json`**。账本损坏时管理器会保留文件并报错；原始设置被其他程序改过时，恢复会跳过并保留用户设置。真实 OS 启用/停用/恢复未实测，只有假后端/ViewModel 测试；不能用当前预览证明系统代理一定还原。`48d7033` 与 `6c93eb5` 修正了源码层代理角色报告和生命周期协调，但看到“支持”仍不代表真实系统代理经过实测。`Running` 要求捕获已激活、覆盖 HTTP/HTTPS 且收到近期 stats 健康证据，不只是本地端点就绪。

### 7. 日志与隐私

CLI 日志写到 stderr，UI 最多保留 500 条、每条最长 1024 字符的控制面日志，已由控制器按已认识的秘密模式脱敏，但不保证识别任意格式的秘密。不要在公开 issue/聊天中粘贴含真实服务器、环境变量、口令或私人网络信息的原始日志；先按[安全与隐私](security-privacy.md)检查并删减。`TSUBASA_DEBUG=1` 只应在本机排查时短时开启。

## 如果问题仍存在

确认你使用的是[验证状态](verification.md)中记录的切片，而不是期待完整 v1.0。当前没有官方发布支持渠道或自动回滚；若验证显示某项能力仅为规划或库切片，正确结论是该能力尚不可用，而不是通过非文档参数强行启用。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
