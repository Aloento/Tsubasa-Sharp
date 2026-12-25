# M6/M7 客户端切片集成证据（2026-12-25）

> **范围：** 本页记录 M6（控制面、共享 UI、系统代理模式）与 M7（TUN 管线、DNS、规则）的**代码切片和本地验证**，不是完整 M6/M7，也不是 G12/G13/G14 通过证据。没有真实 TUN 适配器、没有真实 OS 系统代理或 DoH/DoT 网络实测、没有 Android 构建/真机验证，也没有新的吞吐、CPU、RSS 或延迟数据。

## 1. 交付切片与提交

| 提交 | 范围 | 真实实现（本地） | 边界 |
|---|---|---|---|
| `f31db6d` | [Client.Net](../../../src/TsubasaSharp.Client.Net) | IPv4 头/校验和、UDP/TCP 编解码、TUN 数据包管线和 UDP NAT（容量 1024、空闲 60 秒、端口 40000–49999）；139 项测试 | 只有管线与抽象接缝；无真实 TUN/VpnHood TCP 适配器、无完整 IPv6 产品策略、无重装或性能验证。见 [规范](../specs/m7-client-net-zh.md)。 |
| `16935cf` | [Dns](../../../src/TsubasaSharp.Dns) | DNS 线格式、TTL 缓存、fake-IP 分配（198.18.0.0/16）、策略路由、解析器及 UDP/TCP/DoH/DoT 传输接口；132 项测试 | DoH/DoT 仅离线假传输测试，无真实 TLS/网络；传输 Tier 是声明值，未绑定物理接口；未接入 TUN 或系统 53 端口。见 [规范](../specs/m7-dns-zh.md)。 |
| `17c0f72` | [Rules](../../../src/TsubasaSharp.Rules) | 规则解析、编译引擎、可重载引擎、Direct/Global/Rule 模式、手动/延迟/回退组、GeoIP/GeoSite/RuleSet 元数据；342 项测试 | 无远程数据集下载，未接入真实会话分流；见 [规范](../specs/m7-rules-zh.md)。 |
| `9f62194` | [SystemProxy](../../../src/TsubasaSharp.SystemProxy) | 可逆系统代理管理器、持久化恢复账本（`system-proxy-ledger.json`）、Windows 注册表/WinINet、Linux gsettings、macOS networksetup 后端；201 项通过、1 项环境门控跳过 | 全部是对后端调用的假实现测试；没有真实操作系统启用/禁用/恢复实测，也不保证覆盖所有桌面环境。见 [规范](../specs/m6-system-proxy-zh.md)。 |
| `2429349` | [Client.Core](../../../src/TsubasaSharp.Client.Core) | 会话启动的内存密码提供器：每次 Start/Restart 解析一次；缺失/空值进入带本地化提示的 Error，不启动进程；启动参数含脱敏密码，引擎宿主通过环境变量注入；262 项测试 | 密码不落盘；只在本进程内存中保存。无法察觉被替换的 profile 内容或外部环境变化。 |
| `dd88fac` | [Presentation](../../../src/TsubasaSharp.Presentation) 与 [Avalonia 应用](../../../src/TsubasaSharp.App.Avalonia) | 中/英语词典、Light/Dark/System 主题且首次默认 Light、Shell 与 Dashboard/Connections/Logs/Profiles/Settings 的 ViewModel、设置页档案读写、掩码密码输入与仪表盘密码卡、系统代理服务接线；166 项测试 | 仅做过 Windows 桌面的部分冒烟；Android 未构建；未做 G14 的可访问性/对比度/缩放/真机验收。 |
| `a946d0d` | 解决方案 | 将 Client.Net、Dns、Rules、SystemProxy、Presentation 及其测试加入 `TsubasaSharp.slnx` | 只影响解决方案清单。 |

集成修复单独提交：`7dd0c4c`（断连清理已完成时仍观察调用者取消令牌）、`14cfa29`（DNS 默认缓存使用注入时钟）、`db72c4d`（消除控制计数器测试时序抖动与 1 字节密文随机碰撞造成的测试假失败）、`a8e2749`（隐私扫描误报的测试常量名；未改生产语义）。

## 2. 可复现的本机构建与测试

在仓库根目录（本机 `dotnet` 不在 PATH，所以用用户目录下的 SDK）：

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" build TsubasaSharp.slnx -c Release --nologo -v q
& "$env:USERPROFILE\.dotnet\dotnet.exe" test TsubasaSharp.slnx -c Release --no-build --nologo -v q
```

最后一次实际运行：解决方案 Release 构建退出码 0，**0 警告、0 错误**（6.14 秒）；全量测试退出码 0，**1906 通过、1 跳过、0 失败**（16 个测试项目）。跳过的 1 项是 SystemProxy 的环境门控实时冒烟，未计入通过数。

| 测试项目 | 通过 | 跳过 |
|---|---:|---:|
| Carrier | 45 | 0 |
| Dns | 132 | 0 |
| UpstreamStreams | 22 | 0 |
| Client.Net | 139 | 0 |
| Look | 117 | 0 |
| Streams | 26 | 0 |
| SystemProxy | 201 | 1 |
| Obfs | 24 | 0 |
| Presentation | 166 | 0 |
| Config | 94 | 0 |
| Rules | 342 | 0 |
| Crypto | 51 | 0 |
| FakeTcp | 83 | 0 |
| Client.Core | 262 | 0 |
| Socks5 | 44 | 0 |
| Protocol | 158 | 0 |
| **合计** | **1906** | **1** |

`python scripts/ci/check-privacy.py` 在最终工作区报告 **0 个发现**。以上为本地 Release 结果；远端 CI 首次推送后的失败与对应修复见第 6 节。

## 3. 普通用户可见的行为

- **默认日间模式：** `UiPreferences` 的默认主题为 Light，Avalonia 应用请求 `Light`；没有 `shell-theme.txt` 的新环境走日间。用户仍可在设置中改为 Dark/System。
- **默认中文、可切英文：** 两套完整词典；缺少语言文件时回到简体中文。
- **密码在 UI 输入：** 档案页（Nodes）用掩码输入框收集实际密码，隐藏环境变量名字段；密码只存在 `ProfilePasswordStore` 的内存表中，随进程退出丢失。环境变量 `TSUBASA_PASSWORD` 只作为未设 UI 密码时的回退。
- **无密码不启动：** 从仪表盘直接开始而没有内存密码/环境变量密码时，显示本地化提示且不调用控制器；删除或清空档案密码会同步移除。连接启动参数不会把密码写入日志或快照（`ClientEngineStartInfo` 脱敏）。
- **需要手动重启：** 已连接时修改密码不会自动重新启动会话；先停止再开始。
- **五页共享外壳：** Dashboard、Connections、Logs、Profiles、Settings 已由 Presentation/ViewModel 驱动；页面含中英文本、浅/深色样式与窄窗导航。实际可用程度受下面边界限制。

## 4. 与完整 M6/M7 的差距（不能省略）

| 项目 | 当前状态 |
|---|---|
| 真实引擎端到端、真实网络连接、吞吐/丢包/延迟 | **未验证**：本文测试是单元/假实现/本地临时文件测试；不能用 1906 项通过推导产品链路可用。 |
| 真实 TUN 适配器、VpnHood/用户态 TCP 终止栈落地、Windows/macOS/Linux 路由与 helper | **未实现**：Client.Net 只提供管线、编解码和抽象接缝；TUN spike 不计入产品。 |
| TUN/DNS/规则/系统代理的运行时组合、互斥、系统 DNS 接管、回环保护、权限拒绝、崩溃恢复 | **未接通/未验收**；G12 未通过。 |
| 真实 DoH/DoT 网络与完整 DNS 泄漏测试 | **未验证**；DNS 传输目前只有离线测试。 |
| 系统代理的真实操作系统启用/关闭/恢复 | **未验证**；唯一环境门控实时测试被跳过，其他为假后端测试。 |
| 三桌面 UI 壳与 Android 壳可交付运行 | **未验证**：本机只做过 Windows 桌面的启动/早期五页冒烟；没有 Android workload，未重新构建 Android；macOS/Linux 桌面未跑。 |
| 最终 UI 改动后的交互复查 | **有限**：密码输入卡加入后只做过启动/崩溃检查（当时桌面锁定，无法点击密码卡）；早先五页/主题/语言/档案冒烟发生在密码卡之前。 |
| G13 TUN 性能（≥ SOCKS 90%、CPU/GB、RSS） | **没有新数据**，未通过。 |
| G14 UI/UX 与移动生命周期 | **未通过**：可访问性、对比度、字体缩放、键盘焦点、Android 前后台/Doze/撤销 VPN 均未验收。 |
| 已有 M0–M5 与所有性能目标 | **状态未因本页提升**：G0/G1/G2/G3/G4/G5/G6/G7/G8/G11 等仍按各自证据保持未通过/未收尾。 |

## 5. 结论口径

本轮把 M6/M7 从设计/首个 Client.Core 切片推进到**可独立构建和单元测试的控制面、共享 UI、系统代理宿主、TUN 管线库、DNS 库和规则引擎库**：Release 全量 1906 通过、1 跳过、0 失败。**M6 与 M7 仍为部分完成，不是可发布的隧道产品**；下一步必须补齐真实 TUN/平台宿主、把 DNS/规则/代理接入真实会话并做真机/假路由/泄漏测试，然后再谈 G12/G13/G14。

## 6. 首次推送后的 CI 失败与修复

第一次推送 `bb01d36` 触发了四个 Actions 工作流，结果：

| 工作流 | 运行 ID | 结果 | 原因与修复 |
|---|---|---|---|
| CI | [51713065445](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713065445) | success | — |
| M0 Desktop Shell | [51713065457](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713065457) | success | — |
| M0 Android Shell | [51713065545](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713065545) | failure | `AppComposition.cs` 在 Android 目标下 `Application` 与 `Android.App.Application` 二义（CS0104）。修复 `6134b6c`：改用 `global::Avalonia.Application`。模拟器作业因构建失败被跳过。 |
| M1 CLI NativeAOT smoke | [51713065449](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713065449) | failure | `Socks5ControlOutput.cs` 的 ready 事件仍调用带 `RequiresUnreferencedCode`/`RequiresDynamicCode` 的泛型 `JsonSerializer.Serialize`（IL2026/IL3050）。修复 `72b2468`：改用 AOT 安全的 `JsonEncodedText.Encode`，输出 JSON 形状不变。 |

这两项是本地桌面/测试构建不会暴露的目标相关问题：Android 工作流使用 `net11.0-android37.0`，NativeAOT 分析只在 `PublishAot=true` 发布时启用。修复后本地 Release 构建仍为 0 警告/0 错误，全量 1906 通过、1 跳过。本地 `win-x64` NativeAOT 发布已通过 IL 分析并到达原生链接阶段，但因本机未装 Visual Studio C++ 工具链而无法本地完成最终链接；目标平台的最终结果以推送后的 Actions 为准。

修复后的第二次推送 `b2bf46a` 四个工作流全部 **success**：

| 工作流 | 运行 ID | 结果 |
|---|---|---|
| CI | [51713464850](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713464850) | success |
| M0 Desktop Shell | [51713464744](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713464744) | success |
| M0 Android Shell | [51713464757](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713464757) | success（APK 构建与 API 36.1 模拟器冒烟均完成） |
| M1 CLI NativeAOT smoke | [51713464860](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51713464860) | success（Linux x64 与 Windows x64 发布） |

这证明该提交在远端 Windows/Ubuntu CI、桌面与 Android 构建工作流、以及 CLI NativeAOT 发布工作流上通过。**Android 模拟器冒烟仍不是真机验收，不改变本页第 4 节对真实 TUN、G12/G13/G14 与完整 M6/M7 的缺口结论。**
