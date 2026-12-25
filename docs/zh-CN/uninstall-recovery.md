# 卸载、清理与恢复

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：Linux 服务端打包带卸载脚本与签名 rollout 命令（本环境未执行 OS 验证）；没有 Windows/macOS 卸载器或已发布安装器，源码预览仍需手工清理

**简体中文** · [English](../en/uninstall-recovery.md)

## 有什么、没有什么

尚未发布正式桌面或移动安装器或已签名公开下载。`packaging/linux/` 切片包含服务端 `install.sh`、`uninstall.sh`、加固 systemd unit，以及签名 rollout 命令 `upgrade`/`rollback`/`rollout status|recover|bootstrap`；本环境未在 Linux 上真实执行它们。Release 工作流在 `ae7c4c0` 的 run `51813733907` 成功运行，产出三平台构建、Android 演示 APK（本次临时自签演示密钥）等 GitHub Actions 工件；Windows/macOS 打包脚本与 Linux manifest/更新 feed 已定义但脚本未实跑，不存在 GitHub Release、公开下载或可安装发行。没有 Windows 卸载程序、macOS 帮助工具、Android 生产应用卸载流程或已发布生产签名发行。

`TsubasaSharp.Update` 的签名 feed 验证/HTTPS 暂存与已接线的自动更新不同：没有桌面/CLI/Android 更新入口、生产信任钉扎、校验后执行/解包/替换，也没有通用回滚。`version`、离线 `doctor` 与状态文件 `status` 只是诊断，不检测系统代理残留也不回滚。对纯源码预览，按以下顺序停止进程、检查系统代理与 TUN 日志并手工清理本地数据。

## 1. 先停止会话和进程

1. 在桌面预览的仪表盘点击**停止**，等待状态回到未连接。
2. 正常关闭应用窗口，让应用尝试停止它启动的子进程并停用由它启用的系统代理。协调器会在停止、失败和释放时尝试恢复；测试包含假后端/ViewModel 以及下面的选择性 Windows WinINet 检查。请随后自行核对子进程与真实系统代理是否已停止/恢复。
3. 对终端中直接启动的 `relay`、`socks5`、`client`、`server` 或 `tun`，在该终端按 **Ctrl+C** 或按其 `--run-seconds` 正常结束，等待退出并核对恢复信息。
4. 确认没有残留的、由你启动的 `TsubasaSharp.Cli` 或 `tsuba-sharp` 进程，且本地端口不再监听。不要用“结束所有 dotnet 进程”的方式清理，它会误伤其他项目。

若界面或终端异常退出，先在重新启动应用时触发它的一次性系统代理恢复（见下一节）；若 `tun` 异常退出后留下 pending 日志，按第 6 节处理，不要急删数据。

## 2. 系统代理恢复

仅在曾经从设置页启用过系统代理时需要。最安全顺序是：**停止会话后先停用系统代理**，不要先删除恢复账本。

- 账本默认位于 UI 数据根（`LocalApplicationData/TsubasaSharp`）下的 `system-proxy-ledger.json`。启用前，管理器先记录系统原始手动代理设置，再写账本，再应用更改；账本还保存应用端点和后端名称。
- 下一次设置页首次读取状态、应用正常退出时会尝试恢复；已提交协调器还会在停止、失败和释放时尝试恢复。账本存在时，管理器先与当前系统设置比较。若系统仍是本应用应用的值，就恢复原始设置；若系统已变成另一个程序/用户修改后的值，则**保持现状**并移除过期账本，而不是覆盖你的新设置。
- 损坏、版本不符或属于其他后端的账本会报错并**保留文件**，不会被静默覆盖。此时应先手工检查系统代理设置并保留账本副本，再决定如何处理；不要未做判断就删除它。
- 如果应用被强制结束而没有正常恢复，重启应用并打开设置页读取状态，管理器的首次恢复会再试一次。若无法触发或恢复报错，请在操作系统网络设置中手工关闭指向本机预览端口的代理/恢复原设置；具体界面因 OS 版本而异，本文不提供危险的注册表或网络脚本。

**验证边界：** 最新证据记录选择性 Windows live 检查通过：两个真实 WinINet 设置/恢复用例，以及一个经 WinINet → 真实 CLI relay + 混合监听的回环 HTTP GET，之后注册表/ledger 已恢复。Linux gsettings 与 macOS networksetup 后端仍只有假后端/ViewModel 测试；没有浏览器/HTTPS E2E 或一般真实 OS 验收。恢复失败会使代理保持停用，且不会在下次 Start 自动重新武装（`d5e11ab`）。清理后必须自己确认系统代理不再指向已退出的本地端点。

## 3. 清理本地数据

关闭应用并确认系统代理已处理后，可以在数据根 `LocalApplicationData/TsubasaSharp` 中逐项检查：

| 项目 | 删除后的影响 |
|---|---|
| `profiles/` 中的单个 `*.profile.json` | 删除该档案；无法撤销，可保留副本 |
| `profiles/active-profile` | 清除活动档案选择；下次需重新选择 |
| `shell-theme.txt`、`shell-language.txt` | 分别恢复默认浅色主题、简体中文界面 |
| `system-proxy-ledger.json` | 仅在确认系统代理已恢复/不再需要恢复后处理；不要在代理仍指向本应用时删除 |
| `tunnel-host.journal.json` | 只在没有 pending 恢复时处理；有 pending 时保留原文件供恢复，见第 6 节 |
| 整个 `TsubasaSharp` 数据根 | 删除上述所有本地预览数据；先备份需要保留的档案，并再次确认系统代理、TUN 恢复与进程已清理 |

Windows 数据根通常为 `%LOCALAPPDATA%\TsubasaSharp`；Linux 通常为 `${XDG_DATA_HOME:-~/.local/share}/TsubasaSharp`；其他平台由 .NET 本地应用数据目录决定。路径见[配置与本地数据](configuration.md)。手工删除不可撤销，没有内置清理向导。

### 口令和备份

UI 输入的口令只在当前进程内存中，退出即丢失，**不在** `profiles/`、设置或日志里；因此备份档案也不需要附带口令。删除/退出后若还要连接，需要在下次运行重新设置口令。

环境变量口令（如 `TSUBASA_PASSWORD`）独立于本应用数据目录：当前会话可用 `Remove-Item Env:TSUBASA_PASSWORD`（PowerShell）或 `unset TSUBASA_PASSWORD`（bash）清除；持久化到系统/Shell 配置的值必须在对应环境设置中单独移除。只删除数据目录不会删除这些环境变量。

若要保留档案，可复制 `profiles/` 中有效的 JSON（需要的话也复制偏好文件）。单有档案并不包含口令。口令选项：记住你设置的环境变量，或保留含口令的 share URI 以后在 UI 重新导入。UI 的分享复制与 `share qr`/`setup server` 输出包含明文口令；`share inspect`/`share export` 的脱敏导出（`containsSecret=false`）因不含口令，**不是可恢复备份**，只用于诊断。这些分享格式**不是加密备份**，也没有云同步。UI share 导入会写普通档案，并把口令放入内存；CLI `share inspect/export/qr` 本身不写档案。不要把系统代理账本、share URI 或导出文件当成安全的加密用户备份，也不要把真实口令放进 issue 或日志。

## 4. Linux 服务端包移除（脚本化切片，本环境未执行 OS 验证）

由 `packaging/linux/install.sh` 安装的包会记录 `/usr/local/lib/tsubasa-sharp/tsubasa-sharp`、`/usr/local/bin/tsubasa-sharp` 符号链接、已安装的 `uninstall.sh` 副本与 `/etc/systemd/system/tsubasa-sharp.service`。根据已提交脚本与 `packaging/linux/INSTALL.txt`（没有真实 OS 验证）：

- 运行 `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh`（或解包归档里的 `uninstall.sh`）。有 `systemctl` 时它会停止/禁用 unit、移除 unit 并重载 systemd，移除符号链接、二进制和卸载器副本，目录为空时也移除安装目录。因为服务器密码在默认配置目录里，它默认保留 `/etc/tsubasa-sharp`；也不动 `setup server --config` 指定的自定义配置路径。
- `sudo .../uninstall.sh --purge` 还会移除默认 `/etc/tsubasa-sharp`，有 `systemctl` 且服务仍激活时会拒绝执行。它**始终保留 rollout 状态与备份**，即使使用 `--purge`。`/run/tsubasa-sharp` 下的运行态由 systemd 管理，干净停止服务会清除。`--root DIR` 只在测试前缀下做同样的移除，从不调用 `systemctl`。
- 卸载器不会移除已生成的 `--uri-file`、`--qr-png` 或复制到上述目录之外的 share URI；这些是机密，需要你自行查找并删除/撤销。没有内置密钥轮换。升级与回滚只适用于[安装](installation.md)与 [CLI](cli.md)描述的签名 Linux 服务端 rollout 布局，不适用于桌面/移动安装。
- 本检出的测试记录没有在真实 systemd 主机上安装或移除该包。运行 OS 命令前自行确认实际 unit、路径与配置；见[安装](installation.md)与[安装说明](../../packaging/linux/INSTALL.txt)。

## 5. 源码构建产物

预览是通过源码直接运行的，清理构建产物不会卸载任何系统服务：

```bash
dotnet clean TsubasaSharp.slnx -c Release
```

仍想删除生成目录时，只手工处理你本人在本仓库构建产生的 `bin`/`obj` 及实验输出目录；不要删除源码、档案备份或其他人的文件。没有专门的清理脚本或卸载器。

## 6. 回退与故障恢复边界

- 签名 `rollback` 只适用于 Linux 打包服务端 rollout 布局：验证并健康检查后恢复唯一保留的 previous release，不恢复桌面应用、源码构建、配置或系统代理。若必须回退源码，可在独立目录中构建已知可用的源码版本；这是开发者的手工操作，不保证兼容或数据迁移。事务恢复用 `rollout recover`；`rollout bootstrap` 失败后没有事务日志，应重跑 `rollout bootstrap`。用 `rollout status` 查看 ledger。这些命令未在真实 systemd 主机验收。
- **TUN 残留：** 一次隔离 Linux netns 实跑中，75 秒正常退出 0 后网卡与 journal 已清理、`/etc/resolv.conf` 恢复。这证明正常清理路径，不是崩溃恢复验收。若命令报告 pending restore（`E_TUN_RESTORE_PENDING` / `E_TUN_STOP_FAILED`）或异常退出，先不要删除 `--journal PATH` 指定的日志（默认 `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`）或手改 OS 路由/DNS。修复原因后用**相同 journal 与接口**重跑 `tun --profile PATH`，让 `TunnelHost` 在启动前恢复过期日志；有 `--run-seconds` 时注意它不会替你保留无限会话。没有独立 `tun recover` 命令。若此前用 `--linux-dns-backend resolvconf`，恢复日志记录旧 `/etc/resolv.conf` 目标与内容并尝试精确写回；如日志损坏、被锁或恢复仍失败，需人工按受控主机原先的 DNS 配置检查修复，不要盲目套用通用配置文件。
- **系统代理**残留：先按第 2 节尝试从设置页停用或重启触发恢复；如果仍不确定，按操作系统方式手工检查并恢复代理。`doctor` 是离线预检，不检查或修复系统代理残留。
- 档案仅支持 v1；没有 v0/v2 迁移。损坏或字段无效的档案由 UI 报错/跳过，不会静默覆盖。恢复前先保留原文件，修正或从副本还原；没有内置档案历史版本。
- 会话启动失败或残留子进程：先尝试 UI 停止、正常退出，再结束你启动的具体 CLI 进程；不要急删本地数据，否则会丢失排障线索与档案。
- Android/iOS：当前没有可安装的生产用户发布，因此没有 Android 卸载或 iOS 扩展移除步骤。`5fa8d0a` 已提交 VpnService 宿主但没有注册引擎；后续提交只保留宿主接缝与 OS 版本保护（`b0dcf22`），没有 UI 集成、引擎工厂或生产应用。按源码会报告 Blocked/EngineUnavailable 且永不 Running。Release 工作流已产出本次临时自签名演示 APK 的 GitHub Actions 工件，仅供构建产物检查，不是可工作的 VPN 或正式发布；CI 模拟器冒烟不是用户安装包或真机验收。

## 7. 想保留哪些东西

若要继续参与预览或排查，保留 `profiles/` 备份、不要公开真实服务器/口令和未审查日志。文档本身和 [PLAN](../PLAN.md) 不包含任何真实用户地址或秘密；示例只用保留文档值。更多安全边界见[安全与隐私](security-privacy.md)，TUN 启动前置与参数见[TUN、DNS 与规则](tun-dns-rules.md)。

---

[简体中文](uninstall-recovery.md) · [English](../en/uninstall-recovery.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) · [最新进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)