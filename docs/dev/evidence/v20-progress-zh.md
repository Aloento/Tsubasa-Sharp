# v20：Logo 品牌化、Actions 触发范围与 M6 本地控制面首片

状态：部分完成。M0–M5 遗留门槛没有在本轮全部关闭，G1/默认性能未证明；这里不把局部验证写成门禁通过。

## 1. 实际触发验证（2026-12-24/25 UTC）

自动触发策略改为只列出会改变该工作流输入的路径；手动 `workflow_dispatch` 保持显式人工触发。

| 工作流 | 自动触发 | 关键路径 |
|---|---|---|
| `ci.yml` push main / PR | 是 | `src/**`, `tests/**`, 构建 props、slnx、global.json、`native/**`、隐私扫描脚本、自身 |
| `m0-desktop.yml` push main | 是 | App 项目、构建 props/global.json、自身 |
| `m0-android.yml` push main | 是 | 同上 |
| `m0-nativeaot.yml` push main | 是 | Benchmarks、Crypto、`native/win-x64/**`、自身脚本/工作流、构建配置 |
| `m1-cli-nativeaot.yml` push main / PR | 是 | Cli 及其依赖库、`native/**`、实际冒烟脚本、自身、构建配置 |
| `m0-awslc-native.yml` | 仅手动 | 不因 docs 自动跑 |
| `m0-aead-runtime.yml` | 仅手动 | 不因 docs 自动跑 |

实际运行记录：

- 代码/工作流提交 `1ede9d9`（改了 app、3 个工作流、README）：只新增 5 条运行：CI `51682894841` success；M0 NativeAOT benchmark `51682894870` success；M1 CLI NativeAOT `51682894902` success；M0 Desktop `51682894782` failure（真实缺陷：`Assets/app.ico` 未作为 AvaloniaResource 打包，Linux/macOS 找不到资源）；Android `51682894835` 被后续修复提交取消。两个手动 native 构建工作流未触发。
- 纯文档提交 `2273d65`（仅 `docs/dev/branding-zh.md`）：GitHub 运行列表没有该 head SHA 的新运行，证明 docs-only 不触发任何自动工作流。
- 修复提交 `8e08eed`（仅在 App csproj 增加 `app.ico` AvaloniaResource）：只新增 CI `51683174140` success、Desktop `51683174238` success（Windows x64 / Linux x64 / macOS arm64）、Android `51683174142` success（APK 构建 + emulator smoke）。未新增 CLI/AOT benchmark 运行，因为依赖路径未改。

说明：上述运行是真实 GitHub Actions 观测，不是 YAML 语法通过就宣称行为正确。桌面/Android UI 是否完全符合 G14 仍需独立真机/交互/性能证据。

## 2. Logo

原图字节不变保存于 `assets/branding/Tsubasa-Sharp.jpeg`；SHA-256 与用户提供文件一致（2922ef…71cc8）。派生桌面 PNG/ICO、Android PNG；详情/哈希见 [品牌资源说明](../branding-zh.md)。

## 3. M6 首片与本地默认档案

- 新增 `src/TsubasaSharp.Client.Core`：`ClientProfile`、严格 JSON `ProfileStore`（schema/version、16 KiB 上限、原子写入、不覆盖已有文件、仅保存口令环境变量名）、`ClientControlModel`（Disconnected/Connecting/Connected/Error、单调 revision、错误脱敏）、`ShellNavigationModel`。
- `DefaultChinaLossy`（`china-lossy-v1`）编码 v19 中唯一测得正收益的 CN–NL 配置：`FecGeneration=16,FecRepairs=8,Harq=false,Reorder=false,ObfsPrefix=off`，即 `fec8noharq`。它只是高丢包路径候选，不是六链路全局最优证明；无损路径 FEC 反而有开销。
- Avalonia Settings 页首次启动若无可读档案则保存并在界面显示上述档案；损坏档案不静默覆盖，而显示错误。已本地 Release 构建 0 警告/错误，启动 4 秒存活，窗口标题 Tsubasa-Sharp，并读取到真实持久化 JSON。截图/跨平台 UI 交互未做。
- **未接线范围**：该档案目前只在 Client.Core/设置页落地，CLI 默认仍是显式安全的旧默认（FEC/HARQ/reorder/obfs off），引擎/代理不会自动按此档案启动；不是默认配置性能提升，也不是 M6 全量完成。G1/G4/G5、G6/G7/G11、G14 均未通过。

## 4. 构建与测试

- `dotnet build TsubasaSharp.slnx -c Release --nologo`：0 警告 / 0 错误。
- `dotnet test TsubasaSharp.slnx -c Release --no-build --no-restore`：**757 passed, 0 failed, 0 skipped**（原 638 + Client.Core 119）。各项目：Crypto 51、Protocol 132、Socks5 44、Streams 26、Obfs 24、Config 94、Look 117、UpstreamStreams 22、Carrier 45、FakeTcp 83、Client.Core 119。
- 源码/工作流提交 `8e08eed` 的 CI/desktop/Android 成功记录见上；本证据文档提交为 docs-only，按设计不触发动作。


## 5. M6 集成后的真实 CI 复验

- `967340d` 集成 Client.Core 与 Settings：Desktop `51684414874` success；CI `51684414925` failure（Windows 检出 CRLF 导致两个 ProfileStore 测试的字符串替换未触发异常）；Android `51684414831` failure（Android publish 无法消费普通 net11.0 项目引用，项目资产仅恢复 net11.0 而非 Android 目标）。均为真实发现，未以本地通过掩盖。
- `0bbf0b6`：仅 Android 条件分支把同一组 Client.Core 源码 `Compile Include` 编译进 App，桌面仍通过 ProjectReference。Desktop `51684674111` success；Android `51684674061` success（APK 构建 1m56s + API 36.1 x86_64 KVM emulator smoke 2m18s，均通过）；该提交 CI `51684674147` 被更新提交取代为 cancelled，不记成功。
- `3b77fca`：测试夹具 `ValidDocument` 统一替换 CRLF→LF，消除 Windows/Linux 检出差异。最新 CI `51684841890` **success**（Windows + Ubuntu 全部 **757** 项测试）。工作树在文档提交前仅 harness 的未跟踪 `PROJECT-CARDS.md`（永不提交）。
