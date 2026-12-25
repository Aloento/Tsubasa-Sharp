# 安全与隐私

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：开发预览；没有独立安全评审，不提供“不可检测”或完整防泄漏承诺

**简体中文** · [English](../en/security-privacy.md)

## 威胁模型与明确不做的承诺

当前预览面向源码构建、本机实验和协议切片验证，不是经过安全审计的匿名或抗审查产品。网络观察者可以看到你与端点之间的时序、方向和流量大小，也可能封锁 UDP 或按流量特征进行主动探测。口令是共享的，当前没有用户账户、多用户隔离或内建匿名网络。

| 风险/边界 | 当前事实 |
|---|---|
| 上游 tsubasa 与协议 | 实现遵循 v2 的切片（Argon2id 派生 PSK、X25519 握手、AEAD 数据保护、防重放等），但不包含完整上游产品功能或正式安全审计；上游名称与版权归其作者，本方是独立重写 |
| 伪装 | 当前 CLI 的 `--obfs` 是 PSK 外层 AES-256-CTR 加 17 字节头；它**不是完整 TLS/QUIC**。Look 实验库与合成首包研究没有接入产品，不能据此宣称伪装成浏览器或 QUIC |
| fake-TCP | FakeTcp 是 Linux raw-socket/端点与可靠通道库，Carrier 协调器也是库切片；未接入 CLI/UI 或真实数据面，也无 G2/G8 验收。状态机可被能跟踪连接状态的 DPI 识别，不保证穿透封锁 |
| 流量分析 | 不提供流量时序、包长或访问模式匿名化，不保证隐藏“正在使用隧道”的事实，也没有“不可检测”“任何网络都能用”的承诺 |
| 移动端 | 目标设计中 Android 只支持 UDP、不提供 fake-TCP。`5fa8d0a` 已提交 Android VpnService 宿主（同意/通知/TUN 生命周期）与引擎接缝，但未注册引擎：按源码报告 Blocked/EngineUnavailable 且永不 Running。没有真机验收或可用 VPN；Release 工作流已产出本次用临时自签演示密钥的 APK 工件，不是生产签名或公开下载。iOS 是 v1.1 条件范围 |
| 无低速兜底 | 当前没有自动切换到真正 TCP/TLS 的慢速兜底；UDP 被封锁时实验链路可能不可用，不会悄悄换协议绕过你的预期 |
| 全局捕获 | CLI `tun --profile` 在**一次隔离 Linux netns 正常生命周期**中验证了 IPv4 路由/DNS 接管、恢复日志与原值恢复；没有完整 G12、泄漏抓包、崩溃恢复、长期稳定性、Windows Wintun 或 macOS 实跑，桌面 UI 没有 TUN，Android 没有引擎。它当前只处理 IPv4；条件性 `MATCH,DIRECT` 需平台 socket protector，否则拒绝，非 MATCH DIRECT 始终拒绝；未命中的 DIRECT 域名可走受保护直连 DNS。代理 UDP 为 best-effort/有界队列/单 relay/固定目标，无重传、保序或自动重连。没有自动 fail-closed 或完整 DNS 泄漏保护；应用可绕过、IPv6 不受管理、系统代理只影响遵守它的应用。Windows 有选择性真实 WinINet 回环检查，但没有浏览器/HTTPS E2E、Linux/macOS 桌面验证或 kill switch |

## 本地代理与共享口令

`socks5` 命令在同一个本地端口提供**无认证的 SOCKS5 + HTTP 混合代理**：SOCKS5 仅支持 CONNECT，HTTP 支持 CONNECT 与单请求 absolute-form 明文 HTTP。它没有用户名/密码或按进程 ACL，任何能访问该端口并具有本机权限的进程都可能使用它；默认档案监听 `127.0.0.1:1080`，不要把监听改成 `0.0.0.0` 或公网地址。本地监听不提供 UDP ASSOCIATE；代理 UDP 走 relay 关联的流协议，不是给本地应用开放的 SOCKS5 UDP。`relay` 是面向实验的出口，应只在你控制的主机上运行，并注意其监听范围和防火墙。

真实口令不能使用本文的 `doc-test-password` 示例。CLI `--password PW` 可能出现在 shell 历史、进程命令行和进程监控中；优先通过环境变量传入。环境变量也不是对所有进程都不可见：同一用户或具有相应权限的进程可能读取它。UI 密码输入框为掩码显示，保存值只在当前进程内存中，不写入档案、设置或日志；环境变量只是回退来源。

## 本地数据与日志

- 当前预览的档案、主题/语言偏好与系统代理账本保存在本机 `LocalApplicationData/TsubasaSharp`；没有默认云同步、遥测或自动崩溃上传。它们也没有被本实现加密：依赖操作系统账户/文件权限保护本机文件。
- 档案只保存口令的**环境变量名**，不保存口令明文；不要把真实口令写进档案或示例。档案写入使用同目录临时文件和移动，但不保证父目录 `fsync`、跨进程写锁或网络文件系统语义。
- UI 控制面日志最多保留 500 条、每条最长 1024 字符，并会按控制器已知模式脱敏；这不是对任意秘密、URL、域名或载荷的完全净化。CLI 日志写到 stderr，可能包含端点、DNS 查询/规则命中说明与错误。分享日志前请人工检查并删减真实地址、口令和个人信息。
- 本地 HTTP 桥会解析单请求的请求行与头、改写转发并传递请求体与响应；这不是流量留存或 TLS MITM。`CONNECT` 隧道内的 TLS 内容不被解密，流仍走临时 TSMS/1。请不要在不可信网络或共享账户上依赖未经审计的预览处理敏感流量。
- **TUN 日志：** `tun --profile` 默认把 OS 路由/DNS 恢复日志写到 `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`（`--journal PATH` 覆盖；打包/提权布局可选其他路径）。日志上限 1 MiB，保存请求 ID 与平台拥有的接口/路由元数据，有意不保存规则文本、口令、包载荷或 relay 密钥。pending 日志是敏感运行状态：不要删除或手改；损坏或已锁定的日志会 fail-closed。**Rollout 状态：** 签名 `upgrade`/`rollback`/`rollout` 在 rollout 根（Linux 包 `/var/lib/tsubasa-sharp/rollout`）保存 ledger、版本化 payload、一份 previous、备份与事务状态。这些记录含版本、artifact SHA-256、路径与健康状态，不含分享口令；请保护权限。Manifest 签名验证使用运维预置的受信任公钥；仓库不生成签名密钥或 manifest。公钥是公开数据，但把它替换成攻击者密钥会绕过验证。
- **Share/QR/服务端机密：** 分享 URI 含明文口令，不要写入日志、截图或发到公开渠道。UI 复制/导入与 `share qr` 会在内存/系统剪贴板或终端/PNG 输出中处理它们；UI share 导入校验后会写入一个派生 ID 的档案。`setup server` 写入仅所有者可读、含口令的服务端配置，以及终端/输出 URI 或仅所有者可读的 `--uri-file`/`--qr-png` 文件（Unix 0600；Windows 尽力应用仅当前用户的 ACL）。`serve` 读取该配置，日志不含口令/URI。setup/share 的 `--json` 有意省略 URI、口令与 QR 载荷。QR、URI 文件与服务端配置均未加密，不再需要时请删除。`share inspect/export` 脱敏，不含口令。`tun --password` 会出现在进程参数/进程列表中；优先用 profile 的环境变量。

## 协议、依赖与数据边界

当前 CLI 的 `relay`/`socks5` 使用自有临时 TSMS/1 复用，**不与上游 streams 线兼容**；普通 `client`/`server` 是 UDP 数据报切片。relay/`socks5` 的 UDP 扩展提供 best-effort 数据报转发，不保证送达/顺序/反重放外的可靠性，有界队列溢出会丢弃；本地 SOCKS5 监听没有 UDP ASSOCIATE。没有 PQ，没有真实 TLS 载体，也没有真正的上下行流量分析防护。相关证据与限制见 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)、[M3 代理证据](../dev/evidence/m3-proxy-slice.md)、[M4 obfs 切片规范](../dev/specs/m4-obfs-slice-zh.md) 与[验证状态](verification.md)。

**库层与更新信任：** 仓库随附 `data/rule-data` 第三方规则数据及其清单，库可加载，但未接入 `tun`/UI；其来源许可与衍生数据许可见[第三方声明](../dev/third-party-notices.md)。`TsubasaSharp.Update` 的签名 feed 验证与 HTTPS 暂存是库能力，默认信任库只对应演示密钥，**没有生产信任钉扎、已接线的更新入口或校验后执行/解包/替换**。Release 工作流在 `ae7c4c0` 成功产出 Android 演示 APK 工件，本次因未配置持久 Android 签名密钥而使用每轮临时自签演示密钥；没有 Authenticode、Developer ID/notarization 或正式发布签名链。签名验证、校验和与 TLS 都不能替代权限隔离和安全审计。

第三方组件、原生库和许可信息见 [LICENSE](../../LICENSE)、[第三方声明](../dev/third-party-notices.md) 与 [native 来源清单](../../native/PROVENANCE.md)。构建说明不授予绕过许可或安全审查的许可。

## 分享与上报

`TsubasaSharp.Share` 提供版本化 URI、密码生成、严格导入和脱敏导出；`TsubasaSharp.Qr` 渲染终端/PNG 二维码，载荷上限 2331 UTF-8 字节。UI 导入（文本或 UTF-8 文件）会校验、保存档案，并把口令放入本次运行的内存专用存储；只有该口令仍在内存中且可编码时 Dashboard 才能复制 URI。CLI `share inspect/export` 输出脱敏数据；`share qr` 与 `setup server` 有意输出完整 URI/QR（终端、PNG 或 URI 文件），而它们的 `--json` 模式永不含机密。仍没有二维码扫描、严格 URI 格式以外的订阅导入、加密链接或加密备份。

分享 URI 含 32..1024 UTF-8 字节的**明文口令**，任何持有者都能读取秘密，它不是加密链接。口令生成使用加密随机数，但不会替你安全存储。脱敏导出标记 `containsSecret=false`、`encrypted=false`，`integritySha256` 只是无密钥校验和，**不是 MAC、签名或加密备份**，不能恢复口令。详见[配置页的 Share 说明](configuration.md#分享-uri导入导出与二维码)与 [Share 库 README](../../src/TsubasaSharp.Share/README.md)。项目没有发布此严格格式以外的订阅格式，不要根据规划文档编造。发现问题时不要在公开渠道粘贴分享 URI、真实口令、私有端点、未脱敏日志或完整档案；当前文档没有提供已发布的私密安全报告渠道或响应时限。

---

[简体中文](security-privacy.md) · [English](../en/security-privacy.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) · [最新进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)