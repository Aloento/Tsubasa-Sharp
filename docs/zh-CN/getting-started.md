# 快速开始

**简体中文** | [English](../en/getting-started.md) · [项目 README](../../README.zh-CN.md)

本页先用一条命令安装服务端或桌面应用，再带你生成配置、连接客户端并验证连通性。平台能力与兼容边界的完整说明见[文档首页](index.md)。

## 一键安装

以下入口都解析最新稳定版（非预发布）发布资产，先校验 `SHA256SUMS`，再运行归档中经过校验的安装器。桌面应用按当前用户安装，不需要管理员权限。

引导脚本显式检查重定向：只允许 HTTPS，并拒绝降级到明文 HTTP（仅经校验的本机回环开发端点可以使用 HTTP）。选择归档时，其内嵌 `VERSION` 必须与请求或推断的目标版本一致，之后才会运行安装器。Linux 服务端包装脚本在已有 rollout 账本时也会拒绝继续，并提示改用签名升级流程。

### 桌面应用

Windows（PowerShell）：

```powershell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.ps1 | iex
```

Linux：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.sh | bash
```

macOS：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.zsh | zsh
```

也可以从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 手动下载桌面发布包，覆盖 Windows x64/arm64、Linux x64/arm64 与 macOS arm64。

### 服务端

Windows（已提升权限的 PowerShell）：

```powershell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 | iex
```

Linux：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo bash
```

macOS（Apple silicon，当前用户 CLI）：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server.zsh | zsh
```

Windows 一键安装需要已提升权限的 PowerShell，默认注册自动启动的 LocalSystem 服务 `TsubasaSharpServer`。Linux 一键安装使用 `sudo`，安装并启动 systemd 单元。macOS 服务端脚本把 CLI 与配置安装到用户目录，打印在前台运行的 `serve` 命令；它不安装 launchd 守护进程，也不需要 `sudo`，默认端口为 `8443`。

Windows 的本地化 `install-server-zh-CN.ps1` 包装器含 BOM，应作为下载后的文件运行；直接 `irm | iex` 时请使用上面的英文包装器。Linux 的本地化包装器 `install-server-zh-CN.sh` 仍可作为下载文件运行。

安装脚本不会修改防火墙或路由器端口映射，也不会替你申请证书或配置域名。请自行放行所用端口，使客户端能访问 `--host` 与端口。

### 固定版本

在下载脚本前设置 `TSUBASA_VERSION` 即可固定发布版本（示例 `0.4.0` 可替换为目标版本；带或不带前导 `v` 都可）。PowerShell：

```powershell
$env:TSUBASA_VERSION = '0.4.0'
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.ps1 | iex
```

bash/zsh 把环境变量放在管道接收端；Linux 服务端的 `sudo` 场景使用 `sudo env`：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.sh | TSUBASA_VERSION=0.4.0 bash
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo env TSUBASA_VERSION=0.4.0 bash
```

## 环境要求

- **服务端**：Windows x64/arm64、Linux x64/arm64 或 macOS arm64。需要客户端能通过 IPv4 或 IPv6 访问你选择的监听地址与端口。Windows 与 Linux 提供服务一键脚本；macOS 提供当前用户 CLI 脚本，没有自动化守护进程。
- **桌面客户端**：Windows x64/arm64、Linux x64/arm64 或 macOS arm64。TUN 捕获需要管理员/root 权限，以及随发布包提供的 gVisor netstack 辅助程序。
- **命令行客户端**：对应 RID 的 `tsubasa-sharp` 可执行文件。使用 TUN 时还需要同一发布包中的 `gvisor-helper`。
- **移动客户端**：Android APK，或由你自己的 Apple 签名构建的 iOS 应用（需要 Network Extension 与 App Groups 授权）。

## 启动服务端

### 手动运行

手动方式先由 `setup server` 生成配置，再用 `serve` 在前台运行：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

`--host` 应填写客户端实际能连接的 IPv4 地址、IPv6 地址或域名。Linux 默认配置路径是 `/etc/tsubasa-sharp/server.json`；Windows 与 macOS 默认写入当前用户的配置目录，具体路径会由命令输出。`setup server` 不修改防火墙、不安装或启动服务；控制台运行 `serve` 也不需要管理员权限。文本输出中的分享 URI 与终端二维码包含明文密码，请通过安全渠道交给客户端用户。

默认 `--preset recommended`：名称 `recommended-v1`、载体 `auto`、`obfsPrefix=tls`（TLS 记录外层混淆）、FEC 16/0、关闭 HARQ 与重排、`postQuantum=require`。这要求客户端匹配 TLS 混淆并支持混合后量子（PQ）。旧版本对端或未启用 TLS 混淆的对端应在服务端使用 `--preset upstream-compatible`（别名 `basic`，关闭混淆、无 Look、`postQuantum=auto`），并在客户端选择对应的兼容初始方案或 `profile create --preset upstream-compatible`；显式 `--transport` 与 `--pq` 仍会覆盖预设值。已有显式配置不受影响。

推荐预设可选 `--look-site HOST:PORT`：保存 Look 主机名与 DNS 解析出的端点（优先 IPv4），强制关闭混淆并要求 UDP 兼容载体；它拒绝 fake-TCP、`upstream-compatible` 与 `--pq off`，且只解析端点、不探测、不回退。Look/QUIC 未经过固定上游互操作实测。

其他常用参数：

- `--transport auto|udp|fake-tcp`：默认 `auto`。IPv4 监听且当前平台具备 fake-TCP 能力时，中继在同一端口同时监听 UDP 与 fake-TCP；否则只监听 UDP。
- `--uri-file PATH`、`--qr-png PATH`：把分享 URI 或二维码写入仅属主可读的文件，并减少终端上的机密输出。
- `--json`：输出不含机密的结构化结果（`shareUri` 为 `null`，不打印二维码与 URI），适合自动化脚本。

字段含义、预设表、载体选择与安装细节见[服务端](server.md)与[配置](configuration.md)。

## 连接桌面客户端

1. 用上方一键命令安装，或从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 手动下载对应平台的桌面应用并解压。发布包中已经包含平台对应的 gVisor 辅助程序。
2. 在**配置档案**页面新建配置档案。新档案从**初始方案**中的**推荐**（默认）开始：名称 `recommended-v1`、初始地址 `127.0.0.1:443`、载体自动、TLS 记录混淆、FEC 16/0、HARQ 与重排关闭、默认无 Look 主机名。填写实际服务器地址、端口和密码环境变量名；如果服务端使用兼容上游的基线，把初始方案切到**兼容上游版本**，它会清除 Look 主机名并关闭混淆。推荐方案配合合法 Look 主机名时也会自动关闭混淆。
3. 名称、服务器地址、端口与口令等常用字段直接显示；“初始方案”只对新建档案可见，编辑既有档案时隐藏且不会静默覆盖。其余字段位于**显示高级连接选项**后；设置 ID、环境变量、FEC、HARQ/重排、载体、`upstreamStreams` 或 `lookName`，或出现校验错误时，高级区域会自动展开。也可以导入分享 URI/二维码；ID 已存在时，**另存为新档案（保留两者）**会分配带后缀的新 ID 与自己的口令并保留原档案，替换则是明确的危险操作。
4. 在**设置**中确认**捕获方式**。全新安装默认是 **TUN**（在支持的平台可用）；接口、MTU、DNS、规则与适配器选项收在**显示高级 TUN 选项**后，已保存的首选项无效时会自动展开。如果当前环境没有可用的提升权限途径，或暂时不想修改系统路由，可以选**系统代理**或**无**。
5. 在仪表盘点击**启动**。使用 TUN 时，系统会请求提升权限：Windows 显示 UAC 提示，Linux 尝试 `pkexec`（失败时提示在终端用 `sudo` 启动应用），macOS 显示系统管理员授权对话框。桌面应用在提升权限的子进程中仍使用你当前用户的数据目录，因此配置档案、恢复日志与更新暂存都留在原位置。
6. 启动失败时，界面和日志会指出原因。若提示找不到 gVisor 辅助程序，确认发布包中的 `gvisor-helper` 可执行文件位于应用旁或对应的 `native/<RID>/` 目录；也可以改用**托管 netstack**。辅助程序缺失是硬错误，不会自动改用托管栈。

完整说明见[客户端](client.md)。

macOS 的 `install.zsh` 默认以 `~/.local` 为 prefix，把 CLI 安装为 `~/.local/bin/tsubasa-sharp`；已安装的桌面应用会自动在 bundle 外的这个默认位置找到它。若用非默认的 `--prefix` 安装 CLI，请在启动桌面应用前把 `TSUBASA_CLI_PATH` 设为安装后的 CLI 可执行文件路径。安装脚本会打印这条提示。

## 使用 CLI 客户端

`socks5` 与 `tun` 的 `--profile` 接受配置档案 JSON 文件的路径。`profile create` 可按 `recommended` 或 `upstream-compatible`（别名 `basic`）预设新建档案；它只把密码的环境变量名写入档案，不读取、生成、保存或打印密码。也可用 `profile import` 从分享 URI 或文件创建档案；两者都写入与桌面应用共用的配置档案目录。当前没有活动档案时，新创建或导入的档案会成为活动档案；`profile use` 只切换桌面/移动界面使用的活动档案，不会启动或停止任何流量。`socks5 --profile PATH` 与 `tun --profile PATH` 不读取活动指针。

```sh
# 按推荐预设创建档案；默认环境变量为 TSUBASA_PASSWORD，可用 --env 覆盖
tsubasa-sharp profile create --server vpn.example.com:443 --preset recommended --name office

# 或导入分享；不会保存或打印密码
tsubasa-sharp profile import --file secret-share.txt --id office

# 查看已保存的配置档案与活动指针
tsubasa-sharp profile list
tsubasa-sharp profile show office

# 导出不含机密的摘要；--share-uri 会在标准输出打印包含密码的完整分享 URI
tsubasa-sharp profile export office --json
```

`profile create` 的 `--look-name NAME` 会关闭外层混淆；Look 使用 UDP，不能与 `fake-tcp` 组合。客户端档案不保存 PQ 策略，请使用与服务端匹配的预设与混淆设置。完整参数、JSON schema 与退出码见 [CLI 参考](cli.md)。

按配置档案中的 `passwordEnvironmentVariable` 在环境中设置密码，然后启动本地入口：

```sh
# 混合 SOCKS5/HTTP 本地代理，默认监听 127.0.0.1:1080
tsubasa-sharp socks5 --profile /path/to/profiles/office.json

# 另一个终端中通过代理访问
curl --proxy socks5h://127.0.0.1:1080 https://example.com

# TUN：默认使用 gVisor 辅助程序；需要提升权限
sudo tsubasa-sharp tun --profile /path/to/profiles/office.json --netstack gvisor
```

`socks5` 的密码来自配置档案引用的环境变量，或通过命令行选项提供。`tun` 会自动定位可执行文件旁的辅助程序；在源码工作区或自定义安装中，可以用 `--gvisor-helper PATH` 指定，或设置 `TSUBASA_GVISOR_HELPER`。`--netstack managed` 使用内置托管栈。使用 `--run-seconds` 可限定运行时长；正常退出或收到取消信号时，TUN 会恢复路由与 DNS 设置。所有命令与输出格式见 [CLI 参考](cli.md)。

## 移动应用

**Android**：安装发布包中的通用 APK（`arm64-v8a` 与 `x86_64`）。在应用中选择或导入配置档案并设为活动档案，然后点击连接；Android 会弹出 VPN 连接授权，确认后建立 `VpnService` 隧道并显示前台通知。默认同时接管 IPv4 与 IPv6，全部流量经中继。Android 不支持 fake-TCP 载体，也不支持系统代理捕获模式。

**iOS**：应用包含数据包隧道扩展。扩展要由带有 Apple 授予的 `Network Extension` 数据包隧道能力与 App Groups 的配置描述文件签名后才能启动；仓库发布的自行签名 IPA 不具备这一授权，无法建立 VPN。要实际使用，请使用自己的 Apple 开发者团队为应用与扩展两个目标签名并安装。连接后，扩展默认接管 IPv4 与 IPv6，使用内置的全代理规则，并经中继完成真实地址的 DNS 解析。详情见[客户端](client.md)。

## 验证连接

- `tsubasa-sharp status` 读取服务状态文件并报告 `stopped`、`running` 或 `unknown`。
- `tsubasa-sharp doctor` 执行离线预检，列出执行环境无法检查的项目 `notRun`。
- 使用 `socks5` 时，`curl --proxy socks5h://127.0.0.1:1080 https://example.com` 应返回目标站点内容；加 `--control` 可读取 NDJSON 事件与流量计数。
- 桌面或移动界面会显示连接阶段与错误；TUN 模式可查看恢复日志与退出时的清理结果。

下一步阅读[服务端](server.md)、[客户端](client.md)，遇到问题查看[运维与故障排查](operations.md)。
