# Android 外壳：本地验证与 CI 工作流证据（HEAD bbf5198）

日期：2026-12-24。基线提交：`bbf5198`（本目录与所列改动均为未提交工作区变更）。

> **结论边界**：本机已完成 Android 入口代码、条件 TFM、CI 工作流、静态检查、桌面 Release 构建/发布/8 秒启动冒烟。
> **Android workload 安装、Android 目标还原/编译、APK 产物、包清单与模拟器冒烟都没有在本机或 GitHub Actions 上实际执行过**；
> 本机没有 Android workload/SDK/JDK 和管理员权限。必须由 lead 提交并推送（或 `gh workflow run`）后，根据首次 CI 的真实日志/产物补充证据。
> 因此可以冻结供 lead 提交，但不能对外声称“Android 已构建/已通过”。

## 1. 写入范围

- 新增 [.github/workflows/m0-android.yml](../../../../.github/workflows/m0-android.yml)：`workflow_dispatch`（`emulator_smoke` 布尔输入，默认 `true`）+ push `main` 的路径触发（workflow 自身、`Directory.Build.props`、`Directory.Packages.props`、`global.json`、`src/TsubasaSharp.App.Avalonia/**`）；两个 job 均为 `ubuntu-latest`、`timeout-minutes: 20`。
  - `build-apk`：setup-dotnet 按 `global.json`、Temurin JDK 21、预检、`dotnet workload install android`（步骤超时 10 分钟）、安装 Android SDK 包（步骤超时 6 分钟）、restore/publish `net11.0-android37.0` Release，收集 `*-Signed.apk`、SHA-256、字节数、`unzip -l`、`aapt2 dump badging/xmltree`、runtime 库条目；上传 `m0-avalonia-android-apk`（`if: always()`）。
  - `emulator-smoke`：下载 APK artifact，安装 emulator 与 `system-images;android-36.1;google_apis;x86_64`（步骤超时 8 分钟），启用 KVM udev 规则，无头启动模拟器（最多 300 秒等 `sys.boot_completed=1`），选含 `lib/x86_64/` 的 APK，`adb install`、`am start -W`，8 秒后检查进程存活、resumed activity、无 `FATAL EXCEPTION`（匹配该包名）；采集 logcat、dumpsys、exit-info、截图、UI dump；上传 `m0-avalonia-android-emulator`（`if: always()`）。
  - 模拟器 job 在 `workflow_dispatch` 且 `emulator_smoke == false` 时跳过；push 时运行。
- [TsubasaSharp.App.Avalonia.csproj](../../../../src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj)：保持默认 `net11.0` 桌面 `WinExe`；仅当 `TargetFramework` 含 `-android` 时切换 `Exe`、条件引用 `Avalonia.Android`（`VersionOverride="12.2.2"`，不改中央包管理）、设置 `SupportedOSPlatformVersion=31.0`、ApplicationId、AndroidManifest、`RuntimeIdentifiers=android-arm64;android-x64`、条件移除 `Program.cs` 并包含 `Platforms/Android/**/*.cs` 与 AndroidResource。
- [App.axaml.cs](../../../../src/TsubasaSharp.App.Avalonia/App.axaml.cs)：桌面走 `IClassicDesktopStyleApplicationLifetime`；Android/单视图走 `IActivityApplicationLifetime.MainViewFactory` 与 `ISingleViewApplicationLifetime.MainView`，均创建 `MainShellView`。
- [MainShellView.axaml](../../../../src/TsubasaSharp.App.Avalonia/MainShellView.axaml) / [MainShellView.axaml.cs](../../../../src/TsubasaSharp.App.Avalonia/MainShellView.axaml.cs)（新）：原 `MainWindow` 的界面与交互逻辑原样移到 `UserControl`；[MainWindow.axaml](../../../../src/TsubasaSharp.App.Avalonia/MainWindow.axaml) / [MainWindow.axaml.cs](../../../../src/TsubasaSharp.App.Avalonia/MainWindow.axaml.cs) 仅保留桌面 `Window` 外壳；[Theme.axaml](../../../../src/TsubasaSharp.App.Avalonia/Styles/Theme.axaml) 的 `.shell` 选择器改为可在 `TemplatedControl` 上应用（`x:SetterTargetType="TemplatedControl"`）。
- `src/TsubasaSharp.App.Avalonia/Platforms/Android/`（新）：[MainActivity.cs](../../../../src/TsubasaSharp.App.Avalonia/Platforms/Android/MainActivity.cs)、[AndroidApplication.cs](../../../../src/TsubasaSharp.App.Avalonia/Platforms/Android/AndroidApplication.cs)、[AndroidManifest.xml](../../../../src/TsubasaSharp.App.Avalonia/Platforms/Android/AndroidManifest.xml)，以及 `Resources/values/styles.xml`、`Resources/values/colors.xml`、`Resources/values-night/colors.xml`、`Resources/drawable/icon.xml`。
- 本文件。未改动 `m0-desktop.yml`、`m1-cli-nativeaot.yml`、解决方案、中央 props、`docs/PLAN.md`、`README.md`、任何 `docs/dev/*report*.md`，未 commit/push。

## 2. Avalonia 12.2.2 / .NET Android 要求的研究结论

- 仓库中央版本是 Avalonia 12.2.2，`Directory.Packages.props` 没有 `Avalonia.Android` 项。NuGet 上 `Avalonia.Android` 12.2.2 存在（本地已下载 nupkg：122,861 字节）；包内只有一个目标框架 `lib/net10.0-android36.0/Avalonia.Android.dll`，nuspec 依赖组为 `net10.0-android36.0`，依赖 `Xamarin.AndroidX.AppCompat 1.7.1.3`、`Xamarin.AndroidX.DocumentFile 1.1.0.3`、`Xamarin.AndroidX.Window 1.5.1.2`、`Avalonia`/`Avalonia.HarfBuzz`/`Avalonia.Skia` 12.2.2。`net11.0-android37.0` 是较高的 Android 平台版本，按 NuGet 兼容规则可使用该 `net10.0-android36.0` 资产；实际还原仍待 CI 验证。来源：[NuGet Avalonia.Android 12.2.2](https://www.nuget.org/packages/Avalonia.Android/12.2.2)。
- Avalonia 官方 tag `12.2.2`（commit `544998eebf83ef4682b3201b40118a5554f9a69d`）的 Android 样例确认当前入口形态：`MainActivity : AvaloniaMainActivity`（非泛型）、`[Application] class Application : AvaloniaAndroidApplication<App>` 并重写 `CustomizeAppBuilder(AppBuilder)`；Activity 使用 `Theme.AppCompat.DayNight.NoActionBar` 主题，因为 `AvaloniaActivity` 派生自 AndroidX AppCompat。我们的 `MainActivity`/`AndroidApplication`/`styles.xml` 与此一致。来源：[ControlCatalog.Android/MainActivity.cs](https://github.com/AvaloniaUI/Avalonia/blob/12.2.2/samples/ControlCatalog.Android/MainActivity.cs)、[Application.cs](https://github.com/AvaloniaUI/Avalonia/blob/12.2.2/samples/ControlCatalog.Android/Application.cs)。
- 官方单项目 Android 沙盒 manifest 写了 `android:name=".Application"`；我们只标了 `[Application]` 而未写 `android:name`。dotnet/android 的 `ManifestDocument.CreateApplicationElement` 会把 `[Application]` 特性生成的属性并入 `<application>`（因此会得到应用类名）；该细节仍以首次 CI 的 `apk-manifest.txt` 为准。参考：[dotnet/android ManifestDocument.cs](https://github.com/dotnet/android/blob/be816b3c/src/Xamarin.Android.Build.Tasks/Utilities/ManifestDocument.cs)。
- 本机 `global.json` 为 .NET SDK `11.0.101`（rollForward latestFeature）。本机 `dotnet workload search android` 列出 `android`；`dotnet workload install android --print-download-link-only` 解析到 workload set manifests（Android `37.2.65` / net10 SDK `36.1.135`）和 packs。本机 `WorkloadDependencies.json` 给出的要求包括 JDK `[21.0,26.0)`（建议 21.0.9）、`build-tools;37.0.0`、`cmdline-tools;21.0`、`platforms;android-37.0`、`platform-tools`（建议 37.0.1），可选 emulator `37.1.11` 与 `system-images;android-36.1;google_apis;x86_64`。本机没有安装这些 workload/组件，也没有 JDK，所以没有在本地真正构建 Android。
- GitHub 官方 2024-04-02 changelog 宣布 2-vCPU GitHub-hosted Linux runner 可用硬件加速 Android 虚拟化；ReactiveCircus 的 `android-emulator-runner` README 说明 ubuntu runner 上需要先启用 KVM 权限（写入 `99-kvm4all.rules` 并 reload/trigger udev）。工作流已包含 `Enable KVM access` 步骤，并在启动前硬性检查 `/dev/kvm` 可读写；若 runner 不提供 KVM 或权限设置失败，会明确失败并保留 `emulator-preflight.txt`。来源：[GitHub changelog](https://github.blog/changelog/2024-04-02-github-actions-hardware-accelerated-android-virtualization-now-available/)、[ReactiveCircus README](https://github.com/ReactiveCircus/android-emulator-runner#running-hardware-accelerated-emulators-on-linux-runners)。

## 3. 本地实测结果（均在本机产生）

环境：Windows 10 x64，`%USERPROFILE%/.dotnet/dotnet.exe`，`DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`、`DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1`。

| 检查 | 命令 / 方式 | 真实结果 |
| --- | --- | --- |
| 编辑前桌面 Release 基线 | `dotnet build src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj -c Release --nologo` | 通过：0 警告 0 错误（5.49s） |
| 桌面重构后构建 | 同上 | 首次失败：`AVLN2200: Can not find parent Style Selector or ControlTemplate TargetType...`（`Theme.axaml`）；改用 `.shell` + `x:SetterTargetType="TemplatedControl"` 后通过：0 警告 0 错误（3.12s） |
| 全解决方案 Release | `dotnet build TsubasaSharp.slnx -c Release --nologo` | 通过：0 警告 0 错误（2.03s，14 个项目）；当时工作区包含其他 agent 的未提交并行改动 |
| 桌面 win-x64 发布 | `dotnet publish src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj -c Release -r win-x64 --self-contained true -o artifacts/probe/android-shell/desktop-publish-win-x64 --nologo` | 通过：exit 0；日志末行 `PUBLISH_EXIT=0` |
| 桌面 8 秒启动冒烟 | `artifacts/probe/android-shell/desktop-smoke.ps1`（Start-Process + 8 秒存活/窗口标题检测 + finally 停止进程） | 通过：`PASS: process alive; pid=29144; mainWindowTitle=Tsubasa-Sharp`；stdout/stderr 日志均为 0 字节 |
| 默认目标评估 | `dotnet msbuild ... -getProperty / -getItem`（结果存 `artifacts/probe/android-shell/msbuild-desktop.json`） | `TargetFramework=net11.0`、`IsAndroidTarget=false`、`OutputType=WinExe`、`BuiltInComInteropSupport=true`；引用 Avalonia/Desktop/Themes.Fluent/Fonts.Inter，无 Avalonia.Android |
| Android 目标评估 | 同上加 `-p:TargetFramework=net11.0-android37.0`（结果存 `artifacts/probe/android-shell/msbuild-android.json`） | `IsAndroidTarget=true`、`OutputType=Exe`、`TargetPlatformIdentifier=android`、`TargetPlatformVersion=37.0`、`AndroidPackageFormat=apk`、`ApplicationId=io.github.aloento.tsubasharp`、`SupportedOSPlatformVersion=31.0`；引用 `Avalonia.Android` VersionOverride 12.2.2，不含 Avalonia.Desktop；Compile 含 `Platforms/Android` 的 `MainActivity.cs`/`AndroidApplication.cs`、排除 `Program.cs`；AndroidResource 4 项带 `Link=Resources/...` |
| 工作流 YAML | PyYAML 6.0.3 解析并断言 job 超时 | `YAML_PARSE_OK jobs=[('build-apk', 20, 10), ('emulator-smoke', 20, 6)] run_blocks=9`（括号内为 job 名、超时分钟、步骤数）；workflow SHA-256 `7539a057b688decc1ba853795532a37df9c1b354f3d797e280a65d6a70ef78c7`（17,465 字节） |
| actionlint | `actionlint -no-color -shellcheck "" .github/workflows/m0-android.yml`（actionlint 1.7.12） | exit 0，无诊断（`artifacts/probe/android-shell/actionlint.txt`） |
| shellcheck | `shellcheck -s bash -x <9 个 run 块>.sh`（shellcheck 0.12.0；从 YAML 提取为 LF 临时文件） | 9/9 exit 0，0 项（`artifacts/probe/android-shell/shellcheck.txt`） |
| Android XML 资源 | Python `xml.etree.ElementTree.parse` 解析 manifest 与 4 个资源 XML | 5/5 解析通过 |
| 空白/补丁检查 | `git diff --check` | exit 0 |

静态检查说明：actionlint 自带的 shellcheck 集成在本 Windows 环境调用 shellcheck 子进程时不返回（即使关闭 stdin/加超时也不行），所以 actionlint 用 `-shellcheck ""` 单独校验 workflow 语法，再对从 YAML 实际抽出的 9 个 bash `run` 块直接运行 shellcheck；两者均为 0 问题。之前发现的 `ls`（SC2012）和 pipefail 下 `grep -q` 竞态（SC2337）已修正。本任务没有新增 `.ps1` 脚本，PowerShell AST 检查不适用。

### 尚未执行（未验证）

- `dotnet workload install android`、Android SDK 包安装、`dotnet restore -p:TargetFramework=net11.0-android37.0`、`dotnet publish -c Release -f net11.0-android37.0` —— **均未在本地或 CI 执行**。
- 未产生 APK/AAB；没有产物大小、APK SHA-256、APK 内文件清单、badging 或打包后的 manifest 数据。
- 未启动过 Android 模拟器，没有 `smoke-status.txt`、截图、logcat 或 UI dump。
- 未运行 `m0-desktop.yml` 的三个 RID 矩阵（只本地验证了 win-x64 发布 + 8 秒启动；默认构建与全解决方案构建通过）。

## 4. 已知缺陷 / 风险（冻结时请保留说明）

1. **Android 路径从未编译过**。首次 CI 最可能暴露的问题在：.NET 11 android workload 的安装/目标框架 `net11.0-android37.0` 与本地解析的 workload manifest 是否一致、SDK 包名/版本是否可从 `sdkmanager` 安装、Avalonia.Android 的 `net10.0-android36.0` 资产与 TFM 的 NuGet 兼容性、Android 资源 Link/manifest/入口类的编译或运行时问题。这些都必须由首次 CI 日志确认。
2. 模拟器 job 依赖 GitHub-hosted `ubuntu-latest` 提供 `/dev/kvm` 与 udev/sudo；已按公开资料加入启用步骤，但**未在 CI 验证**。若 runner 不支持或 KVM 权限步骤无效，会停在明确的 preflight 失败并保存证据；可在 `workflow_dispatch` 传 `emulator_smoke=false` 先孤立验证 APK 构建。
3. CI 产物使用 Android debug keystore 签名，仅用于验证，不能当生产签名；`workflow` 也不做 release keystore 注入。
4. 应用图标是简单矢量 drawable（非自适应图标），没有自定义 Android 12+ 启动画面库/主题；这是最小 G0 外壳，不是产品化打磨。
5. 模拟器冒烟只检查 `am start -W` 返回 `Status: ok`、8 秒后进程存活、前台 resumed activity 包含该包名、logcat 中没有匹配该进程的 `FATAL EXCEPTION`；**不做界面内容的自动断言**，截图需人工复核。
6. `build-apk` 会产生多少 APK（每个 ABI 独立签名 APK，还是单一 universal APK）以 CI 的 `apk-listing.txt` / `build-info.txt` 为准；工作流会收集所有 `*-Signed.apk` 并逐个记录 hash/badging。
7. 当时 `git status` 中还有多个其他 agent 并行改动（Cli、UdpIoBench、m1-cli-nativeaot.yml 等）；本报告只声明上面“写入范围”内文件的改动，未触碰其他文件。全解决方案构建是在这些并行工作区改动存在时跑的，不能归因于本任务之外的文件。

## 5. 需要 lead 执行的命令

提交并推送本任务范围（由 lead 按仓库流程操作；本 agent 未 commit/push）。推送命中 workflow 的 `push.paths` 后会自动跑一次：

```powershell
git add .github/workflows/m0-android.yml src/TsubasaSharp.App.Avalonia docs/dev/evidence/android-shell-bbf5198
git commit -m "Add Android shell head and bounded CI workflow"
git push origin main
gh run list --workflow m0-android.yml --limit 5
gh run watch <run-id> --exit-status
```

也可手动触发（或推送未命中 paths 时）：

```powershell
gh workflow run m0-android.yml --ref main -f emulator_smoke=true
# 若想先单独验证 APK 构建：
gh workflow run m0-android.yml --ref main -f emulator_smoke=false
gh run watch <run-id> --exit-status
gh run view <run-id> --log-failed
```

运行结束后下载 artifacts 补充证据（把真实结果写回本目录，不伪造通过）：

```powershell
gh run download <run-id> -n m0-avalonia-android-apk -D artifacts/ci/android-apk
gh run download <run-id> -n m0-avalonia-android-emulator -D artifacts/ci/android-emulator
```

`m0-avalonia-android-apk` 应包含 `apk/*.apk`、`apk-sha256.txt`、`apk-listing.txt`、`apk-badging.txt`、`apk-manifest.txt`、`runtime-libs.txt`、`build-info.txt`、restore/publish/workload/SDK 日志；`m0-avalonia-android-emulator` 应包含 `smoke-status.txt`、`logcat.txt`、`activities.txt`、`screenshot.png`、`ui-dump.xml`、`adb-install.txt`、`am-start.txt`、`emulator-preflight.txt` 等。
