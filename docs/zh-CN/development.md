# 开发

**简体中文** | [English](../en/development.md) · [项目 README](../../README.zh-CN.md)

本页说明源码结构、本地构建与测试、gVisor 辅助程序、持续集成门控、打包发布和文档检查。面向使用者的安装与运行步骤见[快速开始](getting-started.md)。

## 工具链与源码结构

- .NET：由根目录 `global.json` 固定的 .NET SDK **11.0.101**、.NET 11 运行时与 **C# 15**；构建脚本还使用 Python 3，CI 的工作流校验使用 PyYAML。
- 移动端：Android 与 iOS 目标需要 .NET 移动工作负载；发布 iOS 还要求 macOS 与 Xcode。Android 发布任务使用 JDK 21 与 Android SDK。
- gVisor 辅助程序：需要 **Go 1.27.5**，模块版本固定在 `native/gvisor-helper/go.mod`。
- 发布、安装与更新工具：`scripts/release/`、`packaging/` 与 `.github/workflows/release.yml`。

主要源码目录：

| 目录 | 职责 |
| --- | --- |
| `src/TsubasaSharp.Crypto`、`Protocol` | 口令派生、握手、密钥调度、会话、帧编解码、抗重放与能力协商。 |
| `src/TsubasaSharp.Obfs`、`Look`、`FakeTcp`、`Carrier` | PSK 外层混淆、Look 外观、fake-TCP 载体与载体选择。 |
| `src/TsubasaSharp.Streams`、`UpstreamStreams`、`Socks5` | TSMS/1 流复用、独立实现的 `CapStream` 上游风格流层（REPAIR、pacing、拥塞/流控与 DATAGRAM）、SOCKS5 与 HTTP 代理。 |
| `src/TsubasaSharp.Client.Core`、`Client.Net`、`Client.Relay` | 客户端隧道、网络与数据报处理、中继会话客户端。 |
| `src/TsubasaSharp.Tun`、`Tun.Runtime`、`TcpStack`、`L3Vpn` | TUN 设备与恢复、数据面、用户态 TCP 栈、三层 VPN。 |
| `src/TsubasaSharp.Tun` 的 gVisor 桥接、`native/gvisor-helper` | gVisor 辅助进程及进程序列的本地 TCP 桥。 |
| `src/TsubasaSharp.Dns`、`Routing`、`Rules` | DNS 解析与加密、路由、规则与规则清单。 |
| `src/TsubasaSharp.Presentation`、`App.Avalonia` | 桌面、Android、iOS 共用的展示逻辑与 Avalonia 应用头。 |
| `src/TsubasaSharp.Cli` | 单一命令行入口与各子命令。 |
| `src/TsubasaSharp.Config`、`Share`、`Qr`、`Update`、`Rollout`、`SystemProxy`、`TunnelHost` | 配置与分享格式、更新验证、Linux 服务端 rollout、系统代理恢复与宿主设施。 |
| `tests/` | 与源码项目对应的 .NET 测试工程；`benchmarks/` 与网损、吞吐基准工具。 |
| `scripts/ci`、`scripts/release`、`scripts/interop/upstream`、`packaging`、`.github/workflows` | 检查、发布工具、上游互操作 harness、安装器与工作流。 |

`TsubasaSharp.slnx` 是主解决方案；`TsubasaSharp.Core.slnf` 是 CI 在桌面与 Linux 运行的核心项目子集（不含 Avalonia 桌面头）。平台移动目标对源码的可见性不同，修改共用文件时要在 CI 中确认对应目标仍能通过。

## 本地构建与测试

在仓库根目录执行：

```sh
dotnet restore TsubasaSharp.slnx
dotnet build TsubasaSharp.slnx -c Release --no-restore
dotnet test TsubasaSharp.slnx -c Release --no-build
```

运行桌面应用与 CLI：

```sh
dotnet run --project src/TsubasaSharp.App.Avalonia -c Release
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
```

只跑某个测试工程时，直接把对应 `tests/TsubasaSharp.*.Tests` 项目传给 `dotnet test`。CI 的 Linux 与 Windows 构建作业使用 `TsubasaSharp.Core.slnf` 并设置 `TSUBASA_AEAD_REQUIRE_NATIVE=1`，确保原生 AEAD 路径被实际验证。修改加密、握手或帧格式时，同时运行相关单元测试与互通/协议测试；在提交前至少运行下列仓库检查：

```sh
python scripts/ci/check-docs.py
python scripts/ci/check-privacy.py
python scripts/ci/check-package.py
python scripts/ci/check-release.py
python scripts/ci/test-affected.py
python scripts/release/selftest.py --require-complete
```

这些脚本在 Linux 与 Windows 都可运行（需要可用的 Python 3；工作流 YAML 校验需要 PyYAML）。`selftest.py` 创建临时密钥与归档，覆盖归档往返、Android 与 iOS 签名前置条件及布局、汇总包、校验和、schema 与安装器回滚；`--require-complete` 会把意外的跳过视为失败，不可用平台的测试会明确报告为跳过。

## 上游互操作实测

`scripts/interop/upstream/run.py` 从干净检出构建固定版本的上游 `tsubasa` CLI/Go 驱动与本仓库 CLI，再用真实进程通过干净 UDP 回环运行场景。它需要 .NET 11 SDK、PATH 上的 Go（或 `--go`）、标准库 Python 3 与 `git`，并通过 `--upstream PATH` 或 `TSUBASA_UPSTREAM_DIR` 指向固定提交的干净检出。默认运行全部四个场景并重新构建；`--scenario NAME` 可重复选择场景，`--no-build` 复用已有工作目录。构建产物与运行日志写到仓库之外。

四个默认场景：

- **上游客户端 → 本仓库 CLI 服务端**：基础 v2 UDP、双方匹配设置，2048 字节 UDP 回显经 FRAG 重组；本仓库要求 `--pq require`，双方日志确认 ML-KEM 升级。
- **本仓库 CLI 客户端 → 上游服务端**：同一基线与后量子要求，反向完成 2048 字节回显与 ML-KEM。
- **本仓库 C# `UpstreamStreams` 驱动 → 上游 `relay.NewServer`**：驱动请求 CapStream，协商 `0x8`，通过打开的流完成 131072 字节 TCP 回显。上游 relay 配置需要 `Streams:true`、`Transport:"udp"`。
- **上游 `relay.Client` 驱动 → 本仓库 CLI `relay --carrier udp`**：上游默认声明完整能力，协商 `CapPq + CapStream`（`0x9`），完成 131072 字节 TCP 回显。

基础场景的匹配设置是：上游 `-window none -calibrate=false -fec=false -harq=false -reorder=false -transport udp -paths 1 -obfs=false`，本仓库直接节点使用无混淆的 `--basic --pq require`。`--basic` 关闭本仓库自适应探测，所以两侧都不启用 FEC、HARQ 或重排。CapStream 路径的 UDP 已足够；上游中继必须显式启用流。

**实测结论与边界：** 在干净回环、Windows、Release CLI 上，上述四个场景通过并确认双向基础互操作与双向 CapStream 互操作；上游客户端到本仓库中继的场景还包含后量子升级。这不是丢包或高延迟网络上的时序等价测试。Look/QUIC、fake-TCP、TUN、中继 UDP 扩展 `0x100`、TSMS/1、多路径与 yamabiko 都未实测；harness 只记录 `yamabiko` 参考固定提交 `ea74a17ad3838795332a9fcb91438e7d83b1118a`，不构建也不运行它。

中继为兼容上游做过两项修正：写入上游客户端选择的 stream token，以及应答 `FlagWant`/`ReportsWanted` 的 FieldReport 与定时链路报告。修复前上游在约 62KB 后停滞，尽管流级 TALLY 正常；拥塞窗口依赖这些链路报告增长。完整设置、场景证据与限制见 `scripts/interop/upstream/README.md`，协议结论见[协议](protocol.md)。

## gVisor 辅助程序

`native/gvisor-helper` 是本仓库固定维护的 Go 源码（包含 `go.mod`、`go.sum`、`main.go` 与 `licenses/`），依赖版本固定在 `go.mod`。它不是下载的预编译二进制。辅助程序负责 IPv4 与 IPv6 的本地 TCP 终结，通过标准输入输出长度前缀帧接收原始 IP 包，经带令牌的本地回环桥接把 TCP 流交给 .NET 宿主；TUN 设备、路由、DNS、UDP 与规则由 .NET 主机管理。

构建脚本要求 Go 1.27.5，设置 `GOTOOLCHAIN=local` 并禁用 CGO，默认构建全部六个 RID，也可以只传入需要的一个或几个 RID：

```sh
scripts/native/build-gvisor-helper.sh
scripts/native/build-gvisor-helper.sh linux-x64 osx-arm64
```

输出写在 `native/<RID>/gvisor-helper`（Windows 为 `gvisor-helper.exe`），RID 为 `win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`。TUN 默认使用辅助程序，运行时会从可执行文件旁、祖先 `native/<RID>/`、`TSUBASA_GVISOR_HELPER`、`PATH` 等位置查找；在源码工作区从 `dotnet run` 启动桌面应用时，先在仓库中构建本机 RID 的辅助程序，或用 `--gvisor-helper PATH` 显式指定。找不到辅助程序是硬错误，不会自动回退到托管栈。

升级 Go 依赖时同时更新 `go.sum`、相关第三方声明与许可文件，并保持固定版本可复现。不要把上游 Tsubasa/yamabiko 的代码复制进本仓库或其 Go 模块；上游项目采用 PolyForm Noncommercial 许可，只作测试与基准参考。

## 持续集成与依赖门控

`.github/workflows/ci.yml` 在推送到 `main`、拉取请求、手动触发和每周计划任务时运行。每个事件先运行轻量的 `changes` 作业，调用 `scripts/ci/affected.py` 根据解决方案、项目引用与共享输入计算受影响组件（`core`、`desktop`、`android`、`ios`、`gvisor`、`docs`、`checks`）。已知路径只启用对应作业；未知或全局构建输入回退为全量；手动与计划任务总是全量覆盖。事件级 `paths` 过滤不会用来跳过整个工作流。

主要作业：

- **`checks`**：隐私检查、打包与发布配置检查、发布工具与依赖门控自测试、工作流 YAML 校验、shell 与 PowerShell 语法校验，每次事件都会运行。
- **`build-test`**：Windows 与 Ubuntu 上对 `TsubasaSharp.Core.slnf` 做 Release 恢复、构建与测试，并设 `TSUBASA_AEAD_REQUIRE_NATIVE=1`。
- **`desktop-sanity`**：构建默认目标框架的 Avalonia 桌面头；**`android-sanity`** 与 **`ios-sanity`** 校验移动项目元数据、iOS 数据包隧道扩展与 entitlements，不运行设备测试。
- **`gvisor`**：对 Go 模块执行 `go vet`，构建并核对六个 RID 的辅助程序，冒烟运行 Linux x64 版本；仅在与辅助程序相关时运行。
- **`docs`**：文档改动时运行链接与页面检查。

聚合作业的显示名是 **`CI result`**（作业 id 为 `ci`）。它依赖上述全部作业，只有每个依赖都成功或按影响分析被跳过时才通过；任何失败都会使它失败。分支保护应要求这个聚合检查，这样文档-only 或其他被安全跳过的作业不会把必需检查卡住，而实际失败不会被掩盖。

## 打包与发布

`.github/workflows/release.yml` 在 `v*` 标签推送或手动触发时运行；手动输入可给出 `version` 与是否创建草稿。它先生成元数据与六个 RID 的 gVisor 辅助程序，再构建各产物：

| 产物 | 目标 | 说明 |
| --- | --- | --- |
| 服务端 CLI | Windows x64/arm64、Linux x64/arm64、macOS arm64 | NativeAOT 自包含归档；可执行文件旁带对应 RID 的 `gvisor-helper`（Windows 为 `.exe`）与 `SHA256SUMS`。 |
| 桌面客户端 | 同上五个 RID | 自包含 CoreCLR 打包，内含对应 CLI 归档和与桌面可执行文件配套的辅助程序。 |
| Android | 通用 APK | 包含 arm64-v8a 与 x86_64。设置了 `ANDROID_KEYSTORE_*` 密钥时用该密钥签名，否则生成并丢弃临时演示密钥，发布签名证据。 |
| iOS | 自签名 IPA（默认）；完整配置签名机密时另产出 Apple 签名 IPA | 设备构建，包含应用与数据包隧道扩展；**ad-hoc 签名不能启动扩展**，真实使用必须用付费 Apple Developer 团队为应用与扩展重新签名，并为两者配置 Network Extension 与 App Groups。可选的 Apple 签名路径要求仓库中完整配置六个 `IOS_*` 签名机密；只设置一部分时打包失败，不会混用身份。 |
| 汇总 | `assemble` | 用 `scripts/release/build_release.py` 生成签名清单、更新源、rollout 清单、校验和与发布说明，并通过 `gh` 创建或更新 GitHub Release。 |

服务端 Linux 归档中的 `install.sh` 会校验 `SHA256SUMS`，把 `gvisor-helper` 安装为 `/usr/local/lib/tsubasa-sharp/releases/<版本>/gvisor-helper`（可执行权限）并与 `tsubasa-sharp` 放在一起；使用 `--skip-verify` 会同时跳过对辅助程序的校验。归档内的 `install.sh` 只放置文件并切换版本，不启动服务；发布根目录的 `install-server-en.sh`/`install-server-zh-CN.sh` 一键包装器下载并校验归档后再调用它，并执行 `rollout bootstrap`。macOS 桌面安装器按发布包中的辅助程序安装桌面与 CLI 文件；Windows 卸载器只删除已知的归属路径，即使目录中存在标记也不扩大删除范围；无关文件会保留，仅当目录为空时移除目录。

发布工作流共上传 **48** 个发布资产。根目录新增的四个一键入口是 `install.ps1`（Windows 桌面，按当前用户安装）、`install.sh`（Linux 桌面）、`install.zsh`（macOS 桌面）与 `install-server.zsh`（macOS arm64 服务端 CLI，当前用户安装，打印前台 `serve` 命令，不安装 launchd 守护进程且不需要 `sudo`）；它们解析最新非预发布版或 `TSUBASA_VERSION` 指定的版本，校验 `SHA256SUMS` 后运行归档中经过校验的安装器。原有四个本地化服务端包装器 `install-server-en.ps1`、`install-server-zh-CN.ps1`、`install-server-en.sh`、`install-server-zh-CN.sh` 继续发布；Windows 的 `-zh-CN` PS1 含 BOM，应作为下载后的文件运行，裸 `irm | iex` 使用英文入口。本地 CI 的 shell 与 PowerShell 语法检查不覆盖 zsh（本机未提供 zsh），Linux 与 macOS 的实际安装路径也未在对应操作系统上执行；新增入口有发布工具自测与包装器脚本校验，不等于已实机执行完整安装。

发布工作流可对同一版本重跑：若目标标签的 Release 已存在，它会更新发布说明与资产，但除非本次运行要求设置，已有发布的草稿与预发布状态保持不变。只有输入 `draft` 为真时才加 `--draft=true`，非稳定版本才加 `--prerelease=true`；不会加 `--draft=false` 或 `--prerelease=false`，因此重跑不会仅因 `draft` 输入为空就发布已有草稿或把预发布改成正式版本。新建发布仍在请求时使用草稿，非稳定版本标为预发布。目标提交以标签指向的提交为准；当 `gh` 报告的分支名不是提交对象时，会通过标签提交的校验与回退确定目标。清理过期暂存文件时，已失效的文件句柄会被忽略，不会因此中断之后的暂存。发布资产只发布到 GitHub Release，不把汇总包上传为 Actions 产物；作业间传递产物保留三天。汇总时先上传所有非更新源资产，再用单独的后续调用上传 `update-feed.json`，避免签名更新源早于其引用的资产出现；更早重跑留下的已被取代远程资产不会清理。

更新源格式为 `tsubasa.update-feed` 版本 1，由 ECDSA P-256 签名。默认汇总使用临时演示密钥，只有同时配置 `RELEASE_SIGNING_KEY_PEM` 与 `RELEASE_SIGNING_KEY_ID` 才使用提供的工作流密钥；只设置其中一个会使构建失败，不会为密钥自行编造 ID。`update download` 与桌面“下载并暂存”只暂存完成签名与哈希校验的资产，不安装也不执行；每次尝试使用唯一资产文件名，以原子替换 `state.json` 为提交点，提交前失败保留原有条目，提交后删除旧资产是尽力而为，同一暂存条目的并发下载没有串行化。资产相对路径始终相对配置的逻辑更新源目录解析，不取更新源重定向后的目标；`assets[].file` 不接受查询串、片段或百分号转义，`version` 与 `minVersion` 不接受 SemVer 构建元数据。仓库不分发生产签名私钥，CLI 默认只信任演示密钥 `tsubasa-demo-2026`，可用成对的 `--public-key FILE` 与 `--key-id ID`（或对应环境变量）配置自己的信任锚；桌面设置页不接受自定义信任密钥。

移动端注意事项：Android 应用通过 `VpnService` 运行数据面，iOS 通过 Network Extension 数据包隧道扩展运行同一套进程内数据面。两者都不启动 gVisor 辅助程序；iOS 的隧道需要 Apple 签发的能力、App Groups 与匹配的 provisioning profile，当前的 ad-hoc 发布 IPA 只用于演示安装，项目不宣称已在实体设备上验证移动数据面。

## 文档与贡献检查

- 文档分为 `docs/en` 与 `docs/zh-CN` 各十页，根 `README.md` 与 `README.zh-CN.md` 与它们相互链接。`scripts/ci/check-docs.py` 检查页面集合、标题、语言切换链接、README 图片与必需链接、相对链接及锚点，并检查 README 末尾的许可要求。改标题或增删页面时必须同时更新中英文两侧与检查器。
- `scripts/ci/check-privacy.py` 扫描本机路径、分享主机、私人令牌、密钥材料与不允许公开的字符串；不要为了绕过检查而改写机密，应真正移除它们。
- 文档只描述当前代码的实际行为与已知边界；不写开发过程、实施状态、后续计划或内部编号。功能与限制必须与代码一致，已实现并由测试覆盖但未实机验证的能力要明确标注其验证边界。命令输出与示例使用三反引号代码围栏。
- 提交前从干净工作树运行仓库检查并确认没有生成物、个人路径或敏感值混入改动。源码行为改变时同步修改对应文档页面与检查器期望。
