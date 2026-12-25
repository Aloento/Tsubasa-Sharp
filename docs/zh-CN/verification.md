# 验证状态与证据阅读

> 最后更新：2026-12-25 · 基线 `c2a23b1` · 状态：证据快照；本地切片验证，不是产品验收

**简体中文** · [English](../en/verification.md)

## 结论

这是**可构建的预览源码，带本地切片验证**，不是已通过 v1.0 门槛的可发布隧道产品。已提交的 [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)（测试快照 `c2a23b1`）记录 Release 构建 0 警告 0 错误，**25 个本地测试项目 2951 通过、4 跳过、0 失败**。G0–G14 没有任何门槛全部通过。

后文记录哪些已执行、哪些仍是假平台/静态/未验证。通过数只证明其本地场景，不证明真实网络、真实 TUN、真实 OS 系统代理（除列出的 Windows 选择性回环测试外）、Android 设备或端到端验收。

权威细节：[2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)、更早 `315c431` 快照的 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)，以及 [PLAN](../PLAN.md)。

## 最新本地 Release 证据（`c2a23b1` 测试运行，`c2a23b1` 打包基线）

| 测试项目 | 通过 | 跳过 |
|---|---:|---:|
| Protocol | 225 | 0 |
| Socks5 | 102 | 0 |
| Crypto | 51 | 0 |
| Obfs | 24 | 0 |
| Config | 94 | 0 |
| Share | 338 | 0 |
| Qr | 47 | 0 |
| Look | 117 | 0 |
| Client.Net | 139 | 0 |
| Dns | 132 | 0 |
| Rules | 342 | 0 |
| Tun | 86 | 0 |
| TcpStack | 28 | 0 |
| Routing | 56 | 0 |
| Client.Relay | 27 | 0 |
| Client.Core | 277 | 1 |
| UpstreamStreams | 22 | 0 |
| Streams | 26 | 0 |
| FakeTcp | 84 | 0 |
| Carrier | 82 | 0 |
| Tun.Runtime | 30 | 0 |
| TunnelHost | 43 | 0 |
| SystemProxy | 210 | 3 |
| Presentation | 190 | 0 |
| Rollout | 179 | 0 |
| **合计（25 项）** | **2951** | **4** |

默认跳过的 4 项是选择性 live/E2E 场景。证据另行记录：2026-12-25 在 Windows 启用后它们**通过**：`SystemProxy` `WindowsLiveSmokeTests`（2）修改并恢复真实 WinINet 设置；`WindowsLiveEngineE2ETests`（1）经 WinINet 驱动真实 CLI relay + 混合 SOCKS5/HTTP 监听做回环 HTTP GET，并恢复注册表/ledger；`Client.Core` `ClientSessionControllerE2ETests`（1）启动真实 CLI 进程、使用回环 relay 并检查清理。开关为 `TSUBASA_SYSTEM_PROXY_LIVE=1` / `TSUBASA_CLI_E2E=1`。它们不计入 2951，也不是浏览器/HTTPS 或一般真实网络验收。证据还报告 `check-privacy` 0 项发现、`check-package` PASS（仅静态/辅助检查）。

先前的 `315c431` 16 项快照（1906 通过、1 跳过）是历史记录，**不是**当前总数。该快照的 [PLAN 缺口审计](../dev/evidence/plan-gap-audit-zh.md) 列出当时缺口；之后的工作没有关闭这些门槛。

## 最新切片证明了什么、没证明什么

| 领域 | 证据中已执行 | 未证明 / 边界 |
|---|---|---|
| 混合本地代理 + 生命周期 | CLI `relay` + `socks5` 单端口 SOCKS5 CONNECT 与有限 HTTP；协调器、角色报告、恢复与假后端测试；上面列出的真实 Windows 回环 HTTP E2E | 没有 HTTP keep-alive/HTTPS 纯代理 E2E、真实浏览器套件、Linux/macOS 实机代理或无泄漏保证 |
| Setup/serve/share | CLI setup server 配置/URI/QR、serve 配置/状态心跳、share inspect/export/qr 测试 | 没有已发布下载、服务安装器实跑、防火墙修改、look-site 检查、秘密加密、扫码器，或不需要 `--uri-file` 的秘密自动化 |
| TUN 命令与库 | CLI help/校验/组合/错误测试；`TunnelHost`/`Tun`/`Dns`/`Rules`/`TcpStack`/Routing/Tun.Runtime 测试（注入或假平台） | **没有真实提权 TUN 运行**（Linux `/dev/net/tun` 或 Windows Wintun）；没有真实 OS 路由/DNS 接管或崩溃恢复证明；仅 IPv4 TCP relay；所有 DIRECT 规则拒绝；无代理 UDP |
| 签名 rollout + Linux 打包 | Rollout 单元测试（manifest/签名/摘要/ledger/锁/恢复/健康）、包静态/辅助检查、`check-package` PASS | 没有真实 systemd 安装/升级/回滚/恢复、本机生成 NativeAOT 归档、发布签名密钥/manifest、真实密钥配置或 OS 验收 |
| FakeTcp / Carrier / Client.Relay | 库测试；Carrier 协调器状态机（确定性假对象） | 未接入产品数据面，没有真实适配器/G8/G2 验收或产品内自动载体切换 |
| Android VpnService host | consent、通知、生命周期与引擎接缝的源码/测试 | 没有注册生产引擎工厂；按源码报告 `Blocked`/`EngineUnavailable`，永不 `Running`；没有 UI 集成、APK 验收或设备测试；不是可工作的手机 VPN |
| 系统代理 | 协调器显式捕获；Windows 后端 HTTP/HTTPS；上面列出的回环 live 检查 | 没有浏览器/HTTPS E2E、Linux/macOS 真实 OS 验证；只有遵守代理的应用受影响，无 kill switch |

## 性能：目标，不是已达成结论

README/PLAN 目标是有效吞吐几何平均 ≥110%、CPU s/GB ≤90%（80% 档）且 p99 不退化。**它们没有全面达到。**

- G0 加密基准：C# 热循环 3.028 GB/s 对 Go 4.752 GB/s = **63.73%**，低于 ≥110% 目标；该测量 0 托管字节分配；300 s 浸泡工作集 27.25→32.64 MB。不是 G0 通过。
- [公网链路 v19 基准](../dev/benchmarks/public-links-v19-zh.md)：最终三轮中位有效吞吐只有 3/6 路径不低于上游（NL–E1、NL–HK 持平，CN–NL 约 +4.25%；E1–E2 99.93%、CN–HK 98.25%、CN–E1 99.33%）。CPU/延迟没有一致变好；G1/G4/G5 与性能目标未通过。
- [M6 Client.Core 切片证据](../dev/evidence/m6-client-core-slice.md)：CN–NL `fec8noharq` 中位有效吞吐 2.7353 对 2.6239 Mbit/s（约 104.25%），RTT p50 218.57 对 194.65 ms、客户端 CPU 1.22 对 0.91 s，两者更差。预设只是候选，不是全局最优。

## 门槛与未验证范围

没有 v1.0 门槛被标记完成。G0–G14 都有未满足的证据要求；尤其 G12（真实 TUN/DNS/规则/代理集成）、G13（TUN 性能）、G14（UI/UX 与移动生命周期）**未通过**。不要把本地测试通过当作门槛结论。M0–M5 的开放证据项仍未关闭。

同样未验证：`tun` 的真实 OS 路由/DNS 变更或崩溃恢复；Linux/systemd 安装/升级/回滚/恢复；NativeAOT 发布归档；实际发布密钥配置；Dns 真实 DoH/DoT/TLS 网络与 53 端口接管；完整 DNS 泄漏测试；完整 IPv6；浏览器级代理行为；Android 真实数据面；iOS（未实现）；安全审计或反审查保证。自动化测试与 CI 只证明其测试的提交和场景。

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

默认跳过的 4 个 live/E2E 测试需要显式环境变量与真实 Windows 设施（见上）；永远不要把跳过算作通过。文档检查器只用 Python 3 标准库，不构建也不抓取外部 URL。当前状态请查看 `docs/dev/evidence/` 与 PLAN 门槛记录；本页计数只描述所述快照，不是对未来提交的承诺。

---

[简体中文](verification.md) · [English](../en/verification.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
