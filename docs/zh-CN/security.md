# 安全与隐私

**简体中文** | [English](../en/security.md) · [项目 README](../../README.zh-CN.md)

本页说明 Tsubasa-Sharp 保护什么、不保护什么，以及它如何处理机密。它描述的是本仓库中的代码；其余风险取决于你的网络、操作系统与所选服务器。本文不是安全审计，也不保证匿名性。

## 威胁模型

| 参与方或元素 | 能看到或做什么 |
| --- | --- |
| 你与你的设备 | 持有服务器密码与本地配置档案。无论如何加密，被攻陷的设备都能读取内存与流量 |
| 隧道服务端运营者 | 终止隧道，看到源地址、目标地址与端口、时序、流量体积及由它解析的 DNS 名称；可以选择记录或修改流量 |
| 本地网络与网络路径 | 看到载体端点（UDP 或 fake-TCP）、数据包时序与大小，以及加密后的外层字节；启用混淆后可见结构更少，但仍非不可见 |
| 目标网站或服务 | 看到来自中继地址的流量，除非应用自身端到端加密 |
| 同机的其他本地进程 | 若以同一用户运行且权限允许，可能读取配置档案、环境变量，或连接没有身份验证的本地代理监听器 |

服务端本身不是匿名服务。掌控中继的人能看到普通的未加密 HTTP，也能看到由中继解析的域名。请使用端到端 TLS，并选择你信任的服务器。

## 密码学

v2 会话用 Argon2id（salt `tsubasa-psk-v1`，`t=3`、`m=64 MiB`、`p=4`）从共享密码派生 32 字节 PSK，然后执行 X25519 临时密钥交换与 HKDF-SHA256 密钥分离。记录层使用 AES-256-GCM（12 字节 nonce、16 字节标签）；时间戳 ±120 秒检查限制重放，握手重试从 250 毫秒起逐次翻倍到 5 秒。因此预共享密码是核心机密：拥有它的人可以向中继认证并打开流。请为每个服务器使用唯一且高熵的密码；`setup server` 随机生成密码，分享 URI 要求密码至少 32 个 UTF-8 字节。

在受支持的平台上，AES-GCM 优先使用随仓库提供的 AWS-LC 原生库，并以 .NET 内置实现作为回退；`TSUBASA_AEAD_BACKEND=bcl`（或 `builtin`）强制使用托管后端。相关二进制与许可声明见 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)。密码学库包含 ML-KEM-768 原语，但**发布数据路径不协商任何后量子密钥交换**：bit 0 从不声明。

它不提供：

- 对被攻陷端点、恶意服务端运营者，或绕过隧道直接泄漏流量的应用的防护；
- 完整的数据包填充或时序混淆。`--obfs` 只改变外层字节，不改变大小、时序或流量模式，也不是 TLS/QUIC；fake-TCP 载体同样不保证对抗审查或伪装成真实 TLS；
- UDP 不可用时的自动 TLS 回退（不存在），或中继建立后的在线载体迁移（不存在）；
- kill switch。如果客户端或中继停止，忽略代理设置的应用可能继续沿原路由通信；TUN 进程异常退出后不保证恢复或强制路由，需要按[运维与故障排查](operations.md)中的恢复流程处理；
- 对能读取进程内存、注册伪代理监听器或修改系统配置的本地攻击者的防护。本地代理监听器没有客户端身份验证。

## 机密静态存放与进程输出

| 机密 | 位置 | 建议 |
| --- | --- | --- |
| 服务器密码 | `server.json` 内；由 `setup server` 生成 | 仅所有者可读的文件权限；切勿提交、粘贴到 issue，或放入不受保护的分享链接 |
| 分享 URI | 剪贴板、`--uri-file` 写出的文件、终端回滚；`profile export --share-uri` 的标准输出 | 完整凭据。`share inspect`/`export` 默认脱敏，但复制到别处的 URI 仍有效 |
| 二维码 | 终端输出、`share qr --png` 或 `setup server --qr-png` 图片 | 包含完整 URI 与密码。任何扫描或读取它的人都能获得访问权 |
| 密码环境变量 | 进程环境（默认 `TSUBASA_PASSWORD`） | 优于写入配置档案，但同一用户的其他进程可读取。把密码写在命令行（`--password PW`）还会暴露在进程列表中 |
| 内存中的密码 | GUI 或 Android 进程内存 | 不写入配置档案 JSON。桌面 GUI 仅在会话期间保存它，导入分享 URI 时留在内存中，结束或关闭时清除 |
| 发布与更新签名密钥 | 运营基础设施；从不放入仓库或客户端信任库 | 私钥离线保管；只通过可信渠道发布公钥 |
| 服务端配置、TUN 恢复日志与 rollout 账本 | 服务器文件系统 | 用安全备份；卸载默认保留配置，除非使用 `--purge` |

配置严格校验，但**不会加密保存**。`setup server` 在支持处使用仅所有者可读的权限；servers、配置档案、捕获偏好与恢复日志受常规文件系统权限与平台用户沙箱保护。Android 把密码保存在应用私有存储；iOS 把密码保存在共享 App Group 密钥链（`group.io.github.aloento.tsubasharp`）。没有加密备份、加密分享链接或密码保险库。`profile import` 丢弃分享中的密码，只保留环境变量名；`profile list`/`show` 的 JSON 不包含密码。探针与 doctor 报告不读取密码环境变量。

`setup server` 的文本输出默认包含保密的分享 URI 与终端二维码；使用 `--uri-file` 可以抑制标准输出中的 URI 与终端二维码（写入仅所有者可读的文件）；`--json` 输出永不含 URI、密码或二维码内容。`share qr` 与 `profile export --share-uri` 会明确警告它们是机密输出。

## 特权 TUN 操作

`tun` 与桌面 GUI 的 TUN 捕获需要管理员/root 权限，并会修改路由与 DNS。Linux 需要 `CAP_NET_ADMIN`（或 root）、iproute2、`resolvectl`（或 `resolvconf`），直连规则还需要 `CAP_NET_RAW`；Windows 需要已有的 Wintun 适配器与兼容的 `wintun.dll`（或 `--create-adapter`），本项目不捆绑 Wintun 或驱动安装文件。macOS 没有 TUN 宿主实现。

桌面 GUI 默认以当前用户运行；未提权时启动 TUN 会失败并说明原因，仪表盘与设置页提供**以管理员身份重启**按钮：Windows 通过 UAC `runas` 重启自身，Linux 通过 `pkexec`（转发 `DISPLAY`、`WAYLAND_DISPLAY`、`XAUTHORITY`、`XDG_RUNTIME_DIR` 与 D-Bus 地址；缺少 pkexec 时提示从终端用 sudo 启动）。macOS 没有 TUN 主机实现，也不提供捕获提权。这些操作系统提权提示未在本地做过端到端验证。提权后的桌面子进程通过内部覆盖继续使用调用者的数据目录；由提权进程写入的文件可能归 root 或管理员所有。原窗口等待提权副本仅在主窗口打开后写入的一次性挑战，收到后原窗口才退出；取消或提权进程在就绪前退出则保留原窗口。只要子进程仍存活，就绪等待不设置超时，因此不会在普通超时后出现第二个窗口。当前界面命令不提供取消，通过 API 取消的调用方可能无法终止已提权子进程，之后仍可能出现窗口。子进程存活却不打开窗口时重启操作会一直等待。关闭原窗口只放弃等待，不会关闭操作系统提权提示或终止已提权子进程；在 Linux 上，原窗口关闭后若仍批准尚打开的 `pkexec` 提示，仍可能启动提权窗口。要停止它，请取消操作系统提示。子进程拒绝 UNC 与重解析点交接目录，并在该检查后重试暂时的标记写入失败，且只在这种已检查目录中替换错误的旧标记；由于尚未实现目录所有者校验，这只能收窄而不能完全消除文件系统竞争。该交接由合成通道测试覆盖，并非真实系统提权提示验证。

GUI 把非机密参数放在临时目录的 `profile.json` 中，密码只通过子进程环境变量传递，不出现在命令行参数或日志中；会话结束或失败后清理临时文件。TUN 子进程继承提权。设置页提供 UDP、DoH 与 DoT 三种 DNS 模式，以及对应端点、可选的引导 IPv4 地址和服务器名；当前启用的加密设置会在启动前本地校验，且绝不回退到明文。已存储的捕获文件若不可读或含无效值，会向用户显示警告并阻止启动捕获，直到明确保存有效设置或重新选择捕获方式；只有文件不存在才使用全新安装默认值。未启用的加密字段会作为草稿保留，但不会传给 CLI。明文 TCP DNS、自定义 DoT 端口、自定义 Wintun 路径、恢复日志、规则清单等仍仅在 CLI 提供。

提权后的完整 TUN 路径（真实路由/DNS 变更、UAC/pkexec 提示）只在 Windows/Linux 上做过单元测试与模拟验证，没有完成提权后的真实环境端到端验证。隧道代码在修改前写入恢复快照（日志），正常退出时恢复；失败可能让路由或 DNS 停留在隧道状态，请准备带外访问方式，按[运维与故障排查](operations.md)恢复。不要同时运行两个 TUN 客户端或叠加系统代理捕获。

## 隐私与日志

CLI 把就绪信息与错误写入标准错误，把 JSON 报告写入标准输出，从不记录密码。`serve` 只接受基线调优；它在绑定监听后才写运行状态（每 5 秒刷新心跳），状态文件包含 PID、进程启动时间、监听地址与健康标记，不包含隧道负载。`status` 默认拒绝超过 30 秒的陈旧心跳。中继在内存中保存转发流所需的目标地址与连接状态；不内置用量分析、云同步或遥测上报。桌面端保存配置档案、捕获偏好（`capture.json`）、主题/语言、当前配置档案指针与系统代理恢复账本；`tun` 保存恢复日志。Android 数据留在应用沙箱；iOS 使用应用沙箱与 App Group 密钥链。

通过中继的域名对中继可见（由中继解析）。`socks5`/`relay` 监听器自身没有认证，请只绑定回环地址；HTTP 代理只支持 `CONNECT` 与单次 absolute-form 请求，不是完整 Web 代理。TUN DNS 的 DoH/DoT 校验证书与主机名且无明文回退；明文 `--dns` 会把查询暴露给网络与中继。规则清单只做本地哈希校验，不下载数据，也不让你的策略自动成为权威。本地 `socks5`/`relay` 在启用混淆时只与带 PSK 混淆的对端通信（`--obfs`）。

第三方包与构建工具有各自的行为与许可；见 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)。本页声明不涵盖你添加的代码或经隧道访问的服务。

## 移动端签名与操作系统信任

- **Android**：通用 APK 是自签名构建；未配置 `ANDROID_KEYSTORE_*` 机密时，发布使用每次运行生成的临时演示密钥库。演示密钥不能作为生产身份，后续构建签名不同，Android 会拒绝覆盖安装。发布包中的签名证据（`apksigner-verify.txt`、`android-signing.json` 与 `SIGNING.txt`）列出签名证书指纹；该 APK 不通过 Google Play 分发，VPN 引擎未在实体硬件上验证。
- **iOS**：发布的 IPA 为 ad-hoc 签名（`codesign --force --deep --sign -`，`EnableCodeSigning=false`），没有 Apple Developer 账号、描述文件或公证。ad-hoc 签名**无法在零售设备上激活 Network Extension**。要使用内嵌的 packet-tunnel 扩展，必须用付费 Apple Developer 团队、带有 Network Extensions 与 App Groups 能力的 App ID（`io.github.aloento.tsubasharp` 与 `.PacketTunnel`）、描述文件及匹配的 entitlement 同时重新签名应用与 `PlugIns/*.appex`；免费团队不能使用 Network Extensions。没有该签名时，IPA 仅支持配置档案管理与查看。扩展未在设备或完整 Xcode 发布流程中做运行时验证。
- **桌面**：Windows 可执行文件没有 Authenticode 签名，SmartScreen 可能告警；macOS 应用为 ad-hoc 签名且未公证，Gatekeeper 可能阻止启动；Linux 归档没有 GPG/minisign 签名。请校验 `SHA256SUMS` 并只从官方 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 获取发布物。

## 上游许可与净室声明

上游 `tsubasa` 与 `yamabiko` 以 **PolyForm Noncommercial 1.0.0** 许可。本仓库以 AGPL-3.0-only 发布，不包含从上游复制的代码；上游仅作为测试与基准的参考，相关实现独立完成。协议层面对上游的兼容范围见[协议](protocol.md#upstream-compatibility)。请不要把本项目的兼容性声明理解为完整的上游功能对等或任何上游背书的许可。第三方组件、规则数据与 gVisor 辅助程序许可见 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)。

## 发布、更新与数据完整性

- **Linux 升级与回滚**：在解包前，用你放在 `/etc/tsubasa-sharp/release-public.pem` 或通过 `--public-key` 提供的 ECDSA P-256 公钥校验滚动发布清单，并比较产物哈希；签名覆盖清单负载，安全性取决于保护该公钥与通过可信渠道获取产物。CLI 不含签名私钥，也不会自动获取发布版本。`rollout bootstrap` 是显式的本地信任根操作（从已安装负载初始化），不校验签名。
- **更新 check/download**：在信任版本字段前校验 ECDSA P-256 签名的更新源，要求 HTTPS、拒绝 HTTPS→HTTP 重定向，校验大小与 SHA-256；只有都匹配后才以替换 `state.json` 提交新暂存条目，提交前保留旧状态与旧文件，提交后旧文件删除为尽力而为，对同一条目的并发下载未串行化。它只暂存，从不执行或安装。CLI 没有内置的更新源 URL，也没有内置生产信任锚；默认使用内置演示公钥（密钥 ID `tsubasa-demo-2026`）。CLI 必须显式提供更新源；要用其它密钥，必须同时提供 `--public-key` 与 `--key-id`，或同时设置 `TSUBASA_UPDATE_PUBLIC_KEY` 与 `TSUBASA_UPDATE_KEY_ID`；密钥 ID 只来自本地配置。桌面**设置 → 更新**默认检查最新官方已签名更新源，只使用内置演示信任库（`UpdateTrustStore.Default`）校验，没有自定义信任公钥输入；内置密钥无法验证的更新源会被拒绝。两条路径都不自动安装，也不在启动时检查。
- **发布签名**：每次发布在未配置 `RELEASE_SIGNING_KEY_PEM` 与 `RELEASE_SIGNING_KEY_ID` 时生成临时演示密钥（`demo` 模式），它只能证明本次运行内一致，不是持久的发布者身份。`SHA256SUMS` 与每个归档的 `.sha256` 是完整性元数据而非签名；`release-manifest.json` 不带发布密钥签名。`SIGNING.txt` 逐项列出签名与未签名内容。更新源与 Linux rollout 清单由签名密钥签名。
- **分享材料**：`share inspect`/`export` 的 `integritySha256` 是不带密钥的校验和，只能发现意外损坏，不能证明真实性。规则数据清单使用 SHA-256。

## 加固清单

1. 为每个服务器使用唯一且高熵的密码；分享 URI、二维码或 `--qr-png` 泄漏时重新生成服务端机密并更新客户端。
2. 限制 `server.json`、`--uri-file`、`--qr-png` 与 TUN 恢复日志的权限；不要把任何机密提交进版本库或粘贴到 issue。
3. 本地代理只绑定回环地址，不使用时关闭；用防火墙限制不受信任的局域网访问。
4. 只在理解覆盖范围时使用系统代理或 TUN；确认应用走预期路径，保留带外的路由/DNS 恢复办法。
5. 通过可信渠道获取发布物与签名公钥，校验校验和，并保护你本地的信任公钥。
6. 不要在不受信任的自动化中启用 DoH/DoT 或提权 TUN；先阅读 [CLI 参考](cli.md)与[运维与故障排查](operations.md)。

## 报告安全问题

请通过仓库的安全联系方式或私有 issue 渠道私下向维护者报告疑似漏洞；不要在公开 issue 中包含利用细节或凭据。请提供受影响版本、平台、复现步骤与影响。不要包含有效的密码、分享 URI 或签名私钥。本仓库未声明有偿漏洞奖励。一般缺陷与文档更正可以使用公开 issue 跟踪器。
