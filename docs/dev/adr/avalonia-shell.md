# ADR：M0 Avalonia 12 客户端外壳

| 项 | 内容 |
| --- | --- |
| 状态 | **M0 采纳 Avalonia 12.2.2 外壳架构；桌面三端发布与短时存活冒烟（`cd7408d`）及 Android CI 调试签名 APK/模拟器启动（`160c06c`）已通过；UI G0 仍为部分通过（无桌面 CI 启动耗时，Android 仅壳层）**。v19 未新增 UI 功能，仍为桌面/Android CoreCLR 外壳证据；AWS-LC 的 Android 库仅编译、未打包/加载，当前本地全量 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success。 |
| 日期 | 2026-12-24（v19 更新状态；Android 启动证据为 v10） |
| 关联 | [PLAN](../../PLAN.md) §5.1、§5.3、§5.7、§9、§10.2；[运行时形态 ADR](runtime-form.md)；[原生 AEAD 矩阵](native-aead-matrix.md)；[M0 报告](../m0-report.md)；[M0 Desktop Shell 工作流](../../../.github/workflows/m0-desktop.yml)；[M0 Android Shell 工作流](../../../.github/workflows/m0-android.yml)；[Android 摘要](../evidence/android-shell-160c06c/summary.md) |

## 1. 决策

1. **采用 Avalonia 12.2.2 + C# 15 / .NET 11 的单一共享客户端外壳项目** `src/TsubasaSharp.App.Avalonia`。四个 Avalonia 包（`Avalonia`、`Avalonia.Desktop`、`Avalonia.Themes.Fluent`、`Avalonia.Fonts.Inter`）集中固定为 12.2.2；`net11.0`、`LangVersion 15.0` 来自 `Directory.Build.props`；项目启用 `AvaloniaUseCompiledBindingsByDefault=true`，使用 FluentTheme 与自定义 `Theme.axaml` 的 Light/Dark 资源。桌面入口仍为单窗口（`IClassicDesktopStyleApplicationLifetime`）；v10 已补 Android 目标/入口（`net11.0-android37.0`）并在 CI 模拟器启动，移动端只是壳层切片（§2）。
2. **M0 的导航、主题与状态外壳在本地完成，不依赖后端。** 主窗口默认 1200×800（最小 380×620）；宽度 ≥820 时显示 236 px 侧栏，<820 时隐藏侧栏并显示底部标签栏。五个页面为 仪表盘/节点/连接/日志/设置；切换由 code-behind 的 `ShowPage` 完成，设置 `PageTitle`、切换面板可见性与选中样式。
3. **主题与本地持久化。** 设置页提供“浅色/深色/跟随系统”，标题区有快速切换按钮（在浅色与深色之间切换）；默认浅色，用户选择立即应用并尽力写入 `%LOCALAPPDATA%\TsubasaSharp\shell-theme.txt`，启动时读取；文件 I/O 的 `IOException`/`UnauthorizedAccessException` 被捕获，不影响外壳打开。“跟随系统”映射为 `ThemeVariant.Default`。
4. **诚实状态：不伪造已连接状态。** M0 没有内核、守护进程、系统代理或 TUN，故标题区状态显示“未连接”，仪表盘卡片为“未启动 / — / 实验中”，节点、连接、日志为空状态卡片，“导入配置 · M1”禁用，设置页版本卡显示 `0.1.0-m0`；页面明示“不伪造已连接状态”。这些是外壳占位，不是引擎/控制面状态。
5. **M0 仅在 CoreCLR Release 下实测。** 运行时形态见 [运行时形态 ADR](runtime-form.md)；本 ADR 不证明 Avalonia 在 NativeAOT 下可用。Windows x64、Linux x64、macOS arm64 已有 self-contained CoreCLR 发布与短时启动存活冒烟证据；Android 已有 CI 调试签名 CoreCLR APK 的模拟器冷启动/短时存活证据（§2，仅壳层）。仍无 NativeAOT 外壳证据，架构采纳不等于 UI G0 门禁全部通过。

## 2. 证据

| 项目 | 结果与证据 |
| --- | --- |
| 依赖与项目设置 | [Directory.Packages.props](../../../Directory.Packages.props) 将 Avalonia、Avalonia.Desktop、Avalonia.Themes.Fluent、Avalonia.Fonts.Inter 全部固定为 12.2.2；[App.Avalonia.csproj](../../../src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj) 设 `AvaloniaUseCompiledBindingsByDefault=true`；[Directory.Build.props](../../../Directory.Build.props) 设 `net11.0`、`LangVersion 15.0`、`TreatWarningsAsErrors=true`。 |
| Release 构建 | `TsubasaSharp.App.Avalonia` 本地 Release 编译通过：0 warnings / 0 errors（复现命令见 §5）；CI run 51465829515 的 `windows-latest` 与 `ubuntu-latest` 全解决方案 Release 构建也成功。 |
| 首次启动实测 | 以 `dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll` 启动，主窗口标题为 `Tsubasa-Sharp`，`startupMs=3882`，工作集约 162 MB。启动记录见 `shell-launch.txt`（`pid=26804 hwnd=56033752 title=Tsubasa-Sharp startupMs=3882`）。**这是单次探索性测量，不是重复统计或性能门禁，不能外推到其他平台/运行形态。** |
| 导航与响应式布局 | [MainWindow.axaml](../../../src/TsubasaSharp.App.Avalonia/MainWindow.axaml) 定义 `Nav0`–`Nav4`（仪表盘/节点/连接/日志/设置）、`Tab0`–`Tab4`、`DashboardPanel`/`PlaceholderPanel`/`SettingsPanel`；[MainWindow.axaml.cs](../../../src/TsubasaSharp.App.Avalonia/MainWindow.axaml.cs) 的 `ShowPage` 更新标题与面板，`ApplyResponsiveLayout` 在宽度 <820 时收侧栏、显示底部标签栏并重排卡片。 |
| 主题与持久化 | [MainWindow.axaml](../../../src/TsubasaSharp.App.Avalonia/MainWindow.axaml) 有 `ThemeLightButton`/`ThemeDarkButton`/`ThemeSystemButton` 与 `QuickThemeButton`；`LoadThemePreference`/`SaveThemePreference` 读写 `LocalApplicationData/TsubasaSharp/shell-theme.txt`；[Theme.axaml](../../../src/TsubasaSharp.App.Avalonia/Styles/Theme.axaml) 定义 Light/Dark 两套 `ThemeDictionaries` 与按钮/卡片样式；[App.axaml](../../../src/TsubasaSharp.App.Avalonia/App.axaml) 引入 `FluentTheme` 与自定义样式。 |
| 诚实状态与占位 | [MainWindow.axaml](../../../src/TsubasaSharp.App.Avalonia/MainWindow.axaml) 中标题区状态为“未连接”，仪表盘三项为“未启动 / — / 实验中”，含“还没有隧道配置”等空状态与“不伪造已连接状态”说明；设置页版本卡为 `0.1.0-m0`、“Avalonia 12.2.2 · C# 15 · .NET 11”。 |
| 无障碍树冒烟 | 通过无障碍树验证了主题切换与 `Nav4` → 设置后 `PageTitle` 的更新。**截图捕获失败（`WINDOW_CHANGED`），因此没有截图**；视觉外观没有截图级验收证据，不声称已完成像素/视觉验收。 |
| CI | GitHub Actions CI run **51465829515**（push `4dd9191`，commit `4dd91911f4808bffed8b0a68f041c8d4fbfd623e`）已成功：`windows-latest` 与 `ubuntu-latest` 两个 job 均完成 restore、全解决方案 Release 构建与 Crypto 测试；证据见 [ci-4dd9191.json](../evidence/ci-4dd9191.json)，工作流见 [.github/workflows/ci.yml](../../../.github/workflows/ci.yml)。**它不启动 GUI、不测量 TUN/性能，不能作为任何平台 GUI 启动已通过的证据。** |
| M0 桌面发布与启动冒烟 | [M0 Desktop Shell run 51472938264](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51472938264)（push `cd7408d`，commit `cd7408d1b822751db8d356a057e820eec4cdada4`，2026-12-24T00:26:18Z–00:27:41Z）**success**：Windows x64、Linux x64、macOS arm64 三个 job 全部 success；每端完成 restore → Release self-contained CoreCLR publish → 打包 → 短时（最多 8 s）启动存活冒烟 → artifact 上传。证据：[desktop-ci-51472938264.json](../evidence/desktop-ci-51472938264.json)、[.github/workflows/m0-desktop.yml](../../../.github/workflows/m0-desktop.yml)。**仅证明发布与短时启动存活，不是启动耗时、交互或视觉验收；不包含 Android。** |
| M0 Android 壳层启动 | [M0 Android Shell run 51611425589](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51611425589)（push `160c06c`）**success**：Release `net11.0-android37.0`，APK 28,601,668 B，SHA-256 `2e8b30a8…1f37`（调试签名，CI 产物）；含 arm64-v8a/x86_64 `libcoreclr`。API 36 Android 16 x86_64 KVM 模拟器 `adb install` 后冷启动：`TotalTime=7914 ms`、`WaitTime=7960 ms`；8 s 后 pid 2147 存活且 `topResumed`，无该包 FATAL，截图为真实仪表盘。证据：[summary.md](../evidence/android-shell-160c06c/summary.md)、[run.json](../evidence/android-shell-160c06c/run.json)、[screenshot.png](../evidence/android-shell-160c06c/emulator/screenshot.png)、[m0-android.yml](../../../.github/workflows/m0-android.yml)。**仅 CI 调试签名/模拟器，无真机、发布签名/AAB、交互导航、主题切换/后台恢复/性能/数据面 smoke；8 s 存活不等于 UI 自动化。** |

桌面 CI 发布与冒烟证据（run 51472938264；SDK 11.0.101；Release；`runtime=CoreCLR self-contained (NativeAOT not used)`）：

| 平台 / RID | runner | 发布文件数 / 解包字节 | 包（字节） | 包 SHA-256 | `smoke-status.txt` |
| --- | --- | ---: | --- | --- | --- |
| Windows x64 / `win-x64` | `Windows-X64` | 232 / 222,495,892 | `TsubasaSharp.App.Avalonia-win-x64.zip`（79,352,689） | `b461c2753eaef4352e89e535d01921d5e815b46b86eeeac7549ad310c227aaff` | `PASS: process alive; pid=1524; mainWindowTitle=Tsubasa-Sharp` |
| Linux x64 / `linux-x64` | `Linux-X64` | 230 / 109,678,825 | `TsubasaSharp.App.Avalonia-linux-x64.tar.gz`（46,913,081） | `a502b67a95ffaff21015ac05dcb4eb502a3c04fa82aeb4df1cdd3590f664aa5c` | `PASS: process alive after 8s under xvfb-run; pid=3120` |
| macOS arm64 / `osx-arm64` | `macOS-ARM64` | 230 / 121,517,448 | `TsubasaSharp.App.Avalonia-osx-arm64.tar.gz`（46,787,523） | `6be05348b6289cf6f949fa811183ea924f173ff48aaae1345fce87361ed7265c` | `PASS: process alive after 8s (pid=1686; windowed launch from the runner session)` |

三个 artifact 为 `m0-avalonia-desktop-windows-x64`、`m0-avalonia-desktop-linux-x64`、`m0-avalonia-desktop-macos-arm64`，各含对应包、`build-info.txt`、`dotnet-info.txt`、`smoke-status.txt` 与 `smoke.out.log`/`smoke.err.log`（成功时日志为空）；工作流 artifact 保留 7 天，本轮下载件在本地 `artifacts/m0-desktop-gh/`（被忽略，不入库）。包体积与 SHA-256 已对下载件复核一致；`build-info.txt` 的 runner 依次为 `Windows-X64`、`Linux-X64`、`macOS-ARM64`。

**短时存活冒烟的限制：** 它只检查进程在启动后短时仍存活：Windows 最多轮询 8 s（每 250 ms 检查提前退出并读取主窗口标题；本次读到标题即 PASS，未保证等到整 8 s），Linux/macOS 等待 8 s 后确认存活。它不测启动耗时，也不证明页面可交互或渲染/视觉正确。CI 未采集启动时间；桌面端唯一启动耗时仍是上表 Windows x64 本地单次探索性 `3882 ms`，不能外推为稳定统计或其他平台数据。Linux 的 Xvfb 与 macOS 的 runner 图形会话也不能替代真实桌面用户环境的兼容性验证。

平台覆盖：

| 平台 / RID | 本次实际执行 | 结论与待补前置 |
| --- | --- | --- |
| Windows x64 | 本地 CoreCLR Release 构建、启动、无障碍树冒烟；CI 51465829515 构建/测试；M0 桌面 CI 51472938264 发布 `win-x64` + 短时冒烟 PASS（主窗口标题 `Tsubasa-Sharp`） | **已发布并启动存活**；本地仅一次探索性启动耗时 3882 ms；无截图/像素验收，启动耗时未在 CI 采集。 |
| Linux x64 | M0 桌面 CI 51472938264：`linux-x64` Release self-contained 发布 + Xvfb 下 8 s 冒烟 PASS（pid=3120）；CI 51465829515 构建/测试成功 | **已发布并启动存活（Xvfb）**；无启动耗时、交互或视觉证据；Xvfb 不等同真实桌面环境，NativeAOT/PLAN §5.3 的 AOT 链未验证。 |
| macOS arm64 | M0 桌面 CI 51472938264：`osx-arm64` Release self-contained 发布 + runner 图形会话窗口启动 8 s 冒烟 PASS（pid=1686） | **已发布并启动存活（runner 会话）**；无启动耗时、交互或视觉证据；不等同终端用户安装环境，NativeAOT 未验证。 |
| Android | M0 Android CI 51611425589（`160c06c`）：Release `net11.0-android37.0` 调试签名 APK 28,601,668 B（`2e8b30a8…1f37`；arm64-v8a+x86_64 `libcoreclr`）在 API 36 Android 16 x86_64 KVM 模拟器 `adb install`/冷启动；8 s 后 pid 2147 存活、`topResumed`、无该包 FATAL，真实仪表盘截图（[summary.md](../evidence/android-shell-160c06c/summary.md)） | **已构建并启动（部分通过）**：仅 CI 调试签名/模拟器/单次冷启动；无实体 arm64 真机、发布签名/AAB、交互导航/主题/性能/后台恢复或数据面 smoke，不声称 UI 全验收。本地无 Android 环境，复现由 CI 完成。 |
| iOS | 未构建、未启动 | **未验证**；属 PLAN §9 的 M9/v1.1，不阻塞 v1.0，但本会话无证据。 |

## 3. 未通过的 G0 项与后续

PLAN §5.7 的 G0 要求“桌面三端与 Android 均能发布并启动 Avalonia 12 外壳（Android 用模拟器或真机）；记录启动时间、包体与所需 runtime”。run 51472938264 已补齐**桌面三端**的 CoreCLR self-contained 发布、包体/runtime 记录与短时存活冒烟；run 51611425589 进一步构建 Android Release 调试签名 APK，并在 API 36 x86_64 模拟器安装、冷启动（`TotalTime=7914 ms`、`WaitTime=7960 ms`）且 8 s 后存活/前台、截图真实渲染。**但 UI G0 仍未全部通过**：桌面 CI 只做短时（最多 8 s）存活检查，未采集启动耗时（Linux/macOS 无耗时数据，Windows 只有本地单次探索性 3882 ms），也无交互/截图级视觉验收；Android 只有一次 CI 调试签名模拟器冷启动/8 s 存活与单张截图，没有桌面/Android 的 CI 启动耗时统计、完整交互或数据面 smoke，且非真机/发布签名。因此准确表述是“**桌面发布与短时存活冒烟（cd7408d）+ Android CI 模拟器启动（160c06c）已通过，UI G0 部分通过、未全验收**”。连同产品服务/TUN 集成的 AOT 缺口（独立 CLI 的 NativeAOT 冒烟已覆盖 M3/M4 回环，见 [运行时形态 ADR](runtime-form.md) 与 [M2 报告](../m2-report.md) §3.4）以及 G0 的其他数据面/TUN/热路径项，M0 不能宣称 G0 全过。

后续步骤：

1. **Android（已解除构建/启动阻塞，仍未全验收）：** 在真机 arm64 验证发布签名/AAB 与启动；补交互导航、主题切换、后台/恢复、生命周期与性能测量；接入数据面后再做端到端 smoke。不得用模拟器单次启动外推真机，也不得用桌面结果替代移动端。
2. **启动耗时：** 在桌面三端加入有界的启动耗时采集（或在目标机复测并保存原始记录）；在拿到数据前不将任何启动时间写成性能结论；在 Windows x64 重复启动与工作集采样，替代单次探索性数字。Android 的 7914/7960 ms 仅是本次 CI 模拟器单次 COLD 样本，不是多轮统计。
3. **交互与视觉：** 为桌面三端补充页面交互/截图级或视觉验收；Android 只有单张仪表盘截图，不能替代完整 UI/UX 验收；当前 Xvfb 与 runner 会话仅支持存活冒烟。
4. **NativeAOT / 最终形态：** 若后续选择 AOT 客户端，按 PLAN §5.3/§5.7 在目标平台验证 Avalonia 在 NativeAOT 下的发布、渲染、字体与本地化；本 ADR 仅覆盖 CoreCLR 外壳，不证明 NativeAOT。
5. 保留构建/测试 CI run 51465829515、桌面冒烟 CI run 51472938264、Android CI run 51611425589 的证据；不得用只做构建/测试的 run 51465829515 替代 GUI 启动证据，也不得把短时存活冒烟写成启动耗时或完整 UI 验收，亦不得把 Android 证据外推为真机/发布签名/数据面通过。

## 4. 后果

- **已获得：** M0 有可启动的 C#/Avalonia 12 外壳，验证了导航、响应式布局、主题切换与本地偏好持久化；视觉令牌与页面结构为 M6 的共享界面打底；无 JS/WebView 运行时。CI run 51472938264 证明桌面三端（Windows x64、Linux x64、macOS arm64）能用 .NET 11 SDK/CoreCLR self-contained 发布，并产出包体/runtime 记录与短时存活冒烟；CI run 51611425589 证明 Android 目标可构建调试签名 CoreCLR APK 并在模拟器冷启动/短时存活。
- **边界与代价：** 当前只有 code-behind 与本地状态，无 ViewModel/绑定驱动层（虽然已启用 compiled bindings 默认设置）、无引擎接入、无中英切换（页面注明 M1 接入）；主题偏好是 `%LOCALAPPDATA%` 下的普通文本文件，写入为 best-effort；`导入配置` 禁用。
- **风险：** 桌面三端目前仅有 CoreCLR self-contained 发布与短时（最多 8 s）进程存活证据（Linux 在 Xvfb 下，macOS 在 runner 图形会话中）；这不等于真实用户桌面环境、启动耗时、交互或截图级视觉验收。CI 未采集启动耗时，Windows 本地单次 3882 ms 仅为探索性数据；Android 仅有 CI 调试签名模拟器单次冷启动/8 s 存活/单张真实仪表盘截图，无真机、发布签名、交互/主题/性能/后台恢复或数据面 smoke，移动生命周期与 NativeAOT 兼容性均不能承诺 known-good。
- **门禁：** G0 的 UI 门禁（桌面三端+Android+启动时间/包体/runtime 记录）仍未全部通过：桌面三端及 Android 的 CoreCLR 壳层构建/启动证据已补齐，但桌面启动时间未在 CI 采集、Android 仅单次模拟器壳层样本且缺数据面 smoke。G14（UI/UX 与移动生命周期）同样仍未通过；在补证前保持“跨平台未全部验收”。不得把本 ADR 的“桌面三端冒烟 + Android 壳层启动通过”写成“G0 已通过”。

## 5. 复现

在仓库根目录（Windows x64，本地已实测；桌面 CI 同款 Release 发布与冒烟由 `M0 Desktop Shell` 工作流执行）：

```powershell
# 仅外壳 Release 构建
dotnet build src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj -c Release --nologo

# 以 CoreCLR 启动（实测命令）
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll

# 全解决方案 Release 构建（CI 同款核心步骤）
dotnet build TsubasaSharp.slnx -c Release --nologo
```

桌面 CI 复现（run 51472938264）：将触发路径中的改动推到 `main`，或在 GitHub Actions 页面手动运行 `M0 Desktop Shell`（已配置认证的 `gh` 可执行 `gh workflow run m0-desktop.yml --ref main -R Aloento/Tsubasa-Sharp`，会新建一次 run）；完成后下载 `m0-avalonia-desktop-{windows-x64,linux-x64,macos-arm64}` artifacts。每端执行短时（最多 8 s）存活冒烟，步骤见 [.github/workflows/m0-desktop.yml](../../../.github/workflows/m0-desktop.yml)。

其他桌面平台（本机未执行本地 GUI 启动；CI run 51472938264 已执行发布与短时（最多 8 s）存活冒烟）：Linux 需要 .NET 11 SDK、Xvfb/X11 运行库，macOS 需要 .NET 11 SDK 与图形窗口会话；执行同款 Release self-contained publish 后启动 apphost。Android 已由 [M0 Android Shell](../../../.github/workflows/m0-android.yml) 在 ubuntu-latest 的 .NET 11 Android workload/OpenJDK 21 环境构建并运行模拟器（run 51611425589；详情见 §2 与 [摘要](../evidence/android-shell-160c06c/summary.md)）：可执行 `gh workflow run m0-android.yml --ref main -f emulator_smoke=true`。CI 调试签名只用于验证构建/启动，不是发布签名产物；真机与完整交互验收仍待补。所需前置与构建矩阵见 [PLAN](../../PLAN.md) §5.3、§5.7。主题文件位置随当前用户：`%LOCALAPPDATA%\TsubasaSharp\shell-theme.txt`。
