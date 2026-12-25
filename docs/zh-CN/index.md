# Tsubasa-Sharp 用户文档（简体中文）

> 最后更新：2026-12-25 · 状态：开发预览（非产品、非发布版）

**简体中文** · [English](../en/index.md)

## 先读这一句

Tsubasa-Sharp 是使用 C# 15 / .NET 11 编写的规划中跨平台隧道服务端与原生客户端，目标是上游 tsubasa v2 协议及 UDP、fake-TCP 两条载体。本套文档描述 **2026-12-25、产品基线 `fac46c2` 的已提交预览**。当前 HEAD `2e0d50a` 只新增运行文档与打包静态检查的 CI 步骤，不改变下文能力；不把此后未提交的工作树内容默认算入。如实区分现在可用、仅库实现、未验证与路线目标。

已提交预览现在包含真正的本地服务端配置生成、前台 `serve` 转发、分享 URI/二维码输出与导入、桌面分享导入/导出界面，以及初版 Linux 打包切片。但它仍不是 v1.0 发布版：没有已发布安装包、签名、升级/回滚、自动 look-site 探测，也没有已验收的系统 TUN 或手机 VPN。1906 通过 / 1 跳过的 M6/M7 数字属于较早的 `315c431` 快照；后续切片各有自身测试，详见[验证状态](verification.md)。完整目标仍在 [PLAN](../PLAN.md) 中；根 [README](../../README.md)、[计划缺口审计](../dev/evidence/plan-gap-audit-zh.md) 与 [M6/M7 证据](../dev/evidence/m6-m7-slices-zh.md) 保持同样的“非产品”口径。

跳至[页面索引](#页面索引)。

## 当前状态一览

| 领域 | `fac46c2` 已提交内容 | 边界 |
|---|---|---|
| CLI 诊断 | `version`、离线 `doctor`、`status` 及 `--json`；另有 `setup server`、`serve`、`share inspect/export/qr` | `doctor`/`status` 不是网络或服务探测器；没有 `upgrade`、`rollback`、`bench` 或产品 `tun` 命令 |
| 服务端配置与运行 | `setup server` 生成严格 server config、随机 32 字节口令与分享 URI；文本输出 URI 和终端二维码，或 `--uri-file`/`--qr-png`；`serve --config` 运行真实 UDP 转发并每 5 秒心跳状态文件 | `setup` 不安装/启动服务、不探测 look-site；`serve` 只前台运行，不是 systemd 管理器；不改防火墙。Linux 打包脚本能安装单元/CLI，但仅静态检查、未在真实 OS 执行 |
| 本地代理 | `socks5` 是无认证混合监听：同一端口提供 SOCKS5 CONNECT、HTTP CONNECT 与单个 absolute-form 明文 HTTP 请求；经临时 TSMS/1 到 `relay` | 不支持 BIND/UDP ASSOCIATE/keep-alive/协议升级；不是上游 streams 线兼容；无真实浏览器或 OS 端到端验收 |
| 桌面界面 | 五页、中/英、浅/深/跟随系统；分享 URI/文件导入弹窗、首次导入 CTA；仅当活动档案口令在本进程内存时可复制其分享 URI；生命周期/系统代理协调 | 无 TUN、路由、DNS 接管、扫码或分享文件保存；真实 OS 系统代理应用/恢复未实测；仅 Windows 部分冒烟，G14 未通过 |
| 分享与二维码 | 分享 URI 编解码、密码生成、去密 `inspect`/`export`、显式秘密输出 `share qr` 终端/PNG；界面导入（含覆盖确认）；`setup server` 终端/PNG 二维码 | URI 和二维码含明文口令；无加密、签名、扫描器、加密备份或自动扫码；`share qr --json` 不含秘密 |
| TUN、DNS、规则 | Client.Net 包管线/UDP NAT、TUN 设备适配器（Linux TUN、Windows Wintun）、Dns/Rules 库、TcpStack 适配器、Routing/DNS 策略适配器、FakeTcp/Carrier 库；仅单元测试 | **没有真实产品 TUN 接线**，没有 `tun` CLI 命令、路由/DNS 接管或对端 TCP 栈会话；G12/G13 未通过 |
| Android | 带同意、前台通知、TUN 生命周期与引擎接缝的 VpnService 宿主；有模拟器冒烟历史 | **没有已注册引擎工厂**：报告 `Blocked`/`EngineUnavailable`，永不 `Running`；无 UI 集成、真机验收或可安装签名发布 |
| Linux 打包预览 | `packaging/linux/` 有 NativeAOT 构建脚本、归档安装器、强化 systemd 单元、卸载器、校验和与静态检查器 | 未在真实 OS 执行；本次文档未验证 NativeAOT 发布；校验和不是签名；归档未发布 |
| 发布闸门 | 如实记录 M6/M7 切片证据及后续定向测试 | 没有 G0–G14 闸门被宣称通过；构建/测试不推出性能、安全或发布验收 |

## 页面索引

| 页面 | 内容 |
|---|---|
| [快速开始与预览范围](quick-start.md) | 构建、诊断、生成一份本地服务端配置、试用界面，并了解当前可用范围 |
| [安装（当前仅从源码构建）](installation.md) | SDK 前提、源码构建、Linux 打包预览与尚不能安装的内容 |
| [客户端界面与当前可用操作](client-ui.md) | 五页、口令、分享导入/导出、生命周期与系统代理限制 |
| [配置与本地数据](configuration.md) | 客户端档案 JSON、本地路径、服务端配置 v1、分享 URI/二维码、界面导入规则 |
| [代理模式与限制](proxy-modes.md) | 本地混合 SOCKS5/HTTP、UDP 转发、显式系统代理、TUN 缺口 |
| [TUN、DNS 与分流规则：当前仅库/未接入](tun-dns-rules.md) | 设备适配器、包管线、DNS/规则/路由/TcpStack 库及产品接线缺口 |
| [CLI 命令参考](cli.md) | 所有命令、选项、JSON、退出码、`setup`、`serve`、`share` 与示例 |
| [故障排查](troubleshooting.md) | 帮助、配置/分享校验、状态、日志、代理与打包问题 |
| [卸载、清理与恢复](uninstall-recovery.md) | Linux 卸载器预览、手工清理、系统代理账本与数据备份 |
| [安全与隐私](security-privacy.md) | 威胁模型、setup/share/QR 的秘密处理与边界 |
| [协议概览：已实现切片与边界](protocol-preview.md) | UDP/TCP/TSMS/1、混淆、自适应丢包、载体、relay/路由库 |
| [验证状态与证据阅读](verification.md) | 测试证据、快照边界、闸门、本地抽查与复跑 |
| [常见问题](faq.md) | 安装、setup/serve、分享/二维码、Android、TUN、性能 |
| [已知限制与路线说明](limitations-roadmap.md) | 剩余缺口、为何本地代理不是 VPN、路线阶段 |

## 文档约定

- 示例只使用保留文档地址（`example.com`、`198.51.100.0/24`）、回环 `127.0.0.1`，或仅作为监听地址的通配 `0.0.0.0`，以及测试口令 `doc-test-password`；不对应真实部署。
- 每页标注日期/状态、互链镜像页，并链回根 [README](../../README.md)、[PLAN](../PLAN.md) 与证据文档。可用[文档检查器](../../scripts/ci/check-docs.py)验证镜像页与仓库内相对链接。
- “目标”“仅库”“未验证”“预览”“未接线”等是使用边界而非客套。升级/回滚、look-site 探测、自动防火墙改动、签名、产品 TUN、Android 数据面与 G0–G14 验收均未宣称通过。
- 本文档不宣称“不可检测”或“任意网络都能用”；见[安全与隐私](security-privacy.md)与[已知限制](limitations-roadmap.md)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
