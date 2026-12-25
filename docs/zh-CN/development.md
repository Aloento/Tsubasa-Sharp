# 开发

**简体中文** | [English](../en/development.md) · [项目 README](../../README.zh-CN.md)

本页面向贡献者与打包人员：如何构建、测试、打包与发布 Tsubasa-Sharp。仓库要求 C# 15 与 .NET 11。签入的 `global.json` 将 SDK 固定为 11.0.101，并使用 `latestFeature` 前滚；C# 设置、可空引用类型、警告视为错误以及确定性构建位于 `Directory.Build.props`。

## 仓库结构

| 领域 | 项目 |
| --- | --- |
| 发布前端 | `src/TsubasaSharp.Cli`, `src/TsubasaSharp.App.Avalonia`, `src/TsubasaSharp.Presentation` |
| 客户端会话与配置档案 | `TsubasaSharp.Client.Core`, `TsubasaSharp.Share`, `TsubasaSharp.Qr` |
| TUN 与网络 | `TsubasaSharp.Client.Net`, `TsubasaSharp.Client.Relay`, `TsubasaSharp.Tun`, `TsubasaSharp.Tun.Runtime`, `TsubasaSharp.TunnelHost`, `TsubasaSharp.Routing`, `TsubasaSharp.Dns`, `TsubasaSharp.TcpStack` |
| 核心协议与策略 | `TsubasaSharp.Protocol`, `TsubasaSharp.Crypto`, `TsubasaSharp.Streams`, `TsubasaSharp.Socks5`, `TsubasaSharp.Obfs`, `TsubasaSharp.Rules`, `TsubasaSharp.SystemProxy` |
| 运维 | `TsubasaSharp.Rollout`, `TsubasaSharp.Update` |
| 无接入数据通路的库 | `TsubasaSharp.FakeTcp`, `TsubasaSharp.Carrier`, `TsubasaSharp.Look`, `TsubasaSharp.UpstreamStreams`（及其测试套件） |

`tests/` 与源码项目一一对应，使用 xUnit 测试。`TsubasaSharp.Benchmarks`、`TsubasaSharp.NetemBench` 与 `TsubasaSharp.UdpIoBench` 是测量工具，而非发布组件。发布工具位于 `packaging/` 与 `scripts/release/`；CI 与文档检查位于 `scripts/ci/` 与 `scripts/data/`。

## 前置条件

- **.NET SDK 11.0.101 或兼容的更新功能带。** 用 `dotnet --version` 检查。桌面构建还需要平台的 GUI 技术栈对应的原生前置条件。
- **NativeAOT 工具。** Linux 需要 C 工具链与 zlib 开发头文件（Ubuntu 上为 `clang`、`zlib1g-dev`）；Windows 需要 MSVC 构建工具。请在目标操作系统与架构上发布，不要假定交叉编译可用。
- **Python 3.12+**，用于发布打包、冒烟检查与仓库静态检查。部分辅助脚本只使用标准库；打包测试需要脚本直接导入的 Python 包。
- **可选的平台工具链。** Android 构建需要 .NET Android 工作负载、Android SDK 以及该工作负载支持的 JDK。发布流水线使用 `net11.0-android37.0` 目标框架（在没有声明目标框架的地方也可用 `-p:TargetFramework=…` 选择）。iOS 构建需要 macOS、Xcode 与 iOS 工作负载。普通桌面构建与主测试套件不需要移动端工作负载。

## 构建与运行

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet restore TsubasaSharp.slnx
dotnet build TsubasaSharp.slnx -c Release

# Run the CLI from a project build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help

# Run the desktop GUI from source
dotnet run --project src/TsubasaSharp.App.Avalonia -c Release
```

警告视为错误。生成的输出位于 `bin`/`obj` 或 `artifacts` 下，不得提交。解决方案包含 GUI 与移动端相关源码项目；在 Linux CI 中，桌面项目针对已安装的 Linux 桌面依赖构建。

当前平台的自包含 NativeAOT CLI 大致如下：

```sh
dotnet publish src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj \
  -c Release -r linux-x64 -p:PublishAot=true -p:SelfContained=true \
  -o artifacts/cli-linux-x64
```

请使用与宿主匹配的 RID（`linux-x64`、`linux-arm64`、`win-x64`、`win-arm64` 或 `osx-arm64`）。NativeAOT 激活需要 C 工具链；发布脚本会规范化名称并把二进制文件包装成归档。不带 `PublishAot` 的普通自包含发布在调试时很有用。桌面应用通常按 RID 以自包含方式发布；macOS 还需要由 `scripts/release/package_desktop.py` 执行 `.app` 打包步骤。

## 测试

```sh
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build --no-restore

# One project, one test class filter example
dotnet test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj \
  -c Release --filter FullyQualifiedName~OuterFec
```

测试套件覆盖广泛：Argon2id、X25519、HKDF、AES-GCM、FEC、混淆、流、FakeTcp 与 ML-KEM 的确定性已知答案向量；解析器与校验器测试；回环协议、流、SOCKS、DNS、TUN 数据面、中继、rollout、更新与呈现层测试；以及针对 Windows、Linux 与 macOS 行为的平台特定测试。部分测试会启动回环服务器，或使用 raw socket、Windows 注册表/系统代理支持、TUN 设备、Wintun、Linux 网络命名空间或 `tc/netem`。这些测试是有条件的、需要特权，或由单独的测试工具脚本执行；它们并非在每个环境中都会运行。在假定跳过代表失败之前，请先阅读测试中的保护条件。

加密后端选择是可测试的。Linux x64 与 Windows x64 的 CI 设置 `TSUBASA_AEAD_REQUIRE_NATIVE=1`，因此必须使用签入的 AWS-LC 后端，加载失败即失败。其他 CPU/RID——以及未设置该环境变量的普通本地运行——可以回退到内置的 .NET AES-GCM 实现。`TSUBASA_AEAD_BACKEND=bcl` 强制使用托管后端；当缺少硬件特性时，FEC 使用托管的 SIMD/标量回退。

与发布 CI 对应的 Python 检查：

```sh
python scripts/ci/check-docs.py
python scripts/ci/check-package.py
python scripts/ci/check-release.py
python scripts/release/selftest.py --require-complete
```

平台专属的发布测试在缺少所需宿主机工具时会输出 `SKIP`，而不会计为通过。`--require-complete` 会把任何跳过变成失败退出，Linux CI 的仓库检查作业使用了该参数。Windows 构建/测试作业运行同一自测时不带此参数，因为其中两个仅限 POSIX 的安装程序用例在 Windows 上按预期跳过；该作业会实际演练 Windows PowerShell 5.1 的安装与卸载路径。

文档检查会校验两套镜像文档树、各级标题、语言链接、相对链接与锚点、所需图片以及 README 的结尾行。更改标题或新增页面时请保持两种语言同步。

## 持续集成

`ci.yml` 在推送到 `main`、拉取请求、手动 `workflow_dispatch` 以及每周计划任务上运行。它使用只读仓库权限与按 ref 的并发组。轻量的 `changes` 作业根据 `TsubasaSharp.slnx` 的项目引用与共享输入计算受影响组件：推送与拉取请求比较相应的提交范围，手动与计划任务则请求完整覆盖。工作流不使用事件级路径过滤，因此必需检查总能得到结果。

各组件作业消费变更检测输出。`build-test`（Windows 与 Ubuntu 矩阵）在核心代码或共享输入受影响时还原、构建并测试 Release 配置的 `TsubasaSharp.Core.slnf`，因此仅服务端改动不会编译 Avalonia 桌面主程序；`desktop-sanity` 在桌面或共享输入变化时构建默认 TFM 的桌面主程序。`android-sanity` 与 `ios-sanity` 校验对应移动平台的项目元数据，`gvisor` 在 Go 模块、二进制文件或构建脚本变化时执行 vet 并为六个 RID 构建辅助程序。共享项目与公共应用文件会选中所有依赖方，平台专属路径只选中该平台。文档、打包与数据输入会触发 `docs` 链接检查。`checks` 作业始终运行隐私扫描、打包与发布静态检查、发布工具与变更检测自测、工作流 YAML 解析以及 shell/PowerShell 语法检查。各操作系统独立报告测试失败（`fail-fast: false`），NuGet 包会被缓存；最终的 `CI result` 作业仅在全部依赖成功或按影响范围跳过时通过，分支保护应要求 `CI result`。耗时更长的需要特权的 TUN/FakeTcp 测试工具、基准测试、移动端构建、桌面归档包与签名发布属于单独的工作流或手动运行，而不是普通 CI。

## 发布流程

发布工作流由 `v*` 标签或手动触发。标签版本是去掉前导 `v` 的标签；预发布版本使用 beta 通道。手动触发可提供显式的 SemVer 2 版本（或默认开发版本）与通道。工作流在各自平台的作业中构建并打包：

- 面向 Windows 与 Linux x64/arm64 的 NativeAOT 服务端/CLI 归档包，以及 macOS arm64 的仅 CLI 归档包（没有 launchd 设置或服务端安装程序）。Windows 服务端归档包包含可执行文件与计划任务安装辅助脚本；Windows 辅助脚本注册的是登录时运行的按用户计划任务，而非 Windows 服务。Linux 服务端归档包包含可执行文件、systemd 单元以及安装/卸载辅助脚本。英文与简体中文一键服务端脚本配置 Linux systemd（安装、启用并启动单元）或 Windows 按用户后台计划任务。
- Windows、Linux x64/arm64 与 macOS arm64 的自包含 Avalonia 桌面归档包，带桌面安装脚本（`install.ps1`、`install.zsh` 或 `install.sh`）。
- 签名的 Android 通用 APK，以及在 macOS 运行器上构建的 ad-hoc/自签名 iOS IPA。iOS 应用是手动旁加载/重签的仅界面构建，没有隧道引擎；Android APK 包含 VpnService 数据面客户端。
- 校验和、供 Linux Rollout 使用的带签名发布清单，以及由发布工具组装的安装程序。

对于标签推送，工作流会发布带有产物与校验和的 GitHub Release。产品没有内置更新源或自动安装程序衔接，因此产物由运维人员校验并安装。CLI 的 `update check`/`update download` 只做校验与暂存；运维人员可以显式固定发布公钥与密钥 ID，默认则使用内置演示密钥。切勿把签名密钥存入仓库；更新源签名与制品签名使用运维人员持有的私钥，而公钥或信任锚必须由用户提供。更新与 Rollout 的运维侧内容见[运维与故障排查](operations.md)。

发布工具是 `scripts/release/` 下的 Python 加上 `packaging/` 下的 PowerShell/shell 打包脚本。`scripts/release/selftest.py` 在没有私钥的情况下演练归档布局、签名/校验辅助逻辑、更新源、清单逻辑与各平台安装程序。当前宿主机无法运行的平台测试会明确列为 `SKIP`；在必须执行全部用例的 CI 或其他环境中请使用 `--require-complete`。修改打包时，请更新这些测试并运行 `scripts/ci/check-package.py` 与 `scripts/ci/check-release.py`。`data/rule-data/` 下的规则数据集是生成的产物，带有记录在 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md) 中的清单、校验和与归属说明；用 `scripts/data/fetch_rule_data.py` 重新生成，并在再分发前审查许可条款。运行时不会下载规则数据。

## 参与贡献

欢迎提交带对应测试与双语文档更新的聚焦改动。遵循仓库的 C# 约定（启用可空引用类型、警告视为错误、确定性构建）。不要提交构建产物、本地配置档案、服务端配置、分享 URI、二维码图片、密码或签名密钥。如果某种行为只存在于库或测试工具中，请明确说明，而不是把它描述为发布数据通路的一部分。依赖或数据集变化时请更新第三方声明；报告漏洞时请牢记[安全策略](security.md)。本项目采用 AGPL-3.0-only 许可；参见 [LICENSE](../../LICENSE) 与 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)。
