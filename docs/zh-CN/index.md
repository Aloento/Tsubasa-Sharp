# Tsubasa-Sharp 用户文档（简体中文）

> 最后更新：2026-12-25 · 快照基线 `b9db154` · 状态：开发预览，尚非 v1.0 发布，G0–G14 没有任何一项完整通过

**简体中文** · [English](../en/index.md)

## 先读这一节

Tsubasa-Sharp 是一个仍在推进中的 C# 15 / .NET 11 隧道服务端与原生客户端。它面向上游 tsubasa v2 线协议和 UDP、fake-TCP 两条载体。本快照已有产品形态的 CLI、桌面端和 Linux 服务端切片，但**不是可正式安装、可普遍依赖的 VPN 产品**。[2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)记录：本地 Release 构建 0 警告/0 错误，**25 个测试项目共 2951 通过、4 跳过（全部为显式 opt-in 的实机/E2E）、0 失败**。这些是本地切片结果，没有关闭任何门槛（见[验证状态](verification.md)）。

根 [README](../../README.md) 与 [PLAN](../PLAN.md) 是目标和验收的权威；本页及译文只描述 `b9db154` 的已提交快照。目前没有公开发布安装器、签名归档、获接受的特权 TUN 实跑、真实 Linux/systemd 安装升级回滚运行或 Android 数据面发布；本页不默认纳入未提交或更晚的工作。

## 当前状态一览

| 领域 | `b9db154` 已提交内容 | 诚实边界 |
|---|---|---|
| 诊断 | `version`/`--version`、离线 `doctor`、只读 `status` 及 `--json` | `doctor` 是离线预检，`status` 读取服务状态文件；两者都不探测或修复网络/服务管理器 |
| 服务端配置与运行 | `setup server` 写严格 v1 服务端配置、随机 32 字节密码和分享 URI（文本或文件；终端/PNG QR）；`serve --config` 以前台方式运行 UDP relay 并刷新状态文件 | `setup` 从不安装/启动服务、改防火墙或探测可达性；`serve` 不是守护进程安装器。`serve` 只接受 relay 基线的 FEC/HARQ/reorder 值 |
| 签名发布流程与 Linux 安装包 | Linux 打包切片构建 NativeAOT 归档，安装版本化 payload、稳定 `current` 链接和加固 systemd 单元，附带卸载脚本。CLI `upgrade`、`rollback`、`rollout bootstrap\|recover\|status` 处理签名 manifest、备份/切换/健康检查/自动恢复 | 脚本仅静态/辅助函数检查，**未在真实 Linux/systemd 执行**，也不在本机生成 NativeAOT 归档或签名 manifest。`SHA256SUMS` 不是签名。只覆盖 Linux 服务端 rollout；没有桌面/macOS 安装器或已发布安装包 |
| 本地代理 | `socks5` 是一个无认证混合 TCP 端口：SOCKS5 CONNECT、HTTP CONNECT、单次 absolute-form 明文 HTTP/1.x 请求；自研临时 TSMS/1 relay | 不支持 SOCKS5 BIND/UDP ASSOCIATE、HTTP keep-alive/协议升级或请求认证；不与上游 streams 线兼容，也无完整浏览器验收 |
| 桌面 UI | 五个页面、zh-Hans/en-US、Light/Dark/System；分享 URI/文件导入；满足条件时导出到剪贴板；生命周期与显式系统代理捕获与恢复 | 没有 TUN/DNS/规则 UI 或扫码。Windows 系统代理后端仅 HTTP/HTTPS；显式启用的 Windows 回环 HTTP 测试通过，但无浏览器/HTTPS E2E、无 Linux/macOS 实机验证，也不证明无泄漏。G14 未通过 |
| TUN / DNS / 规则 | 前台提权 CLI `tun --profile` 组合真实设备适配器、`TunnelHost` 的 OS 路由/DNS 所有权与恢复日志、`Tun.Runtime`、VpnHood TCP 终结适配器、Routing 与有限规则子集的 DNS 策略桥 | 仅 IPv4；仅接受 GROUP 加带 PROXY/REJECT 动作的 DOMAIN/DOMAIN-SUFFIX 与末尾 MATCH,PROXY/REJECT；所有 DIRECT 规则都被拒绝，且只转发 TCP；relay 代理 UDP 未实现；DoH/DoT 未接入；桌面 UI 没有 TUN 控制。**尚未执行真实特权 TUN**；真实 OS 变更/恢复与 G12/G13 均未验证 |
| Android | `VpnService` 主机、同意/前台通知/TUN 生命周期与引擎接缝 | 无生产引擎工厂；按源码只会报 `Blocked`/`EngineUnavailable`，绝不会 `Running`；无 UI 接线、真机验收、新 APK 或签名发布 |
| 分享与 QR | 版本化分享 URI、随机密码生成、严格导入、脱敏导出；终端/PNG QR；UI 导入与条件复制 | URI/QR 含明文密码；无加密、签名、扫码器或加密备份。脱敏校验和不是签名 |
| 协议与载体 | v2 UDP 基线及 FEC/HARQ/reorder/obfs；本地混合代理流路径；FakeTcp 可靠端点在库内；Carrier 协调器在库内 | FakeTcp/Carrier 未接入真实产品数据面，无自动载体切换、无 PQ、无真实 TCP/TLS 低速兜底；G0–G14 全部未通过 |

## 页面索引

| 页面 | 内容 |
|---|---|
| [快速开始与预览范围](quick-start.md) | 构建、诊断、生成本地服务端配置、尝试本地代理/UI、了解当前范围 |
| [安装](installation.md) | 源码构建、Linux 安装包/rollout 切片、前置条件、更新与边界 |
| [客户端界面与当前可用操作](client-ui.md) | 五个页面、生命周期/代护状态、分享 UI、系统代理、仅 Windows 的冒烟证据 |
| [配置与本地数据](configuration.md) | profile v1、server config v1、路径、预设、分享/QR 格式、CLI 定位 |
| [代理模式与限制](proxy-modes.md) | 混合本地代理、UDP 转发、显式系统代护、TUN CLI 与非保证 |
| [TUN、DNS 与分流规则](tun-dns-rules.md) | CLI 入口、OS 要求、可接受规则、fake-IP/DNS 策略、恢复日志、限制 |
| [CLI 命令参考](cli.md) | 所有命令/选项、`tun`、setup/serve/share、签名 rollout、JSON、退出与错误码 |
| [故障排查](troubleshooting.md) | 诊断、配置/分享、TUN 恢复、rollout 失败、代理/UI 问题、日志 |
| [卸载、清理与恢复](uninstall-recovery.md) | Linux 卸载脚本、rollout/TUN/系统代理恢复、本地数据、保留项 |
| [安全与隐私](security-privacy.md) | 威胁边界、特权 TUN、签名 rollout、密钥、日志、不宣称无泄漏 |
| [协议概览](protocol-preview.md) | 已接线路径、库、TUN/TunnelHost、代理生命周期、Share/QR、rollout |
| [验证状态与证据阅读](verification.md) | 25 个项目计数、显式实机测试、静态检查、缺口、门槛与复现 |
| [常见问题](faq.md) | 源码/安装、TUN、升级/回滚、代理、Android、诊断、清理 |
| [已知限制与路线说明](limitations-roadmap.md) | 当前交付缺口、协议/UI/OS 限制、门槛状态与下一步优先级 |

## 文档约定

- 示例只使用保留文档地址（`example.com`、`198.51.100.0/24`）、回环 `127.0.0.1` 或通配监听地址 `0.0.0.0`，测试密码为 `doc-test-password`。它们都不是实际部署。
- 每页注明日期和基线、链接到镜像页，页尾链接根 [README](../../README.md)、[PLAN](../PLAN.md) 与证据。使用 [scripts/ci/check-docs.py](../../scripts/ci/check-docs.py) 检查每语言 15 页镜像及相对链接。
- “预览”“仅库”“未接线”“未实机验证”“未验收”等措辞是使用边界。测试或静态检查通过不等于 G0–G14、正式发布或安全审查通过。
- 本文档不宣称不可检测、通用绕过或无泄漏 DNS。见[安全与隐私](security-privacy.md)与[已知限制](limitations-roadmap.md)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
