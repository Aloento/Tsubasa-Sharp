# 快速开始

**简体中文** | [English](../en/getting-started.md) · [项目 README](../../README.zh-CN.md)

本页带你在服务端生成配置并启动中继，然后从桌面、命令行或移动设备连接它。平台能力与兼容边界的完整说明见[文档首页](index.md)。

## 环境要求

- **服务端**：Windows x64/arm64、Linux x64/arm64 或 macOS arm64。需要客户端能通过 IPv4 或 IPv6 访问你选择的监听地址与端口。Windows 与 Linux 的发布包包含服务端一键安装脚本；macOS 发布包提供命令行程序，没有附带服务安装脚本。
- **桌面客户端**：Windows x64/arm64、Linux x64/arm64 或 macOS arm64。TUN 捕获需要管理员/root 权限，以及随发布包提供的 gVisor netstack 辅助程序。
- **命令行客户端**：对应 RID 的 `tsubasa-sharp` 可执行文件。使用 TUN 时还需要同一发布包中的 `gvisor-helper`。
- **移动客户端**：Android APK，或由你自己的 Apple 签名构建的 iOS 应用（需要 Network Extension 与 App Groups 授权）。

## 启动服务端

### 一键安装脚本

发布归档的 `install-server` 目录提供简体中文与英文脚本：

- **Windows**：在提升权限的 PowerShell 中运行 `install-server-zh-CN.ps1`。脚本默认把服务端安装到 `%ProgramData%\Tsubasa-Sharp\server` 并注册为自动启动的 Windows 服务（显示名称 `Tsubasa-Sharp Server`）。`-NoService` 只解包文件，`-NoStart` 安装但不启动；`-SkipVerify` 仅用于本地开发。也可以指定 `-Port`、`-Listen`、`-HostName` 与 `-Version`。
- **Linux**：用 root 运行 `sudo bash install-server-zh-CN.sh --host vpn.example.com --port 443`。脚本校验 SHA-256 与归档内的 `gvisor-helper`，调用压缩包内的 `install.sh`，把辅助程序与 `tsubasa-sharp` 一起放到版本目录，在缺少配置时创建 `/etc/tsubasa-sharp/server.json`，再通过 `rollout bootstrap` 启动并健康检查 systemd 服务，设置开机启用。`--no-service` 只安装文件。可用 `--archive` 指定本地压缩包进行离线安装。

安装脚本不会修改防火墙或路由器端口映射，也不会替你申请证书或配置域名。请自行放行所用端口，使客户端能访问 `--host` 与端口。

### 手动运行

手动方式先由 `setup server` 生成配置，再用 `serve` 在前台运行：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

`--host` 应填写客户端实际能连接的 IPv4 地址、IPv6 地址或域名。Linux 默认配置路径是 `/etc/tsubasa-sharp/server.json`；Windows 与 macOS 默认写入当前用户的配置目录，具体路径会由命令输出。`setup server` 不修改防火墙、不安装或启动服务；控制台运行 `serve` 也不需要管理员权限。文本输出中的分享 URI 与终端二维码包含明文密码，请通过安全渠道交给客户端用户。

可选的常用参数：

- `--transport auto|udp|fake-tcp`：默认 `auto`。IPv4 监听且当前平台具备 fake-TCP 能力时，中继在同一端口同时监听 UDP 与 fake-TCP；否则只监听 UDP。
- `--uri-file PATH`、`--qr-png PATH`：把分享 URI 或二维码写入仅属主可读的文件，并减少终端上的机密输出。
- `--json`：输出不含机密的结构化结果（`shareUri` 为 `null`，不打印二维码与 URI），适合自动化脚本。

字段含义、载体选择与安装细节见[服务端](server.md)与[配置](configuration.md)。

## 连接桌面客户端

1. 从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 下载对应平台的桌面应用并解压。发布包中已经包含平台对应的 gVisor 辅助程序。
2. 在**配置档案**页面新建配置档案，填写服务器地址、端口与密码环境变量名，并设置与中继一致的协议选项；也可以导入分享 URI 或扫描二维码。配置档案文件只保存密码环境变量名，明文密码由进程从环境变量读取，或在移动端保存在系统安全存储中。
3. 在**设置**中确认**捕获方式**。全新安装默认是 **TUN**；如果当前环境没有可用的提升权限途径，或暂时不想修改系统路由，可以选**系统代理**或**无**。
4. 在仪表盘点击**启动**。使用 TUN 时，系统会请求提升权限：Windows 显示 UAC 提示，Linux 尝试 `pkexec`（失败时提示在终端用 `sudo` 启动应用），macOS 显示系统管理员授权对话框。桌面应用在提升权限的子进程中仍使用你当前用户的数据目录，因此配置档案、恢复日志与更新暂存都留在原位置。
5. 启动失败时，界面和日志会指出原因。若提示找不到 gVisor 辅助程序，确认发布包中的 `gvisor-helper` 可执行文件位于应用旁或对应的 `native/<RID>/` 目录；也可以改用**托管 netstack**。辅助程序缺失是硬错误，不会自动改用托管栈。

完整说明见[客户端](client.md)。

macOS 的 `install.zsh` 默认以 `~/.local` 为 prefix，把 CLI 安装为 `~/.local/bin/tsubasa-sharp`；已安装的桌面应用会自动在 bundle 外的这个默认位置找到它。若用非默认的 `--prefix` 安装 CLI，请在启动桌面应用前把 `TSUBASA_CLI_PATH` 设为安装后的 CLI 可执行文件路径。安装脚本会打印这条提示。

## 使用 CLI 客户端

`socks5` 与 `tun` 的 `--profile` 接受配置档案 JSON 文件的路径。可以用 `profile import` 从分享 URI 或文件创建配置档案，它会写入与桌面应用共用的配置档案目录，并返回配置档案 ID；`profile use` 只切换桌面/移动界面使用的活动配置档案，不会启动或停止任何流量。`socks5 --profile PATH` 与 `tun --profile PATH` 不读取活动指针。

```sh
# 导入配置档案；不会保存或打印密码
tsubasa-sharp profile import --file secret-share.txt --id office

# 查看已保存的配置档案与活动指针
tsubasa-sharp profile list
tsubasa-sharp profile show office

# 导出不含机密的摘要；--share-uri 会在标准输出打印包含密码的完整分享 URI
tsubasa-sharp profile export office --json
```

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