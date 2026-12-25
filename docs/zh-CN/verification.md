# 验证状态与证据阅读

> 最后更新：2026-12-25 · 状态：证据快照；本地切片验证，不等于产品验收

**简体中文** · [English](../en/verification.md)

## 先看结论

当前是**可构建、可做本地切片验证的预览源码**，不是已通过 v1.0 闸门的可发布隧道产品。M6/M7 最近一份集成证据（2026-12-25，对应快照 `315c431`）记录：解决方案 Release 构建 0 警告、0 错误；16 个测试项目共 **1906 通过、1 跳过、0 失败**。这只证明这些测试覆盖的库/局部路径，不能推导真实网络、真实 TUN、真实操作系统代理、Android 真机或完整 M6/M7 已验收。该快照**不包含**之后加入的 HTTP/混合监听、CLI 诊断、Share/QR 库、FakeTcp/Carrier、VpnService 宿主、生命周期协调、TUN 适配器或当前未提交的在研改动。

权威明细：[M6/M7 客户端切片集成证据](../dev/evidence/m6-m7-slices-zh.md)（中文）。项目目标见 [PLAN](../PLAN.md)。

## 证据快照中的测试分布

| 测试项目 | 通过 | 跳过 | 它不能单独证明什么 |
|---|---:|---:|---|
| Protocol | 158 | 0 | 完整上游 streams 数据面或真实网络 |
| Socks5 | 44 | 0 | 生产级转发的性能/安全，或 Clash 兼容 |
| Crypto | 51 | 0 | 密码学审计或抗量子能力 |
| Obfs | 24 | 0 | 完整 TLS、不可检测或抗流量分析 |
| FakeTcp | 83 | 0 | 生产载体接入、真实 TUN 或跨主机性能 |
| Look | 117 | 0 | 完整 QUIC/TLS 握手或浏览器仿真 |
| Config | 94 | 0 | 产品 CLI 验收、安装/升级流程或完整客户端 Profile |
| UpstreamStreams | 22 | 0 | CLI/SOCKS5 已接上游 streams |
| Streams | 26 | 0 | 完整流控或压缩能力 |
| Carrier | 45 | 0 | 运行时载体切换或 G8 通过 |
| Client.Net | 139 | 0 | 真实 TUN、完整 IPv6 或跨平台路由 |
| Dns | 132 | 0 | 真实 DoH/DoT/TLS 网络或 53 端口接管 |
| Rules | 342 | 0 | 远程数据集下载或已接入会话分流 |
| SystemProxy | 201 | 1 | 真实 OS 代理修改/恢复；唯一跳过项为环境门控冒烟 |
| Client.Core | 262 | 0 | 端到端连接成功，或密码以外的持久化保险 |
| Presentation | 166 | 0 | 三桌面/Android 真机 UI、可访问性或 G14 通过 |
| **合计（16 个项目）** | **1906** | **1** | 本地 Release、单元/假实现/临时文件场景 |

跳过项没有被计入通过数。分离的 M1–M5 切片结果请分别查看各证据页，不要与此表的 1906 简单相加当作产品通过数。

## 快照之后、尚未计入这张表的工作

本表是 `315c431` 时点的 M6/M7 切片证据，不是当前工作树的完整测试汇总。此后合入的功能提交包括：

- `caf2e57`：HTTP 代理桥与 SOCKS5/HTTP 混合监听库；
- `a1e69ed`：`version`、离线 `doctor` 与只读 `status` CLI 基线；
- `6aa92d5`：Share 库的版本化 URI、密码生成与去密导入/导出；
- `2956168`：CLI 的本地引擎监听改为提供 SOCKS5 与 HTTP 混合服务；
- `fa9739a`：FakeTcp 生产连接改经可靠端点（库/测试）；
- `0b76dc1`：有状态 UDP/fake-TCP Carrier 协调器（库/测试，阻塞时 fail-closed）；
- `5fa8d0a`：Android VpnService 宿主，含同意、前台通知、TUN 生命周期与引擎接缝；未注册引擎；
- `6c93eb5` 与 `48d7033`：诚实的客户端生命周期/系统代理捕获协调及混合监听实际角色报告；
- `068704c`：分享 URI 的终端/PNG 二维码渲染库；
- `c2801e4`：Linux TUN 与 Windows Wintun 设备适配器库及单元测试。
- `fe7104a`：CLI 的 `setup server`、`serve`、`share inspect/export`；
- `07c7488`：UI 的 share URI/文件导入、首次运行入口，以及仅在密码位于内存中时的仪表盘复制；
- `c8668f7`：setup 选择可达主机、默认监听 `0.0.0.0`、终端 QR 与仅所有者可读的 `--uri-file`/`--qr-png`，JSON 不含机密；
- `294c6c0`：连接 Rules/Dns/Client.Net 的 Routing 适配器（库；提交说明称 56 个离线测试）；
- `9b6dff8`：位于 `Client.Net` 终止器边界之后的 VpnHoodTcpTerminator 适配器（库/测试）；
- `1bd98fd`：基于 UDP relay 的 Client.Relay 已认证 TCP 流客户端（库/测试）；
- `fac46c2`：Linux 服务器打包脚本、加固的 systemd 单元、卸载器与静态包检查器（本次文档环境未在 OS 上执行；NativeAOT 发布未在此验证）；
- `b0dcf22` 与 `14d2db3`：Android 前台通知 API 守卫与 CLI AOT 混合代理冒烟测试调整，不是产品验收。
- `2e0d50a`（本次同步时的当前 HEAD）：CI workflow 新增运行双语文档与 Linux 打包静态检查的步骤；无产品能力变更，本次文档环境未验证该 CI 运行结果。

这些提交不在上表的 1906 次通过里，也没有因此新增任何 v1.0 闸门通过结论。后续库有各自已提交的单元测试，但未完成端到端验收：Android 宿主没有已注册数据面引擎，按源码永不进入 `Running`；生命周期/系统代理协调只有假后端/ViewModel 测试，真实 OS 未验证。TUN 设备适配器、TcpStack 适配器、Routing 桥和 Client.Relay 都停留在库级，未接入产品会话。Linux 打包切片在这里只有静态检查，安装与 systemd 未在真实 OS 上执行。本次同步只更新文档并运行文档检查器，不声称对这些更晚提交做了新的 .NET 测试运行。

本次同步之前的文档抽查（在 `c2801e4` 基线上、`fac46c2` 同步之前）曾对已提交项目运行定向 Release 测试：Client.Core **275**、Presentation **170**、SystemProxy **201 通过 / 1 跳过**、Carrier **82**、FakeTcp **84**、Share **338**、Tun **86** 通过，0 失败（SystemProxy 的唯一跳过受环境开关控制）。这些是独立的本地抽查，不是 1906 的集成记录，不覆盖后续提交，也不关闭闸门。真实 OS 代理、Android 真机和其他边界见下文“闸门和未验证范围”。

`315c431` 的[PLAN 缺口审计](../dev/evidence/plan-gap-audit-zh.md)记录了当时的 G0–G14 缺口；上述后续提交没有关闭这些闸门。判断某份工作树结果能否代表当前状态时，请同时核对提交号、测试范围与日期。

## 如何复跑

按[安装页](installation.md)准备 .NET SDK 11.0.101。在仓库根目录，`~/.dotnet/dotnet.exe` 可替换为 PATH 中的 `dotnet`：

```bash
# 以下命令仅用于本仓库的 Release 源码验证
~/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo -v q
~/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build --nologo -v q
```

如果并行代理占用了 `obj/`/`bin/`，为单个测试项目指定独立输出目录或在锁释放后重试，不要终止他人的进程。独立复跑一个项目样例：

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj -c Release
```

文档链接与镜像检查（Python 3 标准库，不构建）：

```bash
python scripts/ci/check-docs.py
```

## 性能结果：这是目标，不是已达成结论

PLAN 与 [README](../../README.md) 要求相对上游代理的吞吐、CPU、尾延迟和可靠性不退化，长期目标包括 goodput 几何平均 ≥110%、CPU s/GB ≤90%（80% 目标档）以及 p99 不更差。**这些是验收目标，当前没有证据表明全部达成。**

- [公开链路 v19 基准](../dev/benchmarks/public-links-v19-zh.md)：最终三轮本地结果中，中位 goodput 不低于上游的仅 3/6（NL–E1、NL–HK 打平，CN–NL 约 +4.25%；E1–E2 99.93%、CN–HK 98.25%、CN–E1 99.33%）。CPU 与延迟也并非处处更好，G1/G4/G5 和性能目标未通过。
- [M6 Client.Core 切片证据](../dev/evidence/m6-client-core-slice.md)：CN–NL 的 `fec8noharq` 中位 goodput 为 2.7353 对 2.6239 Mbit/s（约 104.25%），但 RTT p50 为 218.57 对 194.65 ms，客户端 CPU 为 1.22 对 0.91 s，后两项更差。因此该配置只是候选，不是全局最优，也不是所有网络下的默认保证。
- Android 模拟器冒烟与 CI 构建通过不等于真机验收；没有新的 TUN 性能（G13）数据。

## 闸门和未验证范围

没有把任一 v1.0 闸门标为全部完成；G12（真实 TUN/DNS/规则/系统代理集成）、G13（TUN 性能）与 G14（UI/UX 与移动生命周期）**未通过**，G0–G11 中仍开放的 M0–M5 证据项也保持开放。证据页列出的限制包括：

- 没有已接入产品的 TUN 适配器、产品级 VpnHood/用户态 TCP 终止或真实系统路由/helper 端到端链路。TUN 设备适配器（`c2801e4`）、VpnHoodTcpTerminator 适配器（`9b6dff8`）、Routing 桥（`294c6c0`）、TcpStack 以及 FakeTcp/Carrier 仍是带测试的库，不是已接线会话。
- 没有真实 OS 系统代理启用/关闭/恢复实测；没有真实 DoH/DoT TLS 网络测试、完整 DNS 泄漏测试或 53 端口接管。
- 仅做过 Windows 桌面部分冒烟；没有三桌面壳交付验收、Android 真机或 iOS 实现。
- 没有完整引擎端到端、吞吐/丢包/延迟验证，也没有安全审计或反审查保证。
- 自动化测试、隐私扫描与 CI 只能证明所测提交和场景；不覆盖用户的私有网络、第三方软件兼容性或未测试的失败模式。

最新状态以 `docs/dev/evidence/` 和 PLAN 闸门记录为准；本页的日期与测试数字不是对未来提交的承诺。

---

[简体中文](verification.md) · [English](../en/verification.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
