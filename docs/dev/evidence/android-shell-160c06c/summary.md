# M0 Android 壳层：真实 APK 构建与模拟器启动通过（CI 51611425589）

状态：**该 Android 壳层切片已实测通过**，证据来自真实 GitHub Actions 运行；不改变 M0/G0 其余未通过项（UDP 批量 I/O pps、产品服务器/TUN 集成等）。

## 1. 运行元数据

| 项目 | 值 |
|---|---|
| 工作流 | `.github/workflows/m0-android.yml`（M0 Android Shell），push main 触发 |
| 运行 | [#51611425589](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51611425589)，结论 `success` |
| 提交 | `160c06cd55c6ace90574547c34e2e6e262ea99d3`（160c06c），author Aloento / 隐藏邮箱，见 `run.json` |
| 时间（UTC） | run 创建 15:08:10；build-apk 15:08:17–15:10:15；emulator-smoke 15:10:22–15:12:34 |
| Runner | `ubuntu-latest` Linux-X64，image `ubuntu26 20261214.36.1` |
| .NET | SDK 11.0.101；workload `android 37.2.65/11.0.100`（安装日志在 `apk/workload-install.log`） |
| JDK | OpenJDK 21.0.13.1 LTS |
| 目标 | `net11.0-android37.0`，Release，`AndroidPackageFormat=apk` |

原始步骤级状态、时间与 URL 在 [run.json](run.json)；初始证据在 [`../android-shell-bbf5198/README.md`](../android-shell-bbf5198/README.md)（准备阶段本地与静态检查）。

## 2. APK 构建结果

- 包名 `io.github.aloento.tsubasharp`，显示名 `Tsubasa-Sharp`，versionCode `1` / versionName `0.1.0`。
- minSdk **31**，targetSdk **37**，compileSdk **37**（`apk/apk-badging.txt`）。
- 仅一个唯一 APK：`io.github.aloento.tsubasharp-Signed.apk`，**28,601,668 字节**（约 27.27 MiB），SHA-256 `2e8b30a8de83257012dbb9a4768a25958675e2e5288848804373a5cf5e291f37`（`apk/apk-sha256.txt`、`apk/build-info.txt`）。CI 生成的是**调试签名**，仅用于验证构建/启动，不是发布签名产物。
- 构建输出发现了两个 Signed APK 路径（`.../bin/Release/net11.0-android37.0/...` 及其 `publish/`），字节完全相同；采集步骤按 SHA-256 去重，`signed_apk_paths_found=2`、`apk_count=1`，重复路径记录在 `apk/apk-duplicates.txt`。
- **运行时**：APK 同时包含 `lib/arm64-v8a/` 与 `lib/x86_64/`；`apk/runtime-libs.txt` 显示两 ABI 都带 `libcoreclr.so`、`libmonodroid.so`、`libSystem.Native.so`（即 CoreCLR 运行时，不是 Mono）。`apk/apk-listing.txt` 是完整 ZIP 清单（含 Avalonia/SkiaSharp/HarfBuzzSharp 原生库）。
- 按 badging/清单，应用标签与活动入口来自 `crc64aa94f721dea96f4c.MainActivity`；见 `emulator/resolved-component.txt`。
- 二进制品上传到 GitHub Actions artifact `m0-avalonia-android-apk`，未纳入 git；上面的 SHA-256 与字节数是对应运行的记录。`e430cdf` 的构建（运行 51610212044）也成功产出 28,601,668 字节 APK，但该次 CI 调试签名/时间导致 SHA-256 为 `177cd5b237390b8011237199eb673c573eff227e89911d2db3c67d4db294716b`，不应当作可复现二进制哈希。

## 3. 模拟器安装与启动

- API 36.1 x86_64 `google_apis` 系统镜像、API 36（Android 16）、ABI `x86_64`、320×640 的 KVM 无头模拟器；`/dev/kvm` `crw-rw-rw-`、`cpu_virt=4`（`emulator/emulator-preflight.txt`、`emulator/device-info.txt`）。
- AVD `tsubasa-api36` 通过 `ANDROID_AVD_HOME` 显式建于任务工作区并传 `-p`；`emulator/avd-home.txt`、`emulator/avd-list.txt`、`emulator/avd-files.txt`、`emulator/avd-create.log` 记录位置/解析。
- `adb install -r`：`Streamed Install` / `Success`（`emulator/adb-install.txt`）。
- `am start -W -n io.github.aloento.tsubasharp/crc64aa94f721dea96f4c.MainActivity`：`Status: ok`，`LaunchState: COLD`，**`TotalTime: 7914` ms，`WaitTime: 7960` ms**（单次冷启动样本，x86_64 CI 模拟器；不是实体机或统计）。原文 `emulator/am-start.txt`。
- 启动 8 秒后：进程存活 `pid=2147`；`dumpsys activity activities` 显示该包为 `topResumedActivity` / `ResumedActivity`；logcat 未出现该包的 `FATAL EXCEPTION`（采集到 1,403,082 字节 logcat，过滤结果 0 条，见 `emulator/logcat-fatal-check.txt`）；`dumpsys activity exit-info` 无该包崩溃记录（`emulator/smoke-status.txt`、`emulator/resumed-activity.txt`、`emulator/exit-info.txt`）。
- 截图 `emulator/screenshot.png` 43,624 字节，SHA-256 `a27cdcfbb74b35fb1fb9d2171324ff2c2e3d85595dd678af0b0ec3774c74d3ca`（由 `emulator/smoke-status.txt` 记录字节数）。Lead 已目视确认画面真实渲染：顶部 `TSUBASA-SHARP / OP1`、标题“仪表盘”、主题按钮“深色”、徽标“未连接”、卡片“隧道 未启动 / 载体 — / M0 状态 实验中”，底部五项导航（概览/节点/连接/日志/设置）且“概览”选中；并非空白窗口或登录页。`emulator/ui-dump.xml` 供辅助核对。

**范围限制**：只验证了 Linux runner 上的 Android 调试签名 Release APK x86_64 模拟器冷启动/存活/前台与截图；未测实体 arm64 设备、发布签名/AAB、应用商店策略、交互导航/主题切换/性能/后台恢复；没有把进程存活当作完整 UI 自动化。CI 运行制品保留 7 天，本目录保存所需元数据/摘要/截图。

## 4. 达到该通过的修复链（全部为真实 CI 运行）

| 运行 | 提交 | 结果 / 原因 | 后续修复 |
|---|---|---|---|
| 51608519974 | fbde2f0 | Publish 编译失败：Android 隐式全局 using 与 `Avalonia.Application`、`Avalonia.Controls.Button` 冲突（CS0104/级联 CS0311） | `7cb05ae` 为 App/MainShellView 添加别名 |
| 51609209462 | 7cb05ae | 只剩 `MainShellView` 的 `Application.Current` CS0104 | `f55c9ae` 添加 `Application` 别名 |
| 51609610211 | f55c9ae | C# 编译/链接通过；NETSDK1094 ReadyToRun 无法为多 RID 发布找到运行时包 | `e430cdf` 仅在 Android 属性组 `<PublishReadyToRun>false</PublishReadyToRun>` |
| 51610212044 | e430cdf | **APK 构建成功**；模拟器失败：AVD 未在 `$HOME/.android/avd`，`Unknown AVD name [tsubasa-api36]` | `160c06c` 工作区 `ANDROID_AVD_HOME` + `avdmanager -p` + `list-avds` 诊断；同时 APK 按哈希去重 |
| **51611425589** | **160c06c** | **build-apk + emulator-smoke 均 success** | — |

## 5. 复现

推送命中 `src/TsubasaSharp.App.Avalonia/**` 或 `.github/workflows/m0-android.yml` 自动运行；也可手动：

```powershell
gh workflow run m0-android.yml --ref main -f emulator_smoke=true
gh run list --workflow m0-android.yml --limit 3
gh run watch <run-id> --exit-status
gh run download <run-id> -D artifacts/ci/android-download
```

工作流两个 job 的 `timeout-minutes: 20`，模拟器启动等待上限 300 秒；不触发长期运行的 job。桌面默认 TFM/桌面工作流未受 Android 条件属性影响（共享 UI 重构后的桌面 CI `51608520889` 通过）。
