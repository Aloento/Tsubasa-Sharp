# Tsubasa-Sharp 用户文档（简体中文）

> 最后更新：2026-12-25 · 快照基线 `ae7c4c0` · 状态：开发预览，尚非 v1.0 发布，G0–G14 没有任何一项完整通过

**简体中文** · [English](../en/index.md)

## 项目是什么，当前做到哪里

Tsubasa-Sharp 是一个仍在推进中的 C# 15 / .NET 11 隧道服务端与原生客户端。它面向上游 tsubasa v2 线协议和 UDP、fake-TCP 两条载体。当前快照已有可构建的 CLI、桌面预览、Linux 服务端打包切片、真实 Linux TUN 单次实跑证据，以及有界面的代理 UDP、规则/DNS 库和签名更新基础件；它仍不是经过完整验收、可直接替代日常 VPN 的产品。

根 [README](../../README.md) 与 [PLAN](../PLAN.md) 是目标和验收的权威；本页及译文描述 `ae7c4c0` 的已提交快照。当前没有已发布的公开二进制下载渠道或正式安装器。[Release 工作流](../../.github/workflows/release.yml) 在 `ae7c4c0` 的 run `51813733907` 已成功完成，产出 GitHub Actions 工件 `tsubasa-sharp-release-0.1.0-preview.1`（388227234 字节）；但它不是 GitHub Release、公开发布或受支持的下载渠道，也不是安装验收。

## 当前范围一览

| 领域 | `ae7c4c0` 已有内容 | 诚实边界 |
|---|---|---|
| CLI 与诊断 | `version`、离线 `doctor`、文件型 `status`、`setup server`、`serve`、`share inspect/export/qr`、`relay`、混合 `socks5`、`tun` | help 列出不等于验收通过；`doctor` 不检查服务、TUN 或安装；`status` 只读状态文件；没有 `setup` 安装流程或自动修复 |
| 本地代理 | `socks5` 在回环端口提供无认证 SOCKS5 CONNECT 与受限 HTTP 代理，经 relay 的认证流隧道 TLS/TCP；`relay`/`socks5` 握手协商能力 `0x108`（流 `0x8` + UDP 数据报扩展 `0x100`） | 本地代理监听器仍只收 TCP，不支持 UDP ASSOCIATE；UDP 扩展只用于 TUN/relay 路径。没有 BIND、HTTP keep-alive、浏览器完整验收或认证本地代理 |
| TUN / DNS / 规则 | 提权前台 `tun --profile`；Linux 隔离 netns 中完成一次正常生命周期实跑；代理 UDP 经认证 relay 扩展可用；末尾 `MATCH,DIRECT` 仅在平台 socket 保护可用时接受 | 未完成泄漏抓包、崩溃恢复、长稳、Windows Wintun/macOS/Android 实跑；CLI 仍只支持窄规则，DoH/DoT 与更广规则桥未接 TUN；无 UI TUN |
| 系统代理 / 桌面 UI | Avalonia 五页共享预览；可启动混合代理会话；显式系统代理捕获覆盖 HTTP/HTTPS，限 Windows WinINet 实机回环证据 | 只有部分 Windows 冒烟/代理 live 检查；无浏览器/HTTPS E2E、Linux/macOS 实机 UI 或无障碍验收；UI 无 TUN/DNS/规则页 |
| 服务端与打包 | `setup server` 生成严格配置/分享 URI/QR；`serve` 前台 UDP relay；Linux 打包、安装/卸载脚本与签名 `upgrade`/`rollback`/`rollout` 命令 | Linux 服务端安装/升级/回滚仍未有真实 systemd 实跑；没有已发布正式归档或生产签名密钥 |
| 发布与更新基础件 | Release 工作流在 `ae7c4c0` 成功运行并产出 GitHub Actions 工件；定义为三平台 CLI/桌面、Android 演示 APK、Windows/macOS 脚本、Linux manifest 与签名 update feed；`TsubasaSharp.Update` 可验证签名 feed 并 HTTPS 下载到暂存区 | 工件不是 GitHub Release/公开下载；安装脚本未实跑；macOS 为 ad-hoc、Android 本次为临时自签演示密钥，无正式商店或公证；Update 未接 CLI/UI/Android，也不执行/解包/替换 |
| DNS/规则数据与传输库 | 内置 `data/rule-data` 的 GeoIP/GeoSite/RuleSet 子集与 manifest；DoH/DoT 传输/工厂库；更广域名策略桥（关键字/正则、GeoSite、RuleSet 域名） | 仅库级；CLI TUN 仍拒绝未接线的规则类型，IP/CIDR/端口/GeoIP/进程条件不会假装生效；没有在线 TUN DoH/DoT 验证 |
| 协议与载体 | v2 UDP 基线及 FEC/HARQ/reorder/obfs；Happy Eyeballs 域名拨号（IPv4 优先、250 ms 交错）；FakeTcp 可靠端点在库内；Carrier 协调器在库内 | FakeTcp/Carrier 未接入真实产品数据面；无自动载体切换、无 PQ、无已验收的上游 streams 兼容；代理 UDP 不重传/不保序 |
| Android | VpnService 主机、同意/通知、TUN 生命周期与引擎接缝；Release 工作流定义并已产出演示/自签 APK 工件 | 无生产引擎工厂；按源码只报 `Blocked`/`EngineUnavailable`，不会 `Running`；无 UI 接线、真机验收或商店发布，不是可用的手机 VPN |

## 按任务阅读

| 你的目标 | 从这里开始 |
|---|---|
| 从源码跑起来、先确认边界 | [快速开始与预览范围](quick-start.md) · [安装](installation.md) |
| 安装/卸载、恢复已有改动 | [安装](installation.md) · [卸载、清理与恢复](uninstall-recovery.md) |
| 使用桌面界面、系统代理 | [客户端界面与当前可用操作](client-ui.md) · [配置与本地数据](configuration.md) |
| 使用本地 SOCKS5/HTTP 代理或 TUN | [代理模式与限制](proxy-modes.md) · [TUN、DNS 与分流规则](tun-dns-rules.md) |
| 查 CLI 命令/选项/JSON | [CLI 命令参考](cli.md) |
| 排错 | [故障排查](troubleshooting.md) · [常见问题](faq.md) |
| 了解安全边界和未完成项 | [安全与隐私](security-privacy.md) · [已知限制与路线说明](limitations-roadmap.md) |
| 阅读实现切片、测试与门槛 | [协议概览](protocol-preview.md) · [验证状态与证据阅读](verification.md) |

## 证据入口

- [2026-12-25 全计划进度证据（第 0 节为当前状态）](../dev/evidence/plan-progress-2026-12-25-zh.md)
- [Linux 隔离网络命名空间中的真实 TUN/relay 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
- [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
- [PLAN](../PLAN.md) · [根 README](../../README.md)

当前本地测试基线（`5f1f659` 记录）：26 个项目、3124 passed / 4 skipped / 0 failed；最终基线 `ae7c4c0` 的 CI run `51813734612` 与 Release run `51813733907` 均成功，详细范围见[验证状态](verification.md)。这些数字不是 G0–G14 验收。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
