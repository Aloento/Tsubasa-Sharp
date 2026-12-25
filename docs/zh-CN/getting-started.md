# 快速开始

**简体中文** | [English](../en/getting-started.md) · [项目 README](../../README.zh-CN.md)

本演练将设置 Tsubasa-Sharp 服务端、连接桌面客户端，并验证流量能够通过。Android 提供 VPN 服务客户端；iOS IPA 是仅界面的构建，没有隧道引擎。请参见[客户端](client.md)。完成首次连接后，如需生产环境的服务管理，请阅读[服务端](server.md)。

## 选择安装方式

| 你的情况 | 推荐路径 |
| --- | --- |
| Windows 服务端 | GitHub Releases 中的服务端一键安装脚本，或用于手动设置的服务端归档包 |
| 带 systemd 的 Linux 服务端 | 服务端一键安装脚本，或归档包加 `install.sh` |
| Windows、Linux 或 macOS 桌面 | GitHub Releases 中的桌面归档包或安装脚本 |
| Android 手机 | 通用 APK，内含使用 VPN 服务的隧道客户端，通过侧载安装 |
| iPhone 或 iPad | 仅界面的自签名 IPA，需手动侧载；尚无 iOS 隧道引擎 |
| 服务器、容器或脚本 | Windows 或 Linux 的服务端归档包（包含 CLI 二进制），或独立的 macOS arm64 CLI 归档包 |

请从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases) 下载。文件名可能因发布版本而异，请查看发布说明。运行任何安装脚本之前，请先校验发布的校验和。在 Windows 上，桌面与服务器安装脚本都按用户运行；服务端安装脚本会注册一个按用户后台计划任务，并在登录时启动服务端。Linux 服务端安装脚本需要 root 权限，因为它要写入 systemd 单元和服务端配置。

## 1. 启动服务端

### 最简单的路径：一键安装脚本

运行发布页附带的 Windows 或 Linux 服务端安装脚本。安装脚本会选择匹配的服务端归档包，安装可执行文件，在 Linux 上配置 systemd 服务，在 Windows 上配置登录时启动的按用户后台计划任务，并打印客户端所需的连接信息。提供英文与简体中文两种脚本。Linux 上请使用 `sudo`；在 Windows 上该任务属于当前用户，不是 Windows 服务。运行前请先审阅脚本内容。

请妥善保管打印出的**分享 URI**。其中包含生成的密码，获得它即可完全访问中继。

### 手动 Linux 路径

在带 systemd 的 Linux 主机上：

```sh
# 先将服务端归档包及其校验文件下载到当前目录
sha256sum -c <archive-checksum-file>
mkdir tsubasa-server && tar -xzf <server-archive> -C tsubasa-server
cd tsubasa-server
sha256sum -c SHA256SUMS
sudo ./install.sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
sudo tsubasa-sharp doctor
```

把尖括号占位符替换为发布版本中的文件名与版本号。`install.sh` 会复制二进制、单元文件与卸载脚本，但本身不会启动或启用服务。`setup server` 写入配置并打印保密的连接材料。`rollout bootstrap` 启动服务并执行状态检查。如果服务器需要开机自启，随后运行 `sudo systemctl enable tsubasa-sharp.service`。

### 手动 Windows 路径

将 Windows 服务端归档包解压到你控制的目录，并在终端中运行其中的 `tsubasa-sharp.exe`：

```powershell
.\tsubasa-sharp.exe setup server --port 443 --host vpn.example.com
.\tsubasa-sharp.exe serve --config <path-to-server.json>
```

`setup server` 会打印配置文件路径。前台的 `serve` 在终端关闭时停止；如需注册按用户后台计划任务 `Tsubasa-Sharp Server`，请使用归档包中的 `install-server.ps1` 或 Windows 一键安装脚本。它在该用户登录时启动，不是 Windows 服务。

### 最小本地测试

如果只想在一台机器上试用各个部分，而不需要公网服务器：

```sh
tsubasa-sharp setup server --port 443 --host 127.0.0.1 --config server.json
tsubasa-sharp serve --config server.json --state-file state.json
```

生成的 `server.json` 包含随机密码。请把该文件当作机密。`serve` 在标准错误输出中记录状态，并更新供 `status` 读取的状态文件。

## 2. 连接客户端

### 桌面 GUI

1. 启动桌面应用并打开 **配置档案** 页面。
2. 导入服务端提供的分享 URI，或创建配置档案并输入服务器主机、端口与密码。
3. 密码可以直接输入掩码框，也可以稍后通过配置档案指定的环境变量提供（默认为 `TSUBASA_PASSWORD`）。配置档案文件本身从不保存密码。
4. 选择该配置档案并点击 **启动**，先做一次仅本地的检查。如果要将 HTTP/HTTPS 经由客户端本地代理转发，请先打开**设置**并点击**启用系统代理**（也可以在会话运行期间启用）；启动前没有单独的捕获模式选择器。
5. 在仪表盘或连接日志中确认引擎正在运行。如果系统代理设置失败，客户端会报告错误并恢复之前的代理配置。

桌面 GUI 目前不提供 TUN 捕获。有关每种捕获模式覆盖与不覆盖的内容，请参见[客户端](client.md)。

### CLI 本地代理

对于已发布的 CLI，或从源码构建之后：

```sh
export TSUBASA_PASSWORD='the-password-from-setup'
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080
```

把支持 SOCKS5 或 HTTP 代理的应用指向 `127.0.0.1:1080`。此监听器没有身份验证，请让它只监听回环地址。使用 `tsubasa-sharp status --json` 查看服务端状态文件，使用 `tsubasa-sharp doctor` 检查本地运行时。

## 3. 依赖前先验证

- **本地安装：** 运行 `tsubasa-sharp version` 与 `tsubasa-sharp doctor`。`doctor` 只执行离线检查，不会联系已配置的服务器。
- **服务端状态：** 在 Linux 上，`systemctl status tsubasa-sharp.service` 与服务端状态文件显示 `serve` 是否正在运行。“运行中”状态意味着进程写入了近期心跳，并不代表每条网络路径都正常。
- **端到端流量：** 通过客户端代理加载一个页面，或查看仪表盘计数器。对于 TUN，请确认路由与 DNS 指向隧道；参见 [CLI 参考](cli.md) 与[运维与故障排查](operations.md)。
- **防火墙：** 放行服务端的 UDP 端口。`setup server` 与 `serve` 不会修改防火墙规则，安装脚本也不会自动开放端口。

## 遇到问题时

- 客户端无法连接服务端：确认对外公布的主机与端口、UDP 可达性，以及服务正在运行。`doctor` 无法检测远程防火墙。
- 配置档案无法加载：检查是否存在未知或缺失字段；请记住配置档案 JSON 是严格校验的。参见[配置](configuration.md)。
- 更新检查失败：没有内置的更新源。请显式提供；参见 [CLI 参考](cli.md)。
- 服务启动问题、回滚、日志与卸载步骤：参见[运维与故障排查](operations.md)。

下一步：阅读[服务端](server.md)了解服务运维，或阅读[客户端](client.md)了解各平台细节。
