# 故障排查

> 最后更新：2026-12-25 · 基线 `b9db154` · 状态：手动预览排障；有离线 `doctor`、只读 `status` 与签名 Linux rollout 命令，**没有自动诊断或自动修复**

**简体中文** · [English](../en/troubleshooting.md)

## 先判断在哪一层

CLI 包含 `setup server`/`serve`、前台提权 `tun --profile` 与签名 rollout 命令，但不安装或启动系统服务，Linux 打包脚本也没有在本环境执行。`doctor` 只做离线预检，`status` 只读 `serve` 写的状态文件，都不检查服务或实时网络。先判断问题在 SDK 构建、CLI 参数、档案校验、UI 子进程启动、本地 SOCKS5/HTTP/relay 网络、系统代理管理器、setup/serve/状态文件、提权 TUN，还是签名 rollout。用下面的检查；不要手建 TUN 路由或防火墙规则让预览假装是成品。

## 常见症状

| 症状 | 先检查 | 行动/边界 |
|---|---|---|
| `unknown command '…'` 或记错命令 | 已提交：`client`、`server`、`relay`、`socks5`、`tun`、`version`（或 `--version`）、`doctor`、`status`、`setup server`、`serve`、`share inspect|export|qr`、`upgrade`、`rollback`、`rollout status|recover|bootstrap` | 运行 `--help` 查看当前用法。没有顶层安装命令或 `bench`；`setup server` 只写文件；rollout/TUN 需要权限、本地信任材料或打包输入 |
| 退出码 `2` | 缺必填选项、未知选项、端口/数字无效、缺密码、参数格式错误 | 先读第一条 stderr 错误与通用帮助；IPv6 写 `[host]:port` |
| 退出码 `1` | 运行期致命错误（端口占用、缺密码、档案无效、网络/监听失败），或任一已执行的 `doctor` 检查失败；`setup` 创建失败；`share` 校验失败；`serve` 配置/监听/状态/运行失败 | 读 stderr；`--json` 模式查看 error schema/code。只诊断时短暂设 `TSUBASA_DEBUG=1` 打印异常栈；不要发布未经审查的日志或机密 |
| 构建失败 | `dotnet --version` 是否在 [global.json](../../global.json) 选择的 11.0.101 特性带？ | 用匹配 SDK；`dotnet` 不在 PATH 时调用实际路径。Linux 打包还需 clang/zlib 头文件 |
| UI 说找不到 CLI | CLI 构建了吗？`TSUBASA_CLI_PATH` 指向真实文件吗？ | 构建并重启 UI，或指向 `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll`（或 `.exe`） |
| UI 要求密码 | Dashboard 内存密码或档案环境变量缺失？ | 在掩码字段输入，或设置正确环境变量；更改前先停止 |
| 档案列表显示无效/跳过文件 | JSON 字段、版本、枚举大小写、重复键、文档大小 | 按报告错误修复或恢复备份；不要用无效内容替换有效档案 |
| 会话停在 `Starting` 或超时 | UI 日志中的 CLI 启动失败/端口占用/ready 事件；默认就绪超时 10 秒 | 检查 CLI 自己能否打印 `--help`；检查端点与端口；停止重试。`EngineReady` 不等于已捕获；见[客户端界面](client-ui.md) |
| `setup` 拒绝写入，或 JSON 没有 share URI | 已有配置/URI/PNG 需 `--force`；路径冲突；URI 超 2331 字节；`--json` 有意省略机密 | 用新路径或显式 `--force`；自动化用 `--uri-file` 取得机密 URI。配置/URI/PNG 都按凭据处理；见 [setup 约定](cli.md) |
| `serve` 退出 1 或 `status` 说 `unknown` | 配置严格性、端口权限/占用、状态文件路径可写性、PID 新鲜度 | 前台运行 `serve` 并读 stderr；检查状态文件与 `status --json`；`running` 需要新鲜心跳且 PID 存活匹配。`unknown`/`stopped` 是状态文件报告，不是网络探测 |
| share 导入/QR 失败 | URI 完整性/版本/标志、文件 UTF-8 与大小、输出冲突、QR 2331 字节上限 | UI 只接受粘贴文本或单 URI UTF-8 文件（64 KiB）；仅对命名的 ID 确认覆盖。CLI `--json` 省略机密；`share qr --png` 除非 `--force` 拒绝已有文件。不要把真实 URI 粘贴进报告 |
| 本地 SOCKS5/HTTP 客户端连上但站点失败 | relay 在运行吗？UDP 可达吗？密码/混淆一致吗？app 真在用代理吗？目标类型/端口？ | SOCKS5 只支持 CONNECT；HTTP 支持 CONNECT 或单个 absolute-form 明文 HTTP 请求，无 keep-alive/升级。DNS 不被接管；UDP 被阻断的路径可能不可用。见[代理模式](proxy-modes.md) |
| 设置页系统代理报错或状态异常 | 后端受支持吗？账本损坏吗？其他程序改过 OS 代理吗？捕获已武装但等待引擎就绪吗？ | 不要手删账本；按[恢复说明](uninstall-recovery.md)操作，检查 OS 实际设置。Windows 有选择性真实 WinINet 回环检查；Linux/macOS 未实测，无浏览器/HTTPS E2E |
| 桌面 UI 没有 TUN/DNS/规则开关 | 未接入 UI | 前台提权 CLI `tun --profile` 是唯一 TUN 入口，未做真实特权运行验收。见 [TUN、DNS 与规则](tun-dns-rules.md) |

## 诊断步骤

### 1. 用帮助与退出码确认命令面

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --help
```

帮助退出 0 并列出当前选项。无参数、未知命令或解析错误退出 2，先在 stderr 给出具体原因；致命错误退出 1。顶层 `--version` 等价于 `version` 命令，它只报告版本信息，不检查更新。帮助与退出码正常后，再检查监听与网络。

### 2. 用 `version`/`doctor`/`status` 缩小问题

- `version` 报告程序版本、构建提交与运行时。默认 `doctor` 运行离线运行时/可执行文件/密码学自测；显式 `--profile PATH` 做严格只读档案校验，`--listen ADDR` 按默认 UDP 或指定协议做本地绑定预检。`--check` 是只报告自动化模式，不修复。退出 0 表示已执行检查通过，1 任一失败，2 用法错误。它不访问网络、不读取档案命名的密码环境变量、不检查系统服务，也不证明安装完整。
- `status` 只读状态文件。已提交 `serve` 是写入者：仅绑定后写 `running`，每 5 秒刷新，干净 Ctrl+C 写 `stopped`。默认文件缺失得到 `stopped`/`state_file_missing`（不是对进程、端口或 systemd 的探测）。超过 30 秒为 `unknown`/陈旧；`running` 还要求存活 PID 与记录的启动时间匹配。`health=unknown` 从 serve 复制，不是 look-site 探测。监听器证据始终 `not-checked`；服务管理器证据为 `unsupported`。
- `doctor` 的 `skipped`/`notRun` 表示未请求或当前运行时不可用，不是通过。完整字段与退出码见 [CLI 参考](cli.md)。

### 3. 修复档案与密码问题

档案校验严格：`schema` 必须是 `tsubasa-sharp.client-profile`、`version` 为 1，camelCase 字段不允许额外/重复/缺失，限制 16 KiB。`harq: true` 要求 `fecRepairs` 大于 0。密码环境变量名必须匹配 `[A-Z][A-Z0-9_]{0,127}`。完整规则见[配置与本地数据](configuration.md)。

若 `socks5 --profile PATH` 报缺密码，它只读档案命名环境变量（或显式 `--password`），不会回退 `TSUBASA_PASSWORD`。确认该终端/UI 进程中变量存在且非空。只在某个终端临时设置的变量，新启动的 UI 通常看不到。

UI 目录里的无效文件会显示并跳过，有效档案仍能加载；app 不静默覆盖它们。若必须修复，先备份原文件，绝不在其中存真实密码。UI 的 share 导入若发现派生 ID 冲突，会先请求覆盖确认；失败信息在页面显示，不写入内存密码。

### 4. 检查会话启动

UI 的启动命令通过 CLI 发现机制启动本地 `socks5 --profile … --control` 子进程。确认：

- 存在活动、有效档案（或先导入 share URI/文件）；
- CLI 可发现（构建后在仓库 `src/TsubasaSharp.Cli/bin/Release/net11.0`，或设 `TSUBASA_CLI_PATH`）；
- 档案监听端口空闲；默认本地监听 `127.0.0.1:1080`；
- UI 日志有 `ready` 和端点；10 秒内没有 ready 则启动失败并报错；
- 连接中改密码/档案不会自动重启；先停止再启动。

直接运行 CLI 时，结构化 `ready`/`stats`/`stopped` 只在 `socks5 --control` 的 stdout 出现；普通日志始终走 stderr。不要从 stdout 解析日志。

### 5. 检查混合代理/relay 实验

- 两端需要相同密码与混淆设置；只在一端开 `--obfs` 或 `--obfs-prefix` 不同会失败。
- `socks5` 向 `--server` 的 relay 发 UDP；检查地址/端口、UDP 防火墙和阻断。`relay` 向目标开 TCP。
- 在客户端 app 里显式使用这个本地代理地址；HTTP 代理下 HTTPS 应使用 `CONNECT`，明文 HTTP 只支持一个 absolute-form 请求。许多 app 默认本地解析域名；没有 TUN/DNS 捕获时，预览不能强迫 app 把主机名交给代理。真实浏览器、OS 代理与 HTTP 桥端到端兼容性尚未验收。
- SOCKS5 仅 TCP CONNECT；HTTP 仅 CONNECT 与单请求明文 HTTP。两者都没有客户端鉴权，BIND/UDP ASSOCIATE、keep-alive 与协议升级被拒绝或不支持。不要把无鉴权监听绑到回环之外。
- 如果档案的 FEC/HARQ/reorder 没有提速，是预期：本地 SOCKS5/HTTP 代理流模式忽略它们并给 stderr 警告。也没有已交付的自动 carrier 切换或产品级性能保证。

两进程回环拓扑见 [CLI 命令参考](cli.md)。在真实端到端网络验收前，本地端口开放不是互联网可用的证明。

### 6. 检查 setup、serve 与 share 状态

- `setup server` 在严格服务端配置（`tsubasa-sharp.server.config` v1）里生成随机 32 字节密码，文本模式还会显示 share URI 和终端 QR。已有配置/URI/PNG 路径除非 `--force` 否则拒绝；config、URI、PNG 必须是三个不同路径；URI 超过 2331 字节会在写入前失败。`--json` 永不含 URI、密码、QR 或载荷，因此自动化需要机密时用 `--uri-file PATH`。`setup` 不安装/启动服务、不改防火墙、不探测 look-site。如果通告主机回退到 `127.0.0.1`，文本警告会说明仅本机；远端可达需显式 `--host`/`--listen`。见 [CLI 参考](cli.md)。
- `serve --config PATH [--state-file PATH]` 载入严格配置 v1，用 Argon2id 派生 PSK，并在前台运行 UDP relay 直到 Ctrl+C。退出 1 可能表示配置无效、绑定/权限失败、状态文件写入失败或运行失败。状态文件写入失败会停止 relay，不会继续声称 running。它只接受 relay 基线 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`；其他调优以 `E_SERVE_PROFILE_UNSUPPORTED` 退出 1。Linux 默认状态路径 `/run/tsubasa-sharp/status.json` 通常需要打包 systemd unit 的 `RuntimeDirectory`；源码运行可用自己有权限的 `--state-file`。没有运行中心跳或 PID/启动时间不匹配时，`status` 报告 `unknown`/`stopped`，不是实时探测。本检出的测试记录没有真实 systemd 执行或 look-site 验证。
- `share inspect`/`share export` 无机密，校验失败退出 1（JSON 错误用 `tsubasa-sharp.share.error`）。`share qr` 有意在终端 QR 和/或 PNG 里打印完整 URI。非 JSON 错误可能给出 `E_SHARE_QR_TOO_LARGE`、`E_SHARE_QR_PNG_EXISTS`、`E_SHARE_QR_PNG_WRITE_FAILED` 等代码；只对准备替换的 PNG 使用 `--force`。`setup --json` 输出里没有 share URI 是预期；从显式文本输出或 `--uri-file` 取得，绝不要从日志找。

### 7. 系统代理错误与恢复

在已提交协调器中，停止时启用只是为下一会话武装捕获；本地引擎就绪后应用，停止/失败/释放时尝试恢复。状态 Unsupported 表示此构建/环境没有可用后端。遇到恢复通知或错误，按[卸载、清理与恢复](uninstall-recovery.md)处理：**不要直接删除 `system-proxy-ledger.json`**。损坏账本会被保留并报错；若其他程序改过原设置，恢复会跳过并保留用户设置。最新证据记录选择性 Windows WinINet 设置/恢复与回环 HTTP GET 检查通过；Linux/macOS 只有假后端/ViewModel 测试，没有浏览器/HTTPS E2E。恢复失败会让捕获保持停用，且不会在下次 Start 重新武装（`d5e11ab`）。`Running` 要求活动捕获覆盖 HTTP/HTTPS 且有近期 stats/健康证据，不只是本地端点。

### 8. 日志与隐私

CLI 日志走 stderr。UI 最多保留 500 条、每条最多 1024 字符的控制面日志，控制器会遮盖已知机密模式，但不保证识别所有形式的机密。不要把含真实服务器、环境变量、密码或私有网络细节的原始日志发到公开 issue/聊天；按[安全与隐私](security-privacy.md)审查删减。`TSUBASA_DEBUG=1` 只短暂本地使用。

## 问题仍未解决

检查是否按[验证状态](verification.md)使用切片，而不是期待完整 v1.0。还没有官方发布支持渠道或自动回滚。如果验证说某能力只是规划或库切片，正确结论是不可用，而不是某个未记录参数能强制开启。

---

[简体中文](troubleshooting.md) · [English](../en/troubleshooting.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
