# 验证状态与证据阅读

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：证据快照；本地切片与一次隔离实跑，不是产品验收

**简体中文** · [English](../en/verification.md)

## 结论

这是**可构建、带本地切片验证的预览源码**，不是已通过 v1.0 门槛的可发布隧道产品。已提交的 [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md) 记录：在 `5f1f659` 上 Release 构建 0 警告 0 错误，**26 个本地测试项目 3124 通过、4 跳过、0 失败**；随后 `07f1c52` 只调整了 UDP 握手测试重试与 rule-data 行尾。**G0–G14 没有任何门槛全部通过**，M6–M9 仍为部分完成。

另有两条更接近真实环境的证据：`34ae414` Linux CLI 在隔离网络命名空间中完成了单次特权 TUN 启动/转发/清理，以及经 relay 的代理 UDP 回显；详见[特权 Linux TUN 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)。它们只证明各自列明的场景，不等于完整 G12/G13 或跨平台验收。

权威细节：[2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)、更早 `315c431` 快照的 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)，以及 [PLAN](../PLAN.md)。

## 最新本地 Release 证据（`5f1f659` 测试运行）

| 测试项目 | 通过 | 跳过 |
|---|---:|---:|
| Protocol | 230 | 0 |
| Socks5 | 105 | 0 |
| Crypto | 51 | 0 |
| Obfs | 24 | 0 |
| Config | 94 | 0 |
| Share | 338 | 0 |
| Qr | 47 | 0 |
| Look | 117 | 0 |
| Client.Net | 139 | 0 |
| Dns | 141 | 0 |
| Rules | 345 | 0 |
| Tun | 86 | 0 |
| TcpStack | 28 | 0 |
| Routing | 59 | 0 |
| Client.Relay | 43 | 0 |
| Client.Core | 277 | 1 |
| UpstreamStreams | 22 | 0 |
| Streams | 26 | 0 |
| FakeTcp | 84 | 0 |
| Carrier | 82 | 0 |
| Tun.Runtime | 60 | 0 |
| TunnelHost | 69 | 0 |
| SystemProxy | 210 | 3 |
| Presentation | 190 | 0 |
| Rollout | 179 | 0 |
| Update | 78 | 0 |
| **合计（26 项）** | **3124** | **4** |

默认跳过的 4 项是选择性 live/E2E 场景。证据另行记录：2026-12-25 在 Windows 启用后它们通过：`SystemProxy` `WindowsLiveSmokeTests`（2）修改并恢复真实 WinINet 设置；`WindowsLiveEngineE2ETests`（1）经 WinINet 驱动真实 CLI relay + 混合 SOCKS5/HTTP 监听做回环 HTTP GET，并恢复注册表/ledger；`Client.Core` `ClientSessionControllerE2ETests`（1）启动真实 CLI 进程、使用回环 relay 并检查清理。开关为 `TSUBASA_SYSTEM_PROXY_LIVE=1` / `TSUBASA_CLI_E2E=1`。它们不计入 3124，也不是浏览器/HTTPS 或一般真实网络验收。证据还报告 `check-privacy` 0 项发现、`check-package` PASS（仅静态/辅助检查）。

最终基线 `ae7c4c0` 的 CI run `51813734612` 为绿色；Release run `51813733907` 也在同提交成功完成全部作业，包括带签名的 Android release APK 与 `assemble` 签名发布包，并产出 `tsubasa-sharp-release-0.1.0-preview.1` GitHub Actions 工件（388227234 字节）。该 Android 构建使用每轮临时自签演示密钥（未配置持久 Android 签名密钥），不是生产信任；工作流未创建 GitHub Release、未推送/部署，因此不是公开下载。此前 `07f1c52` 的 CI run `51812456734` 也是绿色；先前的 `315c431` 16 项快照（1906 通过、1 跳过）是历史记录，不是当前总数。**不要把测试快照、CI 或 GitHub Actions 工件当作可下载安装器、真实安装验收或任何门槛已通过。**

## 最新切片证明了什么、没证明什么

| 领域 | 证据中已执行 | 未证明 / 边界 |
|---|---|---|
| 混合本地代理 + 生命周期 | CLI `relay` + `socks5` 单端口 SOCKS5 CONNECT 与有限 HTTP；协调器、角色报告、恢复与假后端测试；真实 Windows 回环 HTTP E2E | 没有 HTTP keep-alive/HTTPS 纯代理 E2E、真实浏览器套件、Linux/macOS 实机代理或无泄漏保证 |
| 代理 UDP 与 Happy Eyeballs | `relay`/`socks5` 握手能力 `0x108` 的认证 UDP 扩展；按流代理、relay 校验固定目标；认证代理 UDP 回显直连与经 TUN 各一次；域名连接 IPv4 优先、250ms 交错启动测试 | best-effort、有界队列与丢弃计数、不重传/保序、单 relay、无自动重连；本地 SOCKS5 监听仍无 UDP ASSOCIATE；未在公网/Windows/macOS/Android 实测 |
| Setup/serve/share | CLI setup server 配置/URI/QR、serve 配置/状态心跳、share inspect/export/qr 测试 | 没有已发布下载、服务安装器实跑、防火墙修改、look-site 检查、秘密加密、扫码器，或不需要 `--uri-file` 的秘密自动化 |
| TUN 命令与库 | 隔离 Linux netns 一次真实特权生命周期（路由/DNS 设置、fake-IP、PROXY/REJECT、按流 UDP、75 秒正常退出恢复）；库/注入/假平台测试 | **仅一次 Linux 正常路径**；无条件 DIRECT 仍被拒绝，`MATCH,DIRECT` 仅平台 protector 可用时；无泄漏抓包、崩溃恢复、长时浸泡/性能、Windows Wintun、macOS 或 Android 实跑；无 UI TUN 控制；DoH/DoT 与 rule-data 未接线 |
| 签名 rollout + Linux 打包 | Rollout 单元测试（manifest/签名/摘要/ledger/锁/恢复/健康）、包静态/辅助检查、`check-package` PASS | 没有真实 systemd 安装/升级/回滚/恢复、本机生成 NativeAOT 归档、发布签名密钥/manifest、真实密钥配置或 OS 验收 |
| 签名更新库与 Release 工作流 | `Update` 78 个测试（签名 feed 验证与 HTTPS 暂存）；Release run `51813733907`（`ae7c4c0`）成功运行（全部作业通过），产出三平台构建与 Android 签名演示 APK 等 GitHub Actions 工件；工作流另定义平台脚本与 Linux 更新 feed | 未接 CLI/桌面 UI/Android，没有校验后执行、解包或替换，没有生产信任钉扎（Android 本次为临时自签演示密钥）；工件不是 GitHub Release/公开下载，也不是真实安装/systemd 验收；不是可用更新器 |
| FakeTcp / Carrier / Client.Relay | 库测试；Carrier 协调器状态机（确定性假对象） | 未接入产品数据面，没有真实适配器/G8/G2 验收或产品内自动载体切换 |
| Android VpnService host | consent、通知、生命周期与引擎接缝的源码/测试 | 没有注册生产引擎工厂；按源码报告 `Blocked`/`EngineUnavailable`，永不 `Running`；没有 UI 集成、演示 APK 的验收或设备测试；不是可工作的手机 VPN |
| 系统代理 | 协调器显式捕获；Windows 后端 HTTP/HTTPS；上面列出的回环 live 检查 | 没有浏览器/HTTPS E2E、Linux/macOS 真实 OS 验证；只有遵守代理的应用受影响，无 kill switch |

## 性能：目标，不是已达成结论

README/PLAN 目标是有效吞吐几何平均 ≥110%、CPU s/GB ≤90%（80% 档）且 p99 不退化。**它们没有全面达到。**

- G0 加密基准：C# 热循环 3.028 GB/s 对 Go 4.752 GB/s = **63.73%**，低于 ≥110% 目标；该测量 0 托管字节分配；300 s 浸泡工作集 27.25→32.64 MB。不是 G0 通过。
- [公网链路 v19 基准](../dev/benchmarks/public-links-v19-zh.md)：最终三轮中位有效吞吐只有 3/6 路径不低于上游（NL–E1、NL–HK 持平，CN–NL 约 +4.25%；E1–E2 99.93%、CN–HK 98.25%、CN–E1 99.33%）。CPU/延迟没有一致变好；G1/G4/G5 与性能目标未通过。
- [M6 Client.Core 切片证据](../dev/evidence/m6-client-core-slice.md)：CN–NL `fec8noharq` 中位有效吞吐 2.7353 对 2.6239 Mbit/s（约 104.25%），RTT p50 218.57 对 194.65 ms、客户端 CPU 1.22 对 0.91 s，两者更差。预设只是候选，不是全局最优。
- 没有 TUN 对 SOCKS 的吞吐/p99/CPU/RSS 对比，也没有 Android UDP 基线；G13 性能门槛未通过。

## 门槛与未验证范围

没有 v1.0 门槛被标记完成。G0–G14 都有未满足的证据要求；尤其 G12（真实 TUN/DNS/规则/代理集成，仅一次 Linux 正常路径）、G13（TUN 性能）、G14（UI/UX 与移动生命周期）**未通过**。不要把本地测试通过当作门槛结论。

同样未验证：`tun` 的 Windows/macOS 路由/DNS 变更、跨平台崩溃恢复或长期稳定性；Linux/systemd 安装/升级/回滚/恢复；正式签名发布归档；实际发布密钥配置；Dns 真实 DoH/DoT/TLS 网络与 53 端口接管；完整 DNS 泄漏测试；完整 IPv6；浏览器级代理行为；Android 真实数据面；iOS（未实现）；安全审计或反审查保证。自动化测试与 CI 只证明其测试的提交和场景。

## 复现与阅读结果

按[安装](installation.md)准备 .NET SDK 11.0.101，然后在仓库根目录（若 `dotnet` 在 PATH 可直接用 `dotnet`）：

```bash
~/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo -v q
~/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build --nologo -v q
python scripts/ci/check-docs.py
```

单个项目（并行代理占用 bin/obj 锁时有用；重试或使用独立输出目录；不要杀其他进程）：

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj -c Release
```

默认跳过的 4 个 live/E2E 测试需要显式环境变量与真实 Windows 设施（见上）；永远不要把跳过算作通过。Linux TUN 实跑步骤与精确输出见[实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)，它需要 root 与隔离网络命名空间，不能直接当作日常安装步骤。彻底清理 `tun` 的启动前先走[卸载/恢复](uninstall-recovery.md)并检查 journal。文档检查器只用 Python 3 标准库，不构建也不抓取外部 URL。本页计数只描述所述快照，不是对未来提交的承诺。

---

[简体中文](verification.md) · [English](../en/verification.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md) · [Linux TUN 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)