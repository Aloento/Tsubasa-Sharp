# Tsubasa-Sharp 2026-12-25 全计划推进证据（M6/M7/M8/M9 部分完成）

- 记录日期：2026-12-25。
- 基线：`315c431`/`37d2ff1` 的差距清单见 [全计划差距审计](plan-gap-audit-zh.md)。
- 第一版收尾代码 HEAD：`b9db154`（在 `98a089a` 的 Linux 打包/rollout 布局上，修复审计发现的 DIRECT TUN 风险与 bootstrap 错误边界、Unix UDP 瞬态错误，并为 Windows 目录符号链接切换加入非原子回退与失败恢复）。
- 当前代码 HEAD：`ae7c4c0`（在 `b9db154` 之后新增代理 UDP、更广 DNS/规则桥、Update、多平台 Release、TUN 平台 socket 保护、Linux 特权实跑与 Happy Eyeballs 修复，并完成签名 Release 工作流实跑；Android 签名收集兼容 build-tools 37 与二进制 DER 导出）。**第 0 节是当前状态；第 1–6 节保留 `b9db154` 时点的记录，部分限制已被后续提交消除。**
- 性质：仍有大量缺口的切片与产品前端，不是 v1.0 发布声明。**G0–G14 仍无完整通过项，M0–M5 的旧指标不因本轮工作变成通过。** 英文用户文档见 [docs/en](../../en/verification.md)，中文用户文档见 [docs/zh-CN](../../zh-CN/verification.md)。

## 0. 晚于 `b9db154` 的更新（当前状态，HEAD `ae7c4c0`）

- **本地验证（在 `5f1f659`，仅后续测试/gitattributes 修复前）**：25→**26 个测试项目**，Release 构建 0 警告 / 0 错误，**3124 passed / 4 skipped / 0 failed**。新增通过数来自 Update（78，新项目）以及 Socks5（+3）、Tun.Runtime（+30）、TunnelHost（+26）、Client.Relay（+16）、Protocol（+5）、Routing（+3）、Rules（+3）、Dns（+9）；其余项目不变。日志 `/tmp/tsubasa-final-test4.log`（临时）。隐私扫描 1174 个已跟踪文本文件 0 发现；package 静态检查 PASS；docs 检查 30 页通过。随后 `07f1c52` 只改了 UDP 握手测试在 Windows 上的 ICMP reset 重试与 `data/rule-data/** text eol=lf`，聚焦测试通过，最终全量与 CI 结果见 §0.2。
- **真实特权 Linux TUN 实跑（M7 关键进展，仍非完整 G12）**：`34ae414` 构建的 Linux CLI 在 Ubuntu 24.04.5、kernel 7.0.0-1013-oracle、root + veth 网络命名空间 + 隔离 `/etc` 中运行 `tun`。TUN 前到目标 TCP 超时（curl exit 28），TUN 启动后路由 `0.0.0.0/1`、`128.0.0.0/1` 与 `10.111.222.0/30` 生效、`/etc/resolv.conf` 指向 `10.111.222.2`；经 TUN 访问字面 IPv4 HTTP marker 成功，`example.org`/`example.net` 经 fake-IP 与 relay 返回 HTTP 200，`DOMAIN-SUFFIX,example.com,REJECT` 返回 DNS 失败（curl exit 6），经真实 TUN 的代理 UDP echo 返回正确载荷；75 秒正常退出 0，网卡/journal 清除、解析器恢复。详见 [特权 Linux TUN 实机证据](live-tun-relay-2026-12-25-zh.md)。**只证明了单次 Linux 正常生命周期与部分数据路径；没有抓包泄漏验收、崩溃/断网反复恢复、Windows/macOS/Android 实跑或性能，不宣称 G12/G13/G14 通过。**
- **代理 UDP 上线（`7276bdb`）**：新增认证的 UDP relay 数据报协议（`RelayDatagramProtocol`、`RelayDatagramServerSession`、`RelayDatagramClient`、`RelayUdpFlow`、`RelayProxyUdpTransport`），CLI relay/socks5 握手能力为 `0x108`，`TunDataPlane.ProxyUdpTransport` 经 `UdpNat` → 关联 flow 转发；每个 flow 固定由 relay 校验的目标，best effort、不重传/保序，有界队列丢弃计数，单 relay 无自动重连，NAT 空闲淘汰不关闭 flow。库级与 Linux TUN 单次实测通过；未在公网/Windows/macOS/Android 验证。
- **DNS/Rules 产品件（`06390fb`）**：新增 DoT/DoH 传输与工厂（`DnsTls`、`DnsTransportFactory` 等库级实现，未接 TUN/UI 的上游选择）、随仓库的数据包 `data/rule-data`（GeoIP/GeoSite 子集、RuleSet、来源与许可证、SHA-256 manifest；来自主流开源规则数据）与 `RuleDataLoader`。DNS 策略桥扩展到 DOMAIN 关键字/正则、GeoSite、RuleSet 的域名条目；IP/CIDR/端口/GeoIP/process 等非域名条件仍在第一处停止并显式报告 gap，不会把未翻译规则当支持。CLI TUN 仍只接受 DOMAIN/DOMAIN-SUFFIX 的 PROXY/REJECT + 末尾 MATCH 规则；完整规则产品化与 DoH/DoT 在线 TUN 验证未完成。
- **更新基础件（`73fb771`）**：`TsubasaSharp.Update`（78 测试）实现签名的 `tsubasa.update-feed` v1 校验（ECDSA P-256/SHA-256、与 Python 签名器字节一致的 canonical JSON）、语义版本比较、HTTPS 下载到私有 staging 目录、流式 SHA-256 验证与安全描述符。**没有执行/解包/提权/替换，也没有接入 CLI、Avalonia UI 或 Android 的更新入口**；演示 trust store 指向公开演示密钥。
- **多平台打包与签名发布工作流（`f8b3358`）**：`.github/workflows/release.yml` 手动/标签触发，构建 Windows x64/Linux x64/macOS arm64 NativeAOT CLI 与桌面包、Android APK（有密钥时用持久密钥，否则自签演示密钥并在证据中注明）、Windows/macOS 安装/卸载脚本、Linux rollout manifest 与 update feed（ECDSA P-256 签名）、SHA256SUMS 和验证工具。不会上传 Release/推送/部署。**工作流在编写时未实跑；本轮已配置仓库 secret（`RELEASE_SIGNING_KEY_ID` 与密钥 PEM，值不入库），运行结果见 §0.2。** 安装脚本/签名的真实验收、macOS Developer ID 公证、持久 Android key 与客户端 UI 更新流程仍是开放项。
- **TUN 平台保护与 Linux DNS（`52b3211`）**：Linux `SO_BINDTODEVICE`（`LinuxInterfaceSocketProtector`）与 Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` + 捕获本地地址（`WindowsUpstreamSocketProtector`）保护直连 TCP/UDP；TunnelHost 根据平台注入；Windows Wintun 未实跑；Unix DNS resolv.conf 后端在隔离 `/etc` 实测，`resolvectl` 后端/Windows/macOS 未实跑。CLI `tun` 现可接受末尾 `MATCH,DIRECT`（需要平台保护器），非 MATCH 域相关 DIRECT 仍拒绝。
- **Happy Eyeballs（`34ae414`）**：域名连接改为解析后 IPv4 优先、250 ms 交错启动、首连成功，避免不可达 IPv6 长时间阻塞公共域名；补 3 个测试，Socks5 105 通过。`5f1f659` 更新 NativeAOT 冒烟脚本的 relay ready 标记；下载的 Windows NativeAOT CLI 实跑更新后脚本 8/8 检查通过。
- **CI 状态**：`52b3211`/`5f1f659` 的首轮 Windows CI 失败已定位并修复：Windows 上 relay 尚未绑定端口时 connected UDP 的 ICMP port-unreachable 被 .NET 报为 `WSAECONNRESET`，测试重试窗口未捕获；以及 Windows checkout 将 `data/rule-data` 文本转换为 CRLF 使 manifest SHA-256 失效。`07f1c52` 在握手窗口捕获 `ConnectionReset`/`ConnectionRefused` 并有界重试，新增 `.gitattributes` 固定 `data/rule-data/** text eol=lf`。实际重跑结果见 §0.2。
- **G 门仍全部未通过**：G12 仅得到一次 Linux 正向/恢复证据，缺泄漏抓包、崩溃恢复、三平台/Android 与完整规则/DNS 验证；G13 无 TUN vs SOCKS 性能数据；G14 无真机/无障碍/全生命周期验收；G0–G11 旧缺口仍在。M6 的桌面 UI 仍没有 TUN 捕获模式接线，Android 仍无生产引擎工厂；M8 的真实 Linux/systemd 安装升级回滚、实际多平台发布工件与安装验收待实跑；M9 未完成。

## 0.2 CI、真机 opt-in 与签名 Release 运行结果

- **CI**：`07f1c52` 的 CI run `51812456734`（Windows/Ubuntu）为 **success**；`5f1f659` 的 M1 CLI NativeAOT 冒烟 run `51811542589` 为 **success**。最终代码 `ae7c4c0` 的 CI run `51813734612` 为 **success**（Windows/Ubuntu）。
- **显式启用的真机测试（`07f1c52`，本地 Windows x64）**：`TSUBASA_SYSTEM_PROXY_LIVE=1` 的 `WindowsLive*` **3/3 passed**；`TSUBASA_CLI_E2E=1` 的 `ClientSessionControllerE2ETests` **1/1 passed**。它们验证真实 WinINet 注册表写入/恢复、CLI 混合代理/relay 回环 HTTP 与真实 CLI 进程生命周期，不是浏览器/HTTPS 或 Android/macOS 验收。
- **签名 Release 工作流（`.github/workflows/release.yml`，`0.1.0-preview.1` beta）**：
  - 首次在 `07f1c52` 的 run `51812607696`：元数据、6 个 CLI/Desktop 构建成功，Android APK 也由 .NET 成功签名，但负责收集的 `scripts/release/android_sign.py` 使用旧 `Signer #N certificate SHA-256 digest:` 正则，无法读取 build-tools 37 的 `V2/V3.x Signer:` 标签，Android job 失败，assemble 跳过；`634ed13` 改为接受两种标签并按证书去重（`scripts/release/selftest.py` 12/12）。
  - 第二次 run `51813302140`（`634ed13`）：又暴露 `keytool -exportcert` 的二进制 DER 在 Ubuntu UTF-8 下按文本解码失败；`ae7c4c0` 让 `_run(binary=True)` 原样捕获 DER 并补测试（selftest 13/13）。
  - 第三次 run `51813733907`（`ae7c4c0`）：全部 job **success**（元数据、CLI NativeAOT linux-x64/win-x64/osx-arm64、Desktop linux-x64/win-x64/osx-arm64、Android release-signed APK、Assemble signed release bundle）。产出工作流 artifact `tsubasa-sharp-release-0.1.0-preview.1`（388,227,234 bytes，30 天保留）；工作流内独立验证 update feed、rollout manifest 与 `SHA256SUMS`。另有各平台独立 artifact（如 `release-android` 29,950,095 bytes）。这是**工作流 artifact**，未创建 GitHub Release、未部署/安装、未上传商店。
  - 签名口径：Release 签名 secret `RELEASE_SIGNING_KEY_ID`/`RELEASE_SIGNING_KEY_PEM` 配置为项目自建演示 ECDSA P-256 密钥（非官方签名）；Android 因未配置持久 `ANDROID_KEYSTORE_*` secrets，使用每次运行临时自签演示 keystore，并在元数据中标注 `ephemeral-demo`。包未在真实 Linux/systemd、macOS Gatekeeper、Windows 安装器或 Android 真机安装验收；桌面/Android 自动更新 UI 与安装器仍未实跑。G0–G14 通过情况不变。

## 1. 本地验证口径

- 最终 `dotnet test TsubasaSharp.slnx -c Release --no-restore`（含构建）：**0 warnings / 0 errors**，**2951 passed / 4 skipped / 0 failed**（25 个测试项目）。四个 skip 全部是显式 opt-in：SystemProxy 3 个（Windows 实机代理），Client.Core 1 个（真实 CLI 端到端）。日志：`/tmp/tsubasa-final-test3.log`（本地临时文件，不入库）。
- 25 个项目通过数：Obfs 24、Client.Net 139、Routing 56、Dns 132、Tun 86、UpstreamStreams 22、Config 94、FakeTcp 84、Carrier 82、TcpStack 28、Rules 342、Qr 47、Look 117、Streams 26、Crypto 51、Share 338、Client.Relay 27、Tun.Runtime 30、TunnelHost 43、SystemProxy 210（+3 skip）、Presentation 190、Socks5 102、Client.Core 277（+1 skip）、Rollout 179、Protocol 225。
- 显式启用的实机/端到端测试（本机 Windows x64）：
  - `TSUBASA_SYSTEM_PROXY_LIVE=1 dotnet test tests/TsubasaSharp.SystemProxy.Tests -c Release --filter WindowsLiveSmokeTests`：**2 passed**（真实 WinINet 设置/恢复；PowerShell 5.1 WinINet 读经系统代理）。
  - `TSUBASA_SYSTEM_PROXY_LIVE=1 dotnet test tests/TsubasaSharp.SystemProxy.Tests -c Release --filter WindowsLiveEngineE2ETests`：**1 passed**（真实 CLI `relay` + `socks5` 引擎/混合代理监听，HTTP GET 经 WinINet 系统代理与 relay 到达本地目标，随后注册表与 ledger 恢复）。依赖 `lvh.me` 解析到 127.0.0.1；不是浏览器/HTTPS 端到端。
  - `TSUBASA_CLI_E2E=1 dotnet test tests/TsubasaSharp.Client.Core.Tests -c Release --filter ClientSessionControllerE2ETests`：**1 passed**（真实 CLI 进程 + 回环 relay + 引擎，生命周期结束清理）。
- `python scripts/ci/check-privacy.py`：**0 findings**（1084 tracked files at final check）。`python scripts/ci/check-package.py`：**PASS**（含 LF、`bash -n`、路径/链接契约、静态安全扫描与 helper 级验证）。`python scripts/ci/check-docs.py`：**OK**（30 页镜像、515 个相对链接与 20 个锚点）。
- GitHub Actions（托管 runner 佐证，不等同于真实特权或设备验收）：最终代码 `b9db154`（推送头 `6d40803`）的 CI run `51740979186` 中 `windows-latest` 与 `ubuntu-latest` 均 **success**，Windows 实跑了此前失败的两项目录符号链接 Rollout 用例。`c66ed01` 上的 M1 CLI NativeAOT run `51739628943` 为 **success**（`b9db154` 仅改 Rollout，未触发该 workflow）；Desktop run `51737725595` 与 Android run `51737725708` 最近在 `98a089a` 为 **success**。
- 未执行：真实特权 TUN（Windows Wintun/Linux `/dev/net/tun`）、真实 Linux/systemd 安装升级、NativeAOT 本地发布（本机缺 MSVC C++ 链接工具）、macOS、Android 真机/新 APK、正式签名安装包。相关通过均为库级/注入依赖/静态检查，详见第 4 节。

## 2. 本轮交付（自 `37d2ff1` 起的 19 个提交）

| 提交 | 交付 | 证据边界 |
|---|---|---|
| `d5e11ab` | 系统代理恢复失败后不重新武装 capture | Client.Core 测试覆盖下一次 Start 不再自动应用代理 |
| `f0aca03` | 客户端健康检查改用 relay 活性，不再把周期 stats 当存活 | 仅控制面/真实 CLI E2E；不是整条链路的吞吐或隐私验收 |
| `fb4cc68` | relay 握手期间对 UDP connection-refused 退避，避免忙转 | loopback 测试 |
| `34ecaf0` | `serve` 明确拒绝不会应用的 FEC/HARQ/reorder 配置 | 稳定错误 `E_SERVE_PROFILE_UNSUPPORTED`，不静默忽略 |
| `e83b8d5` | 真实 CLI E2E 缺省显示为 skip 而非静默 pass | 显式 `TSUBASA_CLI_E2E=1` 后通过 |
| `15882fb` | 各 OS 系统代理后端仅报告其真正支持的角色；Windows 仅 HTTP/HTTPS | Windows WinINet 仅 HTTP(S)；macOS/GNOME 报 All；无效后端 None |
| `2cbd639` | Rollout 库：ECDSA P-256 签名 manifest、安全解包、备份/排空/原子切换/健康检查/自动或显式回滚 | 注入 platform；真实 systemd 未实跑 |
| `98515ff` | TunnelHost 库：TunDataPlane + OS 接口/路由/DNS 所有权、崩溃日志与恢复、失败闭环 | fake platform/runner 测试；真实 OS 变更未执行 |
| `2f41ed0` | CLI `tun`：使用 TunnelHost，fail-closed 规则守卫、DNS bridge、relay 工厂 | 只测试帮助/参数/组合/错误，不启动真实 TUN |
| `ff912c3` | Rollout bootstrap 已安装 payload + `current` 符号链接原子切换 | 注入 platform；真实 systemd/符号链接未实跑 |
| `3bca598` | CLI `upgrade`/`rollback`/`rollout status|bootstrapping/recover` | 注入 platform 的 6 个 CLI 测试；非 live Linux 升级 |
| `029ae11` | 本地 `rollout bootstrap` 无需发布公钥（靠管理员已放置的 payload） | 签名校验仍用于 `upgrade` |
| `4724bda` | 可选真实 WinINet→CLI 引擎+relay HTTP 端到端测试 | 1 个 opt-in Windows 实测通过 |
| `a27c767` | bootstrap 健康失败稳定错误、保留 active ledger 的测试 | 注入 platform |
| `98a089a` | Linux 安装/卸载/构建脚本与 systemd 单元适配 rollout 布局 | 静态检查+helper 级 harness；未在 Linux/systemd/NativeAOT 实跑 |
| `2a88635` | CLI 拒绝所有 DIRECT TUN 规则；bootstrap 启动/健康异常转为结构化错误并保留 active ledger | 注入 platform；真实 TUN/systemd 未实跑 |
| `1914900` | 活动 release 链接切换首版：Unix rename(2)、Windows MoveFileExW REPLACE_EXISTING | Windows 对目录符号链接失败（Win32 error 5）；已由 `b9db154` 修正，未在真实 Linux/systemd 实跑 |
| `c2a23b1` | Unix UDP 的 ConnectionRefused 等瞬态接收错误不再使本地代理退出，健康探测可如实报告 relay 失联 | Windows 过滤测试通过；Linux 实路径交由 CI 验证 |
| `b9db154` | Windows 活动 release 链接改为移除旧链接再移动（失败时重建旧链接）；Unix 仍为单次 rename(2) | 本地 Windows 无符号链接特权未走该分支；需 Windows CI 实测 |

更早的自 `315c431` 到 `37d2ff1` 的切片（既有提交，本轮已复核）：

- 本地 HTTP 代理 + SOCKS5 混合监听（`2956168`；CLI 同端口支持 HTTP CONNECT、普通 absolute-form HTTP 与 SOCKS5）及 `RelayStreamClient`（`1bd98fd`）；FakeTcp 生产连接改走 `ReliableTcpEndpoint`（`fa9739a`），以后有界缓冲/重传/流控语义替换旧端点；Carrier 有状态运行时（`0b76dc1`）；系统代理/客户端生命周期（`6c93eb5`）“引擎就绪 ≠ 网络受保护”；Android VpnService 主机骨架（`5fa8d0a`）；QR 库（`068704c`）；Routing 桥（`294c6c0`、`0ee61aa`）；CLI 版本/doctor/status/setup/serve/share/qr（`fe7104a`、`c8668f7`）；独立 TcpStack 适配（`9b6dff8`）；Tun.Runtime 组合（`37d2ff1`）；Linux 打包首版（`fac46c2`）；中英 15+15 页镜像文档（`b586015` 等）。AWS-LC 刷新证据 `13cb3ab` 记录了 G0 hotloop 63.73%（低于 110% 门槛），并保留零托管分配/300 秒 soak 结果但未宣称 G0。

## 3. 关键行为与边界

- **系统代理**：Windows 仅设置 `http=`/`https=` 同 endpoint（WinINet 不支持 SOCKS5，绝不宣称 Socks 角色）；macOS/GNOME 声称三角色。客户端 coordinator 只有引擎就绪后才应用系统代理；Stop/Error/Dispose 恢复；恢复失败时明确禁用后下一次 Start 不会重新启用。UI 的 capture mode 仍只有 None/SystemProxy；`ClientCaptureMode.Tun` 未接 UI，系统代理不是浏览器/OS 全面零泄漏的证明。
- **Relay/客户端健康**：周期 stats 本身不证明 relay 存活；引擎/控制流报告活性状态（`f0aca03`）。直连 TCP 经 TSMS/1；代理 UDP 尚无上线（ProxyUDP 缺），失败时不静默直连。
- **TUN CLI**：`tun --profile` 使用真实 `TunnelHost` + `TunDataPlane`（TunPipeline、Routing、DnsResolver/fake-IP、VpnHood TcpStack、TunnelHost OS 路由/DNS/journal）。CLI 拒绝所有 DIRECT 规则（`E_TUN_RULES_UNSUPPORTED`）：尚无具体 socket protector/接口绑定直连旁路，否则直连 socket 可能回环进入 TUN；只接受带 PROXY/REJECT 的 DOMAIN/DOMAIN-SUFFIX 规则与末尾 MATCH,PROXY/REJECT，fake-IP 未知域默认 Proxy。需管理员/root、`/dev/net/tun`（Linux）或 wintun.dll（Windows）；本轮**未实际启动**。DNS 仅 IPv4/UDP 直连和代理解析器接口；DoH/DoT、TCP DNS、完整规则类型、代理 UDP、按进程规则未完成。
- **升级/回滚**：`rollout bootstrap` 信任本地管理员放置的 payload（切换 current 符号链接→systemctl start→状态文件健康检查）。`upgrade` 先验证 ECDSA P-256 签名 manifest/SHA-256，再排空、备份、切换、启动、健康检查，失败自动回滚；`rollback` 回上一版；`rollout recover` 从 journal 恢复。rollout ledger 的 `state.json` 原子替换；可选 active symlink 在 Unix 用单次 rename(2) 原子切换，在 Windows 需先移除目录符号链接再移动预建链接（失败则重建旧链接），切换瞬间可能短暂无链接；串行仅靠 rollout 锁。无真实 systemd/Live Linux 执行，签名密钥/manifest 生成由运维提供；CLI 不生成签名密钥。错误/退出码见 `src/TsubasaSharp.Cli/RolloutCommand.cs` 与英文用户文档。
- **Linux 包**：`install.sh` 只安装（不启动/不 enable/不改防火墙），写入 `releases/<VERSION>`、`current`、`/usr/local/bin/tsubasa-sharp`、unit、uninstaller；`rollout bootstrap` 与 `systemctl enable` 由管理员手动执行。flat tar.gz 同时用作升级 artifact。`uninstall.sh` 默认保留配置（`--purge` 才清理）和 rollout ledger/备份。由于本机无法创建真实符号链接/无 Linux，完整脚本仅静态与函数级验证。
- **Android**：`TsubasaVpnService`、consent、前台通知、DNS/路由/按应用 Builder、Revoke 清理、Socket protect 入口存在；没有生产引擎工厂注册，未运行时连接，无新 APK/真机结果。隐私/资源相关 API 采取了 Android 33/34 版本守卫。
- **FakeTcp/Carrier**：ReliableTcpEndpoint 已接生产连接类（有界缓冲、重传、流控），但 Carrier 协调器仍未接入 CLI 数据面和真实探测，Windows WinDivert 未实现；不宣称 G2/G8。
- **AOT/性能**：本地 NativeAOT Windows 发布仍因缺少 MSVC 链接器失败；CI 的 CLI NativeAOT 冒烟仍是短时无丢环回。AWS-LC 新证据见 [AWS-LC 刷新](aws-lc-refresh-2026-12-25-zh.md)：hotloop C# 3.028 GB/s vs Go 4.752（63.73%，G0 要求 ≥110%，未过）；分配 0 managed bytes；300 s soak 工作集 27.25→32.64 MB，未做完整 600 s，不宣称 G0/稳态通过。

## 4. 门槛与里程碑

| 门槛 | 本轮结论 | 缺失（摘要） |
|---|---|---|
| G0 | 未通过 | hotloop 仅 63.73%；UDP pps 未复核；产品/TUN NativeAOT 未发布；真实长稳/零分配未覆盖产品热路径 |
| G1 | 未通过 | 无新受控网络多轮 A/B；E2 基础路径旧差距仍在 |
| G2 | 未通过 | ReliableTcpEndpoint 已接生产类但无吞吐/CC/真实 TUN 数据面/跨主机结果 |
| G3 | 未通过 | 上游 streams 仍仅首片，未接产品，无 REPAIR/FEC/CC/FieldReport 产品化 |
| G4 | 未通过 | CPU s/GB 旧差距仍在，未重测 |
| G5 | 未通过 | 零分配仅旧基础路径/库级证据，无 TUN 产品稳态结果 |
| G6 | 未通过 | Look/Config/Padding 未接运行时，缺真实抓包/TLS 诱饵 |
| G7 | 未通过 | 无真实 look-site/TLS decoy/主动探测 |
| G8 | 未通过 | 有 CarrierCoordinator 库，未接数据面/网络实测 |
| G9 | 未通过 | 有 Linux 安装/升级回滚脚本与静态检查，未在真实 Linux/systemd 执行；无桌面/macOS 安装器、正式签名、上线运维实测 |
| G10 | 未通过 | Windows 系统代理 live 测试仅 HTTP loopback；Android 无生产引擎/新 APK/真机；无 macOS 验证 |
| G11 | 未通过 | padding 无线上线格式/KAT/开销结果 |
| G12 | 未通过 | Tun.Runtime/TunnelHost 库与注入测试有；无真实特权 TUN、路由/DNS 所有权、泄漏/故障恢复实测；代理 UDP 缺 |
| G13 | 未通过 | 无 TUN vs SOCKS 吞吐/p99/CPU/RSS 实测，也无 Android UDP 基线；DNS/规则功能缺口属于 G12，不把功能切片当性能门槛 |
| G14 | 未通过 | 仅有 190 项 Presentation 单元测试；未做跨平台无障碍/真机/生命周期验收 |

里程碑：M6 仍部分（UI、生命周期、系统代理 live HTTP、工程结构有；TUN 模式 UI、真正全量功能与 G14 缺）；M7 部分（Tun.Runtime+TunnelHost 库、TcpStack、Routing/DNS 桥、CLI tun 有；真实 TUN 端到端、代理 UDP、完整规则/DoH/Android 引擎缺）；M8 部分（Linux 包脚本、升级回滚库、QR/setup/doctor、CLI NativeAOT 旧冒烟；真实 Linux/systemd、桌面安装器、正式签名/Android 发布缺）；M9 依旧未完成。M0–M5 既有剩余缺口未被本轮工作关闭。

## 5. 下一步优先级

1. 在特权 Windows 与 Linux 主机上实跑 `tun`/TunnelHost 生命周期、路由/DNS 恢复与断线 fail-closed，并形成 G12 证据；把 ClientCaptureMode.Tun 接入 UI/controller 与 Android 引擎工厂。
2. 补齐代理 UDP（RelayStreamClient 的 datagram）与完整 DNS/rules 产品化（DoH/DoT、真实数据、非域名规则翻译），完善 G12 功能证据；随后进行 G13 的 TUN vs SOCKS / Android UDP 性能基线。
3. 在真实 Linux/systemd VM 上执行安装→bootstrap→upgrade→rollback→uninstall；生成签名 manifest/发布签名安装包，补齐桌面安装器和 Android release。
4. 继续 G0–G5 性能/可靠性缺口（AWS-LC hotloop、UDP pps/AOT/soak、真实 TUN 吞吐、Carrier/FakeTcp 数据面接线），不得下调 G0–G14 门槛。

## 6. 复现提示

- 本地验证：`dotnet build TsubasaSharp.slnx -c Release && dotnet test TsubasaSharp.slnx -c Release --no-build`。
- 真实系统代理（Windows）：设置 `TSUBASA_SYSTEM_PROXY_LIVE=1` 后运行 `WindowsLiveSmokeTests` 或 `WindowsLiveEngineE2ETests`；测试结束应恢复 WinINet 注册表；不设环境变量时自动跳过。
- 静态检查：`python scripts/ci/check-package.py`、`python scripts/ci/check-docs.py`、`python scripts/ci/check-privacy.py`。
- Linux 安装顺序（管理员手动）：`sudo ./install.sh` → `sudo tsubasa-sharp setup server --port 443` → `sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>` → `sudo tsubasa-sharp doctor` → 可选 `sudo systemctl enable tsubasa-sharp.service`。详细说明见 [Linux 安装](../../../packaging/linux/INSTALL.txt) 与中英文 `installation.md`。
