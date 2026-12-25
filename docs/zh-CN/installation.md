# 安装（源码运行、Linux 安装包与边界）

> 最后更新：2026-12-25 · 基线 `c2a23b1` · 状态：没有公开发布安装器或签名归档；可源码运行，另有尚未在 Linux/systemd 实机验证的 Linux 服务端打包/rollout 切片

**简体中文** · [English](../en/installation.md)

## 当前状态

目前**没有公开发布** Windows/macOS 安装器、`.deb`、`.dmg`、`.pkg`、签名 APK、发行 zip 或受支持的下载渠道。CI/本地构建日志是证据，不是下载包。[PLAN](../PLAN.md) 中的目标体验不等于已经可用。

`c2a23b1` 已提交的内容：

- 源码构建，以及下文所述的 CLI/桌面预览。
- `packaging/linux/` 的 Linux **服务端**打包切片：NativeAOT 归档构建脚本、`install.sh`、加固 `tsubasa-sharp.service`、`uninstall.sh` 与 `INSTALL.txt`。`scripts/ci/check-package.py` 做静态与辅助函数级检查。这些脚本**未在本检出的真实 Linux/systemd 主机执行过**，本机也没有产出 NativeAOT 归档。校验和只能发现字节变化，不是签名。
- CLI `setup server`、`serve`、`share inspect|export|qr`、`version`、离线 `doctor`、基于文件的 `status`，以及签名 rollout 命令 `upgrade`、`rollback`、`rollout bootstrap|recover|status`。这些不等于已发布安装器，也不探测可达性或修改防火墙。

## 源码前置条件

- **.NET SDK**：[global.json](../../global.json) 指定的版本，当前 **11.0.101**（`rollForward` 允许功能带内前滚）。
- **源码**：本仓库；从根目录执行命令。
- **PowerShell 7 或 bash**；**Python 3** 用于文档/打包检查器。
- Go、Node.js、Android SDK、clang 与 zlib 开发头文件只在特定实验、Android 目标或 Linux NativeAOT 打包时需要。
- **平台验证**：已记录的 25 项目本地 Release 运行在 Windows 上（2951 通过、4 个显式跳过）；见[验证状态](verification.md)与[进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)。它不验收特权 TUN、真实 Linux/systemd 安装升级、macOS、浏览器/HTTPS 系统代理或 Android 设备。

## 从源码构建和运行

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

若 `dotnet` 不在 `PATH`，换用实际 SDK 路径（例如 Windows 的 `%USERPROFILE%\.dotnet\dotnet.exe` 或 `~/.dotnet/dotnet.exe`）。构建产物：

| 产物 | 相对仓库根目录的路径 | 用途 |
|---|---|---|
| CLI | `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll` | `dotnet <dll>`；旁边有 Windows `.exe` |
| 桌面预览 | `src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll` | 用 `dotnet <dll>` 启动 Avalonia UI |
| Android | Android 工具链构建 | 有 VpnService 主机；无生产引擎工厂、UI 集成或可用的签名手机 VPN |

Help 与文档把工具称为 `tsubasa-sharp`，但源码构建名为 `TsubasaSharp.Cli`，**不在 PATH 中**。用 `dotnet run --project src/TsubasaSharp.Cli -c Release -- ...` 或已构建 DLL 调用。运行网络、特权或 rollout 命令前先读 [CLI 参考](cli.md)。

### 启动预览

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
dotnet run --project src/TsubasaSharp.Cli -c Release -- version --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
```

桌面预览默认简体中文/Light，五个页面，可导入分享 URI/文件，并启动本地混合 SOCKS5/HTTP 的 `socks5 --profile ... --control` 子进程。它需要能找到 CLI（必要时把 `TSUBASA_CLI_PATH` 指向已构建 CLI 文件并重启）。系统代理捕获是显式选择，不会自动开启；见[客户端 UI](client-ui.md)。本地 setup/serve 示例见[快速开始](quick-start.md)。

### 特权 TUN CLI（未实机验证）

`tun --profile PATH` 现在是真正的已提交 CLI 入口，不再只是库。它通过 `TunnelHost` 创建 IPv4 TUN 接口并接管 OS 路由/DNS；需要管理员/root 与平台前置条件（Linux 的 iproute2 + resolvectl/systemd-resolved 和 `/dev/net/tun`；Windows 的提权 PowerShell 网络模块、外部 `wintun.dll` 以及已有适配器或 `--create-adapter`）。它**没有接入桌面 UI**，本检出也从未对真实 TUN 实跑。不要把它当成开箱即用的 VPN。考虑前请读 [TUN、DNS 与规则](tun-dns-rules.md)及 [CLI 的 TUN 段](cli.md)，只在可丢弃的授权主机上测试。

## Linux 服务端打包与 rollout 切片

`packaging/linux/INSTALL.txt` 是详细运维约定。下面只是摘要，不是实机验证声明。

### 构建归档（仅 Linux 主机）

`build-release.sh` 为 `linux-x64` 或 `linux-arm64` 发布自包含 NativeAOT **服务端 CLI**。需要 Linux 构建主机、所选 .NET SDK、clang 与 zlib 开发头文件。签名留给可选的运维外部 hook；脚本不内置密钥或 manifest 生成器。构建失败不会产出归档。本检出没有产出或实机验证 NativeAOT 归档。

### 安装（root）

1. 用 `sha256sum -c` 校验归档 `.sha256` 与扁平归档内各项；校验和只证明字节完整，不证明发布者身份。解压到空目录。
2. 运行 `sudo ./install.sh`（测试前缀可用 `--root DIR`；`--skip-verify` 只用于本地开发构建）。它默认校验 `SHA256SUMS`，安装版本化 payload 到 `/usr/local/lib/tsubasa-sharp/releases/<VERSION>/tsubasa-sharp`、相对 `current` 符号链接、`/usr/local/bin/tsubasa-sharp`、卸载脚本副本与 `/etc/systemd/system/tsubasa-sharp.service`；创建 root 所有、权限 0700 的 `/etc/tsubasa-sharp`，并在可用时执行 `systemctl daemon-reload`。
3. `install.sh` **不 enable、不 start 服务**，不调用 rollout bootstrap，不改防火墙，也不覆盖 `/etc/tsubasa-sharp/server.json`。设计上可安全重跑；不会替换链接路径上的真实文件/目录。

### 配置与首次启动（手动）

```bash
sudo tsubasa-sharp setup server --port 443
sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
sudo tsubasa-sharp doctor
sudo tsubasa-sharp rollout status
# 可选：bootstrap 之后让开机启动：
sudo systemctl enable tsubasa-sharp.service
```

`setup server` 只写 root 所有配置（0600），并打印/输出含明文密码的分享 URI；不要记录到日志。若客户端从其他主机连接，显式加 `--listen`/`--host`。`rollout bootstrap` 是**本地信任根**操作：把已安装 payload 复制到 `/var/lib/tsubasa-sharp/rollout`、写 ledger、重指 `current`、启动单元，并检查 systemd 与新鲜的 running 状态文件（默认 `/run/tsubasa-sharp/status.json`）。它不验证签名 manifest，也不需要发布公钥。单元执行 `serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json`，使用 `RuntimeDirectory`、root UID、受限 capability、`NoNewPrivileges`、`ProtectSystem=strict` 与面向 NativeAOT 的设置。运维必须自己放行所选 UDP 端口；没有任何脚本改防火墙。

若 bootstrap 启动/健康检查失败，它以 1 退出（`E_ROLLOUT_BOOTSTRAP_START_FAILED` 或 `E_ROLLOUT_BOOTSTRAP_UNHEALTHY`），ledger 会把该版本记为 active；修复服务后重跑 `rollout bootstrap`，不要改用 `rollout recover`（bootstrap 失败后没有事务日志，recover 是 no-op）。加 `--json` 时启动/检查异常会结构化为 `E_ROLLOUT_BOOTSTRAP_START_FAILED`，健康检查失败为 `E_ROLLOUT_BOOTSTRAP_UNHEALTHY`，ledger 保留 active。输出无秘密。见 [CLI rollout](cli.md) 与 `INSTALL.txt`。

### 签名升级、回滚与恢复

Linux 布局为签名 manifest 的 rollout 操作设计。密钥与 manifest 均由**运维提供**；仓库不提供签名密钥、证书或 manifest 生成器：

- 受信任公钥：ECDSA P-256、SubjectPublicKeyInfo PEM，默认 `/etc/tsubasa-sharp/release-public.pem`，可用 `--public-key FILE` 覆盖。默认 key id 为 `release`（`--key-id ID`）。
- 签名 manifest：schema `tsubasa.release-manifest` v1、严格 SemVer 2.0.0 版本、每 RID 的 artifact 名称与 `.tar.gz`（不是二进制）的 SHA-256、UTC 发布时间、ECDSA P-256/SHA-256 签名与 key id。可选字段包括最低版本与 release notes。本地提供 artifact 目录；没有任何在线 feed 下载。
- `upgrade --manifest PATH --artifact-dir DIR`：解包前验证签名与 artifact SHA-256，要求版本更新（同版本且摘要相同报告 already active），备份当前 payload/ledger，停单元，切 ledger 与 `current` 链接，启动并健康检查；失败时尝试自动回滚。只保留一个 previous。
- `rollback`：用保留的 previous 做同样检查，仍加载受信任公钥；成功后消耗 previous 目标，再回滚一次就没有可返回版本。刚 bootstrap 的安装没有 previous。
- `rollout recover`：从日志重试被中断/失败的事务，可重复执行。`rollout status`：只读 ledger，报告 active/previous/pending，不联系 systemd。不要手工删除 `state.json`、`transaction.json` 或备份，除非你接受失去 ledger。
- 配置、服务状态与其他数据**不**由 rollout 备份或迁移；只备份 payload 与 ledger。没有密钥轮换、吊销、过期或 feed 新鲜度检查。能写 rollout 根目录或替换信任公钥的本地攻击者不在保护范围内。

升级/回滚/rollout 退出码：**0** 成功或已经 active，**1** 失败/已回滚/回滚失败/bootstrap 不健康/取消，**2** 用法错误。退出 1 且 `status=rolledBack` 表示旧版本已恢复且健康；检查 JSON。完整选项/JSON/错误表见 [CLI 的 rollout 段](cli.md)。这些操作未在本环境对真实 systemd 执行过。

### 卸载

`sudo /usr/local/lib/tsubasa-sharp/uninstall.sh`（或归档内副本）在 systemctl 可用时停止/禁用单元，移除单元与安装器创建的链接/文件，默认保留 `/etc/tsubasa-sharp`。`--purge` 删除默认配置目录，但**绝不**删除 rollout 状态/备份。`--root DIR` 是测试前缀。见[卸载与恢复](uninstall-recovery.md)。

## macOS、Android 与 iOS

- **macOS 桌面**：这里只有源码构建的 Avalonia 外壳；没有签名 app bundle、Mac 验收或公开发布。
- **Android**：源码有带同意/通知/TUN 生命周期与引擎接缝的 VpnService 主机，但未注册生产引擎工厂。按源码只会报告 `Blocked`/`EngineUnavailable`，绝不 `Running`；没有 UI 集成、真机验收、新 APK 或签名发布。不要把它当手机 VPN。
- **iOS**：v1.1 条件范围；尚未实现或可安装。

## 更新源码预览与构建失败

源码检出要更新请取得新源码后重建；签名 rollout 命令不会更新源码树。只有 Linux 打包布局提供脚本化升级/回滚与卸载。

构建失败时先对照 [global.json](../../global.json) 的 SDK，读第一条完整错误，并使用精确项目路径。Linux NativeAOT 归档构建不能在 Windows 主机运行，也不能缺 clang/zlib。若并行工作占用 `bin`/`obj` 锁，重试或换独立输出目录；不要杀其他进程。见[故障排查](troubleshooting.md)。

---

[简体中文](installation.md) · [English](../en/installation.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
