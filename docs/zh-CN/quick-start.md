# 快速开始与预览范围

> 最后更新：2026-12-25 · 状态：产品基线 `fac46c2` 的开发预览（当前 HEAD `2e0d50a` 只新增 CI 静态检查步骤）；不是发布版，无已发布安装器，无已验收 TUN/VPN 产品

**简体中文** · [English](../en/quick-start.md)

## 这份快速开始能带你到哪里

你可以从源码构建、运行本地测试、使用 `version`/`doctor`/`status`，用 `setup server` 生成服务端配置与分享 URI/二维码，用 `serve` 前台运行 UDP 转发，试用本地混合代理，检查/导出分享信息，或启动带分享导入/导出界面的桌面预览。现在仍不能安装签名发布包、启用已验收的系统 TUN，或运行可用的 Android VPN。`setup server` 只生成配置，不安装/启动服务，也不探测客户端是否可达。`packaging/linux/` 有 Linux 打包脚本，但本仓库验收中尚未在真实 OS 执行。详见[当前状态一览](index.md#当前状态一览)与[已知限制](limitations-roadmap.md)。

## 1. 准备环境

- 使用 [global.json](../../global.json) 指定的 .NET SDK **11.0.101**（允许向上滚动到最新特性带）。若 `dotnet` 不在 `PATH`，换成你的 SDK 实际路径。
- 获取本仓库并进入根目录。运行文档检查器需要 Python 3（仅标准库）；Linux 打包检查器也用 Python 3。Go、Node.js、Android SDK、clang 与 zlib 头文件只在对应实验、Android 或 NativeAOT 打包时需要。

## 2. 先构建并运行只读检查

在仓库根目录执行（bash 或 PowerShell 均可）：

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- version
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --json
```

这些命令不会启动长期服务。已提交帮助列出 `client`、`server`、`relay`、`socks5`、`version`、`doctor`、`status`、`setup server`、`serve`、`share inspect`、`share export` 与 `share qr`。`--version [--json]` 是 `version [--json]` 的别名。

- `version [--json]`：构建版本、提交、运行时形式/版本与 RID；不联网、不检查更新。
- `doctor`：只做离线预检（运行时/平台、可执行文件可读性、内嵌密码学自测；可选 `--profile` 校验与 `--listen` 当时绑定预检）。退出码 0 表示已执行检查通过，1 表示有检查失败，2 是用法错误。`complete` 始终为 false；服务、look-site、握手、监听器健康、TUN、路由/DNS/代理残留、安装权限均列入 `notRun`。详见 [CLI 的 doctor](cli.md#doctor离线预检)。
- `status [--json]`：读取服务状态文件（Linux 默认 `/run/tsubasa-sharp/status.json`）。正在前台运行的 `serve` 会写入并心跳该文件；否则缺失文件通常得到 `stopped`/`state_file_missing`。它不查询 systemd、不探测端口。详见 [CLI 的 status](cli.md#status只读状态文件)。

证据口径：M6/M7 记录（快照 `315c431`）为 **1906 通过、1 跳过、0 失败**，共 16 个项目（[证据](../dev/evidence/m6-m7-slices-zh.md)）。之后的提交增加了 HTTP 混合、诊断、Share/QR、FakeTcp/Carrier、Android VpnService 宿主、生命周期/系统代理协调、TUN 适配器、CLI setup/serve/share、UI 分享导入/导出、TcpStack/Routing/Client.Relay 库及 Linux 打包；它们的测试不计入 1906，也没有关闭任何闸门。详见[验证状态](verification.md)。

## 3. 生成本地服务端配置（不安装、不启动）

示例使用临时目录（路径仅示意）。`--host example.com` 是保留文档域名；`--listen 127.0.0.1:8443` 只监听回环，会给出仅本机警告：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- setup server --port 8443 --host example.com --listen 127.0.0.1:8443 --config ./server.json --uri-file ./share.uri
dotnet run --project src/TsubasaSharp.Cli -c Release -- share inspect --file ./share.uri --json
```

`setup server` 生成 32 字节随机分享口令，写入严格的 `tsubasa-sharp.server.config` v1 配置及仅所有者可读的 URI 文件，并报告 `started=false`、`serviceManaged=false`、`lookSiteChecked=false`。不给 `--uri-file` 时，文本模式打印秘密分享 URI 与终端二维码；`--qr-png PATH` 写入仅所有者可读的秘密 PNG；`--json` 永不包含 URI/口令/载荷，自动化需用 `--uri-file` 取得秘密。已有文件默认拒绝覆盖（除非 `--force`）。URI 文件含口令，不要写入日志或提交。`share qr` 显式输出秘密二维码，见 CLI 参考；`share inspect`/`export` 不含秘密。

要把该配置前台运行（Ctrl+C 停止；写入 `status` 读取的状态）：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- serve --config ./server.json --state-file ./service-state.json
# 在另一个终端：
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --state-file ./service-state.json --json
```

`serve` 不安装守护进程、不需要管理员、不探测 look-site、不管理 TUN；`status` 读取状态文件并检查进程存活，不验证端到端连通性。`setup server` 默认监听 `0.0.0.0:PORT`，并首选可用、非回环的 IPv4 作为对外公布地址；没有时回退 `127.0.0.1` 并警告仅本机可用。

## 4. 可选：桌面预览与分享导入

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

Avalonia 12 外壳，默认简体中文 + 浅色，五页，仅 Windows 部分冒烟。首次运行且无活动档案时提供分享导入入口。**分享（Share）**打开弹窗，可粘贴分享 URI 或选择 UTF-8 文件；解码后的档案会校验并保存，已有同 ID 档案会先确认覆盖；口令只保留在本进程内存中。“节点与档案”和仪表盘也提供分享入口。仪表盘导出仅当活动档案口令此时在内存中时，把分享 URI 复制到剪贴板；界面没有二维码显示或文件保存。界面会话启动本地 `socks5` CLI 混合监听。`EngineReady` 只表示本地引擎就绪；`Running` 还要求显式系统代理捕获覆盖 HTTP/HTTPS 且有近期 stats。真实 OS 系统代理未实测，也没有 TUN。详见[客户端界面](client-ui.md)与[配置](configuration.md)。

## 5. 今天的预览范围

| 领域 | `fac46c2` 已可用 | 不可用 / 未验收 |
|---|---|---|
| CLI | `client`、`server`、`relay`、`socks5`、`version`、`doctor`、`status`、`setup server`、`serve`、`share inspect`、`share export`、`share qr` | 没有 `upgrade`、`rollback`、`bench`、正式安装命令、产品 `tun`、look-site 探测或自动防火墙改动 |
| 服务端 | 严格 v1 server config、随机口令与分享 URI、仅所有者文件、前台 `serve` 与状态心跳 | `setup` 不安装/启动服务；CLI 不调用 systemctl；Linux 打包脚本仅静态检查；无签名 |
| 本地代理 | 单个无认证混合端口：SOCKS5 CONNECT + HTTP CONNECT + 单个 absolute-form 明文 HTTP 请求；经临时 TSMS/1 到 `relay` | 不支持 BIND/UDP ASSOCIATE/keep-alive/协议升级；无真实浏览器/OS 端到端；不是上游 streams 兼容 |
| UI 与分享 | 分享 URI/文件导入、覆盖确认、首次入口、口令在内存时复制导出；CLI 去密导出；`share qr` 终端/PNG | 界面没有二维码显示/扫码或分享文件保存，无加密备份；URI/二维码含明文口令；真实 OS 代理与真机 UI 未实测 |
| TUN/DNS/规则 | 仅库与适配器：TUN 设备、包管线、Dns、Rules、Routing 桥、TcpStack 终结器、FakeTcp/Carrier | 没有产品 TUN 接线或 `tun` 命令，没有路由/DNS 接管或端到端 TCP 会话；G12/G13/G14 未通过 |
| Android | 源码有 VpnService 宿主/引擎接缝 | 未注册引擎工厂；`Blocked`/`EngineUnavailable`，永不 `Running`；无 UI 集成、真机验收或签名 APK |

## 下一步

- 安装与 Linux 打包预览：[安装（当前仅从源码构建）](installation.md)。
- 命令与格式：[CLI 命令参考](cli.md)、[配置与本地数据](configuration.md)。
- 安全与故障：[故障排查](troubleshooting.md)、[安全与隐私](security-privacy.md)、[卸载、清理与恢复](uninstall-recovery.md)。
- 证据：[验证状态](verification.md)。

---

[简体中文](quick-start.md) · [English](../en/quick-start.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
