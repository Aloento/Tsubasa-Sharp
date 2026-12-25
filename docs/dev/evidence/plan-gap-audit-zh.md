# PLAN 基线差距审计（2026-12-25，基线 HEAD 315c431）

> **已被后续证据取代（仅作当日较早时点的基线清单）：** `37d2ff1` 之后的功能、修复与最终测试数见 [全计划推进证据（收尾 HEAD 98a089a 的代码 + 审计修复）](plan-progress-2026-12-25-zh.md)。本页的 G0–G14 全部未通过结论仍然成立；表中“未接入/不存在”的一些条目已部分推进，但均未达到任何完整门槛。

> 方法：四个只读子对话分别通读 `docs/PLAN.md`、`README.md`、21 个 `src` 项目和 16 个测试项目、现有证据与脚本；本轮没有重跑构建/测试，数字来自已归档证据。结论：**当前仍是可独立构建和测试的切片集合，不是可发布隧道产品；G0–G14 没有任何一项完整通过。** 本页作为 2026-12-25 自主开发轮次的基线清单，后续完成项另记证据，不改动 PLAN §10.3 的门槛。

## 1. 现有可信本地/CI 证据

- HEAD `315c431` 前最后一个代码提交 `b2bf46a`：Release 全量构建 0 警告/0 错误；本地 16 个测试项目 **1906 passed / 1 skipped / 0 failed**；隐私扫描 0 发现。详见 [M6/M7 切片证据](m6-m7-slices-zh.md)。
- `b2bf46a` 四个 GitHub Actions 工作流实测 success：CI `51713464850`、Desktop `51713464744`、Android `51713464757`（APK 构建 + API 36.1 模拟器冒烟）、CLI NativeAOT `51713464860`。纯文档提交 `315c431` 未触发 Actions。
- 唯一跳过项是需要 `TSUBASA_SYSTEM_PROXY_LIVE=1` 的真实系统代理 live 测试。CI success 不等于 G0–G14 门禁通过。

## 2. G0–G14 判定（按 PLAN §10.3）

| 闸门 | 判定 | 已有证据与主要缺口 |
|---|---|---|
| G0 | 未通过 | 合成热循环 114.31%、AOT 0.9711×、0 分配、10 分钟 soak 均为已移除 Intel IPsec MB 路径的历史数字，AWS-LC 后未重跑；UDP 批量 pps 未明显超过逐包 syscall；产品服务/TUN NativeAOT、三桌面与 Android 数据面未验收。 |
| G1 | 未通过 | v19 公网六链路中位 goodput ≥ 上游仅 3/6；缺完整受控矩阵、≥110% 几何均值；E2 基线丢包仍差。 |
| G2 | 未通过/未测 | 仅 FakeTcp raw/harness 功能与丢包恢复；无吞吐 ≥ 自身 UDP 95%、上游 fake-TCP 110% 或跨主机验证；ReliableTcpEndpoint 未接生产路径。 |
| G3 | 未通过 | UpstreamStreams 仅独立 harness，未接 CLI/server；缺 REPAIR/FEC、pacing/CC、产品 FieldReport、server 角色；无不低于 110% 或小请求时延证据。 |
| G4 | 未通过 | E2 netem CPU 秒/GB 1614.1 vs Go 250.2；v19 六链路客户端 CPU 均高于上游；无全矩阵 ≤90% 证据。 |
| G5 | 未通过/仅历史 | 仅受限基础 UDP fast path 的历史零分配；无全模式/FEC/HARQ/streams/TUN 逐包分配与 AWS-LC 下长稳数据。 |
| G6 | 未验证 | Look/Config/Padding 未接运行时；China 默认 profile 不启动引擎；无默认配置抓包无明文 session id/counter 证据。 |
| G7 | 未通过 | 仅 Look mock/首飞；无真实 look-site 回落、TLS look/诱饵栈、主动探测/重放完整矩阵。 |
| G8 | 未通过 | 仅纯函数 AutoWire（45 测试/上游 oracle）；无 I/O、时钟、实测切换/回退或状态可见。 |
| G9 | 未验证 | 无生产安装/升级/回滚/卸载/doctor；无干净 Linux 与三桌面、Android 真机验收。 |
| G10 | 未通过 | 三桌面仅 8 s CoreCLR 存活；Android 仅调试签名 APK/模拟器冷启动；无带数据面的正式发布物、服务端 NativeAOT/TUN AOT；Windows fake-TCP 缺失。 |
| G11 | 未验证 | PaddingPolicy/Session 仅长度规划库；无 wire/KAT、能力协商、服务端开关/更新或吞吐/字节预算实测。 |
| G12 | 未通过 | Client.Net/Dns/Rules 仅离线单元测试；无真实 TUN 适配器/用户态 TCP 栈/Helper/路由与 DNS 恢复/受保护 socket/泄漏或 fail-closed 实测；内置 geo 数据仅为 RFC 示例。 |
| G13 | 未通过/无数据 | 无 TUN vs SOCKS goodput/CPU/RSS 数据；Android UDP 真机基线缺失。 |
| G14 | 未通过 | 166 项 Presentation 单测与中文/英文/亮暗主题；无完整引导/权限拒绝/诊断、无障碍/键盘/缩放验收；Android 无 VpnService/前后台/Doze/撤销 VPN 生命周期。 |

## 3. 里程碑差距（摘要）

| 里程碑 | 当前实际 | 下一步最小闭环 |
|---|---|---|
| M0 | fork 基线/ADR/首飞/spike、三桌面存活、Android 外壳、AWS-LC 原生库 | 当前后端 hotloop/alloc/soak 重测；产品服务/TUN AOT；UDP 批量 pps 在非 SMT/真实 NIC 实验。 |
| M1 | Protocol v2 基础、重放/FRAG/KAT、CLI 普通 UDP | ML-KEM capability 升级/双向互操作；产品服务默认 AOT。 |
| M2 | FEC/HARQ/重排 CLI 可选；默认自适应单向锁存（缺证据/回转）；包长发现仅库 | 补 adaptive 缺失证据并修规范；SIZES 接线或拒绝 ADR；性能矩阵。 |
| M3 | 自研 TSMS/1 SOCKS5（仅无认证 CONNECT）；UpstreamStreams 独立 harness | 上游 streams 接 CLI/server；FieldReport 产品化；REPAIR/FEC、pacing/CC、小请求时延；HTTP 代理模式。 |
| M4 | Obfs 已接；Look/Config/Padding 仅库/harness；无 look-site/QUIC 完整握手 | Look 接握手/转发；Padding wire/KAT/预算；setup 配置生成与拒绝裸 look。 |
| M5 | Linux x64 FakeTcp raw 首片；Reliable 未接生产；AutoWire 纯函数；无 Windows | Reliable 接生产；Carrier 运行时；Windows 后端；TLS look/诱饵栈。 |
| M6 | Client.Core/Presentation/Avalonia/SystemProxy 库切片；UI 默认 Light/zh-Hans；密码内存输入 | 修复假 Connected 语义、系统代理角色与生命周期、逐连接/DNS/模式页面、profile 导入导出、正式引擎。 |
| M7 | Client.Net/Dns/Rules 库、离线测试；真实 TUN/VpnHood 仅 spike | 真实 TUN/用户态 TCP 栈与 Helper；DNS/Rules/TUN 产品接线；泄漏/恢复验收。 |
| M8 | 无 Server 项目、安装器、setup/upgrade/rollback/doctor、packaging、docs/zh-CN|en；Android 仅壳 | 产品服务骨架、运维命令、Linux 安装物、双语文档、Android VpnService/发布签名；G9/G10/G14。 |
| M9 | 无 iOS/扫码/远程 ruleset/IPv6/多路径 | v1.0 后按 ADR 排期；QR 只先生成 URI 文本，不虚报扫码。 |

## 4. 立即处理的产品缺口（本轮已分派或待接续）

1. **系统代理角色错误**：Windows 将裸 `host:port` 写成 HTTP 代理、macOS/Linux 同时设 HTTP/HTTPS 为同一端口，但 CLI 只监听 SOCKS5 CONNECT；浏览器会显示已启用却失败。需要同端口 HTTP CONNECT/plain HTTP→connector 桥，并做真实系统代理 E2E；不能仅改期望测试。
2. **Connected 语义超售**：收到 ready 就显示 Connected，只代表本地端口就绪；没有捕获生效/健康证据。引入 PLAN 生命周期状态，区分引擎就绪、捕获生效、健康；系统代理应用失败 fail-closed，Stop/Error/Dispose 恢复。
3. **单活载体与恢复**：系统代理与 TUN 互斥协调、崩溃恢复账本；当前停连后可残留指向死端口的系统代理。
4. **CLI 产品契约**：version/doctor/status（本轮）、setup/upgrade/rollback、稳定 JSON/退出码、NativeAOT；当前只有 client/server/relay/socks5/bench 类实验命令。
5. **分享/凭据**：无 `tsubasa-sharp://`；setup 需生成 ≥32 字节密码、URI/QR，客户端支持粘贴 URI/导入文件、去密导出；secret 不进日志。
6. **客户端数据面**：Connections 无逐连接行；UI 固定启动实验 CLI socks5，忽略 profile FEC/HARQ/reorder，不接 TUN/DNS/Rules。
7. **服务端/AOT**：`ServerRuntime` 只是每会话固定 `--upstream` UDP 转发、能力位 0；无正式 Server 项目/安装包/systemd/升级回滚。
8. **Android**：Manifest 无 VPN/前台/网络权限，无 VpnService；只链接 Core+Presentation，不带 CLI/网络库；无数据面。

## 5. P1/P2 工作包（不降低门槛）

- UpstreamStreams → CLI/server，FieldReport 产品化；REPAIR/FEC、pacing/CC、批量 ACK/半关闭；FakeTcp Reliable 接线 + Windows WinDivert；Carrier 运行时。
- DNS/Rules/TUN 产品接线：真实 TUN、用户态 TCP 栈、53 劫持/DoH/DoT、受保护 socket/protect、默认 fake-IP、真实 CN 数据集、原子 reload/逐连接解释。
- 产品客户端配置：版本化 schema、规则/DNS 编辑器、导入导出/加密备份、首启引导、权限与诊断、系统托盘/自启、日志导出；完整可访问性与对比度/200% 缩放验证。
- M0–M5 性能/协议缺口：AWS-LC 后 hotloop/alloc/soak、非 SMT/真实 NIC/GSO/Ring/Windows RIO、受控丢包矩阵、QUIC/TLS look/诱饵、Padding wire、setup/包长发现接线或 ADR。
- 发布与文档：Linux 安装/升级/回滚/卸载、桌面安装包/签名/公证、Android 正式签名/真机、SBOM/校验和/第三方 notices、docs/zh-CN 与 docs/en 镜像与 CI 检查。

## 6. 已发现的文档口径不一致（待同步修）

- PLAN §0.1 标题仍写 v19/v20，未记 M6/M7 切片（1906 项、四工作流 success）和默认 adaptive；M6 仍写“无双语页面/系统代理”与已有库切片冲突。
- 顶部“最近已确认全量 CI 是 v14”与 v19/v20/2026-12-25 记录冲突；README line 141 仍称仅 M0 壳、line 145 仍是 638 项、README M0–M5 验证状态未更新。
- M0 报告仍写 v19 最终全量 CI 未提供结果；多处“v19 公开链路报告待归档”但报告已存在。
- `docs/dev/specs/adaptive-fec-default-zh.md` 孤立且过期：所引 `docs/dev/benchmarks/adaptive-default-v22-zh.md` 与 `docs/dev/evidence/adaptive-default-v22/summary.md` 不存在；代码实为 1135 B 满包、≤50% 连续两轮、1500 ms、1 帧/40 ms、接收方请求对端 sender 启用。
- `docs/dev/optimize/0002-native-aead-batch.md` 仍标“采纳”，但引用的 IPsec MB 文件已移除；应标历史并被 AWS-LC 取代。
- `PROJECT-CARDS.md` 是未跟踪的 harness 文件，滞后且不应提交。

## 7. 外部约束/不能在此环境完成

- 公共网络/私有主机/真实 NIC/netem/root raw socket、E1/E2 等实验环境，以及上游 Go oracle 的可执行副本。
- 干净 Linux VM、Windows/macOS 真机安装/系统代理/签名/公证、Android 真机、iOS 构建（需 Apple 账号/Network Extension/签名）。
- 任何未实测的 G0–G14 项必须保持“未通过/未验证”，不能用单测、harness、CI 存活或库级矩阵替代。
