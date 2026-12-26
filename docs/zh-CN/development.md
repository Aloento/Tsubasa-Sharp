# 开发

**简体中文** | [English](../en/development.md) · [项目 README](../../README.zh-CN.md)

本页面向参与开发的人员：仓库布局、工具链、构建与测试、辅助程序、打包、CI 与发布。当前交付状态与未验证范围也列在最后。

## 仓库布局

| 路径 | 内容 |
| --- | --- |
| `src/TsubasaSharp.Protocol`、`Crypto`、`Obfs`、`Carrier`、`FakeTcp` | v2 会话、密码学原语、混淆、载体与 fake-TCP |
| `src/TsubasaSharp.Client.Core`、`Client.Net`、`Client.Relay` | 客户端引擎、直连 UDP 客户端、TSMS/1 中继与流 |
| `src/TsubasaSharp.Rules`、`Dns`、`Streams`、`Socks5`、`Tun`、`Tun.Runtime`、`TunnelHost`、`TcpStack`、`Routing`、`SystemProxy` | 规则与 DNS、TSMS/1 流、混合代理、TUN 宿主与数据面、系统代理 |
| `src/TsubasaSharp.Cli` | NativeAOT CLI：`client`、`server`、`relay`、`socks5`、`tun`、`setup server`、`serve`、`share`、`profile`、`update`、`upgrade`/`rollback`/`rollout`、`doctor`、`status` |
| `src/TsubasaSharp.App.Avalonia` | Avalonia 12.2.2 桌面应用与 Android/iOS 平台代码；iOS 扩展位于 `Platforms/iOS/Extension` |
| `src/TsubasaSharp.Presentation` | 与平台无关的界面状态、配置档案目录、捕获偏好与 TUN 会话服务 |
| `src/TsubasaSharp.Share`、`Qr`、`Update`、`Rollout`、`Config`、`Look`、`UpstreamStreams` | 分享格式与二维码、签名更新、发布回滚、配置、未接入的 Look 研究与仅供测试的上游流编解码 |
| `src/TsubasaSharp.Benchmarks`、`NetemBench`、`UdpIoBench` | 基准与探测工具 |
| `native/`（含 `native/gvisor-helper`） | 六个 RID 的 gVisor 辅助程序与源码模块（Go 模块，Go 1.27.5） |
| `tests/` | 单元测试项目，包括 `App.iOS.Tests`、`Tun.Runtime.Tests` 等 |
| `scripts/ci`、`scripts/release`、`scripts/native` | 检查器、发布打包与签名脚本、辅助程序构建脚本 |
| `.github/workflows` | 仅 `ci.yml` 与 `release.yml` |
| `docs/en`、`docs/zh-CN` | 英文与简体中文最终文档（各 10 页） |
| `packaging/`、`assets/`、`data/`、`scripts/interop` | 服务安装与更新契约、截图与图、规则数据、上游互通参考脚本 |

## 工具链

- .NET SDK **11.0.101**，由 `global.json` 固定（`rollForward: latestFeature`，不允许预发布）；项目使用 C# 15 与 .NET 11。
- Go **1.27.5**：仅构建 gVisor 辅助程序时需要。
- Python 3.10+（仅标准库）：CI 检查器、发布脚本与发布包内 `release-tools` 校验工具。
- 平台工具链：Windows 无额外要求（Wintun 驱动不随仓库提供）；Linux 构建无需特殊权限，运行 fake-TCP/TUN 需要相应权限与 iproute2；Android 构建需要 `net11.0-android` 工作负载；iOS 构建需要 macOS、Xcode 27.3 与 `net11.0-ios` 工作负载。

## 构建与测试

```sh
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
```

按需运行单个测试项目或过滤测试，例如 `dotnet test tests/TsubasaSharp.Tun.Tests -c Release --filter <名称>`。共享核心的快速构建与测试使用 `TsubasaSharp.Core.slnf`（CI 的 `build-test` 任务在 Windows 与 Ubuntu 上以 Release 构建，并要求原生 AEAD 后端可用）。

从源码运行界面与 CLI：

```sh
dotnet run --project src/TsubasaSharp.App.Avalonia -c Release
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
```

移动端：`dotnet build src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj -c Release -f net11.0-android37.0`（Android）；iOS 用 `-f net11.0-ios -r ios-arm64` 并需 macOS/Xcode。`dotnet publish` 命令见下文与工作流。

## gVisor 辅助程序

`native/gvisor-helper` 是 Go 模块，基于 gVisor（修订 `v0.0.0-20261010064756-cd110d9dec04`，Apache-2.0 与 BSD-3 组件许可见 `licenses/`）。构建：

```sh
scripts/native/build-gvisor-helper.sh            # 全部六个 RID
scripts/native/build-gvisor-helper.sh linux-x64  # 单个 RID
```

输出到 `native/<rid>/gvisor-helper`（Windows 为 `.exe`），采用 `CGO_ENABLED=0` 与 `-trimpath`。仓库签入了 win-x64、win-arm64、linux-x64、linux-arm64、osx-x64、osx-arm64 六个 RID 的二进制。辅助程序通过标准输入/输出与 TUN 宿主进程通信（`[uint16 大端长度][数据包]` 帧），日志写标准错误，参数为 `--bridge HOST:PORT --token --mtu --log`；每条 TCP 流把令牌行写入桥接。运行时查找顺序：可执行文件旁、`--gvisor-helper`、`TSUBASA_GVISOR_HELPER`、应用目录或其父目录下的 `native/<rid>/`、`PATH`。找不到时 `tun` 返回 `E_TUN_GVISOR_HELPER`，不会静默回退到受管 netstack；`--netstack managed` 才是显式回退。桌面与服务端归档及桌面应用都携带 CLI 与匹配的辅助程序。

## 桌面打包

桌面客户端以 CoreCLR 自包含（非框架依赖）的 ReadyToRun 方式发布：

```sh
dotnet publish src/TsubasaSharp.App.Avalonia -c Release -r <RID> --self-contained true -p:PublishReadyToRun=true -o out
python scripts/release/package_desktop.py --rid <RID> --version <VER> --publish-dir out --output-dir <DIST> --commit <SHA> --build-number <N> --cli-archive <CLI_ARCHIVE>
```

支持的 RID：win-x64、win-arm64、linux-x64、linux-arm64、osx-arm64。Windows 归档为 `app/` 加 `cli/`（匹配的 CLI 归档与 gVisor 辅助程序）及 `install.ps1`/`uninstall.ps1`；Linux 归档在根目录包含应用文件与辅助程序、`cli/`、`install.sh`/`uninstall.sh`；macOS 归档为 `TsubasaSharp.app/` 加 `cli/` 与 `install.zsh`/`uninstall.zsh`。服务端 CLI 以 NativeAOT 自包含发布（`-p:PublishAot=true -p:SelfContained=true`），由 `scripts/release/package_cli.py` 打包。

## Android 与 iOS 构建

**Android**：CI 用 `dotnet publish src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj -c Release -f net11.0-android37.0 --no-restore -p:AndroidKeyStore=true ... -p:AndroidPackageFormat=apk -p:AndroidEnableProfiledAot=false` 生成通用 APK；未提供 `ANDROID_KEYSTORE_*` 机密时使用临时演示密钥库签名。应用 ID 为 `io.github.aloento.tsubasharp`，最低 Android API 31。

**iOS**：`dotnet restore`/`dotnet publish` 使用 `-f net11.0-ios -r ios-arm64 --self-contained true -p:EnableCodeSigning=false` 产出应用，再由 `codesign --force --deep --sign -` 做 ad-hoc 签名，并由 `scripts/release/package_ios.py` 打包为 `tsubasa-sharp-ios-<ver>-selfsigned.ipa`。应用与内嵌扩展（`PlugIns/TsubasaSharp.App.iOS.Extension.appex`）都声明 Network Extension 与 App Groups 能力，应用 ID 为 `io.github.aloento.tsubasharp` 与 `.PacketTunnel`。发布不使用 Apple Developer 账号或描述文件；**ad-hoc 签名无法激活 Network Extension**，要使用隧道必须按[客户端](client.md)的说明用付费团队重新签名。iOS 源码可针对 Microsoft.iOS 引用程序集做静态/临时编译验证，`tests/TsubasaSharp.App.iOS.Tests`（83 个测试）与 `scripts/ci/validate_ios_tunnel.py`（149 项静态检查）在 CI 中运行；未做设备运行时验证与完整 Xcode 发布验证。

## 持续集成

CI 仅由 `.github/workflows/ci.yml` 与 `release.yml` 两个工作流组成。`ci.yml` 由 `scripts/ci/affected.py` 的路径依赖图决定哪些任务运行；共享核心的变更会传播到核心构建/测试、桌面、Android、iOS 元数据检查、gVisor 辅助程序构建与文档检查。任务包括：

- `changes`：检测受影响组件；
- `checks`：仓库检查（隐私、包契约、发布契约、发布脚本自检、affected 测试、YAML 与 shell/PowerShell 语法）；
- `build-test`：Windows 与 Ubuntu 上的核心测试矩阵；
- `desktop-sanity`：构建桌面头项目；`android-sanity`：Android 元数据校验；`ios-sanity`：iOS 元数据与 `validate_ios_tunnel.py`；
- gVisor 辅助程序构建：`go vet`、六个 RID 与 linux-x64 冒烟测试；
- `docs`：`python scripts/ci/check-docs.py`；
- 最终聚合任务 **`CI result`**。

## 发布、签名与更新源

`release.yml` 在推送 `v*` 标签或手动触发（输入 `version` 与 `draft`）时运行。任务：`meta`、gVisor 辅助程序（六个 RID，作为 3 天保留期的交接产物）、服务端 CLI（NativeAOT，win-x64、win-arm64、linux-x64、linux-arm64、osx-arm64）、桌面客户端（CoreCLR 自包含 ReadyToRun，同五个 RID）、Android 通用 APK（Ubuntu）、iOS 自签名 IPA（`xcode-27` 运行器，Xcode 27.3）与 `assemble`。Actions 产物只用于短期交接，保留 3 天；长期交付物是 GitHub Release 资源：

- 服务端 `tsubasa-sharp-<ver>-<rid>.zip`/`.tar.gz`；桌面 `tsubasa-sharp-client-<ver>-<rid>.zip`/`.tar.gz`；
- `tsubasa-sharp-android-<ver>-universal.apk`（附签名证书、`apksigner-verify.txt`、`android-signing.json`）；`tsubasa-sharp-ios-<ver>-selfsigned.ipa`；
- `install-server-en.ps1`、`install-server-zh-CN.ps1`、`install-server-en.sh`、`install-server-zh-CN.sh`；
- `SHA256SUMS`、每个资源的 `.sha256`、`RELEASE-NOTES.md`、`SIGNING.txt`、`README.txt`、`release-manifest.json`、`update-feed.json`、`rollout-manifest-linux-x64.json`、发布公钥 `release-signing-public.pem`、`release-tools-<ver>.zip` 与签名证据。

**签名**：`update-feed.json` 与 `rollout-manifest-linux-x64.json` 由 ECDSA P-256 签名。未配置 `RELEASE_SIGNING_KEY_PEM` 与 `RELEASE_SIGNING_KEY_ID` 时使用每次运行生成的临时演示密钥（`demo` 模式），只证明本次发布内部一致，不是长期信任锚。Android 未配置 `ANDROID_KEYSTORE_*` 时使用临时演示密钥库。Windows PE 未做 Authenticode 签名，macOS 应用仅 ad-hoc 且未公证，Linux 归档没有 GPG/minisign 签名。`release-manifest.json` 与校验和不带发布密钥签名。

**更新源**：CLI 的 `update check`/`update download` 只做校验与暂存，要求显式提供更新源；`--public-key`/`--key-id`（或成对的环境变量）用于需要带外获取公钥的临时或运营密钥签名更新源，否则使用内置演示公钥。桌面应用的**设置 → 更新**只使用内置演示信任库检查最新官方已签名更新源（可用 `TSUBASA_UPDATE_FEED`/`TSUBASA_UPDATE_CHANNEL` 覆盖），并暂存经校验的桌面归档；它没有自定义信任公钥输入。非 `stable` 桌面通道必须显式设置 `TSUBASA_UPDATE_FEED`；暂存后卡片显示归档路径并可打开所在文件夹。资源文件链接基于配置的逻辑更新源 URL 解析，不使用重定向目标。两者都不含自动安装器、安装程序衔接或启动时检查。feed 的通道默认 `stable`。发布签名密钥与 Android 密钥库机密由运维仓库机密提供，从不写入产物。

## 验证范围

- 通过：与协议、密码学、配置、分享、规则、DNS、TUN 组件、TUN 宿主、更新、发布回滚、客户端/中继、桌面呈现等对应的单元测试；Windows 与 Ubuntu 的核心测试矩阵；gVisor 辅助程序的构建与 linux-x64 冒烟；iOS 的 83 个应用侧测试与 149 项扩展静态检查。
- **未经运行时验证**：Android `VpnService` 引擎未在实体硬件上验证；iOS 扩展未在设备或完整 Xcode 发布流程中运行；提权后的 TUN 在 Windows（UAC）与 Linux（pkexec）上的完整系统路由/DNS 变更只在单元测试与模拟环境中验证，macOS 则没有 TUN 主机实现，也不提供捕获提权；`tun` 使用 fake-TCP 载体的组合未做运行时验证；TUN 的受管 netstack、IPv6 真实系统变更与恢复也仅经单元/模拟验证。
- 上游互通脚本位于 `scripts/interop` 等目录作为参考，但**不在 CI 中运行**；发布文档中关于上游的声明限于基础 v2 UDP 数据报会话。
- 发布的 IPA/APK 不被应用商店分发；提权 TUN 与 Android VPN 路径的验证请在你的环境自行完成。
