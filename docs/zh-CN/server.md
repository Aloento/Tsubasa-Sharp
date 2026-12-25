# 服务端

**简体中文** | [English](../en/server.md) · [项目 README](../../README.zh-CN.md)

服务端接受 v2 隧道会话，并转发 TCP 流与 UDP 数据报。发布构建面向 Linux x64/arm64 与 Windows x64/arm64；macOS arm64 提供不带后台服务的 NativeAOT 仅 CLI 归档包。Linux systemd 布局支持签名升级与回滚。在 Windows 上，服务端可以运行在按用户的后台计划任务中。

## 安装方式

| 方式 | 适用于 | 作用 |
| --- | --- | --- |
| Windows 服务端安装脚本 | 大多数 Windows 主机 | 下载或使用匹配的归档包，安装可执行文件，配置按用户后台计划任务，并配置登录时启动 |
| Linux 服务端安装脚本 | 大多数带 systemd 的 Linux 主机 | 下载或使用匹配的归档包，连同 systemd 单元一起安装，启用并启动单元，并配置服务 |
| Linux 手动归档包 + `install.sh` | 自定义布局、配置管理 | 复制发布负载、单元文件与卸载脚本；启动/启用服务与配置仍需显式执行 |
| Windows 手动归档包（也可作为安装脚本的负载） | 前台测试或计划任务设置 | 包含 `tsubasa-sharp.exe`、`install-server.ps1`、`uninstall-server.ps1` 与 `README.txt`；辅助脚本会注册按用户计划任务 |
| macOS arm64 仅 CLI 归档包 | 在 macOS 上使用 CLI | 仅 NativeAOT 可执行文件；没有 launchd 任务、服务端安装脚本或后台设置 |

服务端安装脚本提供英文与简体中文两种版本。请只从项目的 GitHub Releases 页面下载，并在运行前审阅；Linux 上安装请使用 `sudo`。确切的归档包名称随版本变化；安装脚本会选择匹配的平台构建。

### Linux 一键安装脚本

1. 从最新发布版本中下载与你语言匹配的 Linux 服务端安装脚本。
2. 使用 `sudo` 运行。它会连同 systemd 单元一起安装服务端与辅助脚本，启用并启动该单元，并配置服务。
3. 保存末尾打印的连接信息。如果跳过了自动设置，请自行运行 `sudo tsubasa-sharp setup server --port 443 --host <reachable-host>`，并按下面的说明启动服务。
4. 使用 `tsubasa-sharp status --json` 与 `systemctl status tsubasa-sharp.service` 确认。

### Windows 一键安装脚本

下载 Windows 服务端安装脚本（英文或简体中文），或使用服务端归档包中的 `install-server.ps1`，并针对应拥有该后台任务的账户运行它。它会安装 Windows 服务端二进制，注册名为 `Tsubasa-Sharp Server`、带 AtLogOn 触发器的按用户计划任务，并完成配置。该任务在该用户登录时运行 `tsubasa-sharp serve --config … --state-file …`。

这**不是 Windows 服务**：它不会出现在服务控制台中，`Get-Service` 也不会显示它。用户登录之前它不会运行。你可以在任务计划程序中查看它，或使用 `Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server'`；使用 ScheduledTasks cmdlet（例如 `Start-ScheduledTask` 与 `Stop-ScheduledTask`）启动/停止它，并用 `tsubasa-sharp status --json` 检查是否有新鲜心跳。请为当前所用的网络配置文件在 Windows 防火墙中放行 UDP 监听端口。桌面版按用户安装的 `install.ps1` 是另一个安装脚本，不会安装服务端。

### 手动安装 Linux

服务端归档包是一个扁平 tarball，包含 NativeAOT `tsubasa-sharp` 可执行文件、`VERSION`、systemd 单元、`install.sh`、`uninstall.sh`、`SHA256SUMS` 与 `INSTALL.txt`。该发行包的完整说明见 [packaging/linux/INSTALL.txt](../../packaging/linux/INSTALL.txt)。

```sh
sha256sum -c <archive-checksum-file>
mkdir tsubasa-server
tar -xzf <server-archive> -C tsubasa-server
cd tsubasa-server
sha256sum -c SHA256SUMS
sudo ./install.sh
```

默认情况下，安装脚本将带版本的负载放到 `/usr/local/lib/tsubasa-sharp/releases/<VERSION>`，让 `current` 指向所选发布版本，链接 `/usr/local/bin/tsubasa-sharp`，安装 systemd 单元，并以严格权限创建 `/etc/tsubasa-sharp`。它从不启动或启用服务、写入服务端配置、初始化 rollout 状态或更改防火墙规则。用不同版本重新运行它即可选择已安装的另一个负载。`install.sh --help` 会列出其版本、校验与暂存根目录选项。

### 手动使用 Windows

Windows 服务端归档包包含 `tsubasa-sharp.exe`、`install-server.ps1`、`uninstall-server.ps1` 与 `README.txt`。请将其解压到你控制的目录，并在终端中运行 `tsubasa-sharp.exe` 以前台使用。除非指定 `--config`，`setup server` 会把默认配置写入当前用户的本地应用数据目录。前台 `serve` 在关闭时退出。如需登录时启动，请运行 `install-server.ps1`，它会注册按用户计划任务 `Tsubasa-Sharp Server`；它不会注册 Windows 服务。macOS arm64 只有仅 CLI 的归档包：可前台运行 NativeAOT `tsubasa-sharp` 命令，或放入你自己的监督程序。

## 配置并运行

### 创建首个配置

在 Linux 上安装完成后：

```sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
```

常用选项：`--listen HOST:PORT`（默认 `0.0.0.0:PORT`）、`--name NAME`、`--config PATH`、`--uri-file PATH`、`--qr-png PATH`、`--force` 与 `--json`。`--host` 设置分享 URI 中对外公布的主机，客户端必须能够访问该地址。如果省略，`setup server` 会选择第一个可用的非回环 IPv4 地址。只要自动猜测的地址是私有地址或属于错误的接口，就应使用 `--host`。

该命令生成随机密码，写入仅所有者可读的严格 `tsubasa-sharp.server.config` v1 文件，并打印保密的分享 URI 与终端二维码。`--json` 输出永远不含机密：它返回 `shareUri: null` 与 `containsSecret: false`。如需把机密写入文件，请使用 `--uri-file`；`--qr-png` 会写入同样包含机密的二维码图片。`setup server` 不会安装服务、探测对外公布的地址或开放防火墙。

生成的配置类似下面这样（此处的密码已替换）：

```json
{
  "schema": "tsubasa-sharp.server.config",
  "version": 1,
  "mode": "relay",
  "listen": { "host": "0.0.0.0", "port": 443 },
  "advertise": { "host": "vpn.example.com", "port": 443 },
  "name": "basic-v1",
  "password": "<generated-password>",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "off"
}
```

服务端配置以明文包含共享密码。请像其他凭据一样保护它；由 `setup server` 创建时，它只有所有者可读。字段参考与校验规则见[配置](configuration.md)。

### 在前台运行

```sh
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
# 或使用非默认状态文件：
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json
```

`serve` 加载严格配置、派生 PSK、绑定 UDP 中继监听，然后服务直到被中断。它不会安装、探测或修改操作系统网络。就绪信息与错误输出到标准错误；密码从不写入日志。服务状态文件使用 `tsubasa-sharp.service-state` v1 架构，并由每五秒一次的心跳刷新。`tsubasa-sharp status --json` 读取它；退出码 0 表示成功生成报告，包括没有新鲜状态时的 `unknown`。

`serve` 只接受中继基线调优：`fecGeneration: 16`、`fecRepairs: 0`、`harq: false`、`reorder: false`。中继会话承载 TCP 流（以及面向 TUN 客户端的经认证 UDP 扩展），不使用外层 FEC 或 HARQ；其他调优会以 `E_SERVE_PROFILE_UNSUPPORTED` 失败。混淆与对外公布的名称是配置档案的一部分。如需带显式 FEC/HARQ 的简单单一上游 UDP 隧道，请改用 `server` 命令；它不能替代完整的中继。

### Linux 服务

```sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
sudo tsubasa-sharp doctor
sudo systemctl enable tsubasa-sharp.service   # 开机自启
```

打包的单元运行 `/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json`。该单元使用 `/run/tsubasa-sharp` 下的运行时目录，并且只保留绑定端口所需的能力。`rollout bootstrap` 会把已安装负载复制到 rollout 存储，记录账本，切换 `current`，启动单元，并检查其处于活动状态且正在写入新的状态文件（最多 15 秒）。它把管理员提供的本地负载作为信任根；不会获取或校验清单。它不会启用单元的开机自启。

日志输出到 journal（`journalctl -u tsubasa-sharp.service`）。安装辅助脚本不会更改防火墙规则；请用你的防火墙管理工具放行到监听端口的 UDP。`setup server` 不会测试对外公布的主机名，请从外部客户端验证。

### Windows 后台计划任务

`install-server.ps1`（Windows 一键安装脚本也使用它）注册按用户计划任务 `Tsubasa-Sharp Server`。其 AtLogOn 触发器在拥有该任务的用户登录时启动服务端；操作是 `tsubasa-sharp serve --config … --state-file …`。它不是 Windows 服务，登录前不可用。请使用任务计划程序，或 `Get-ScheduledTask`/`Start-ScheduledTask`/`Stop-ScheduledTask` cmdlet 管理它。配置通过 `setup server` 创建；安装脚本会打印或传入配置路径。请为当前所用的网络配置文件在 Windows 防火墙中放行 UDP 监听端口。Windows 没有 rollout/升级布局：要更新就安装较新的服务端归档包或安装脚本，只有在确实要重新生成配置与机密时才重新运行 `setup server`。

## 升级与回滚（Linux 服务布局）

签名升级适用于已安装的 Linux 服务端布局。请从可信的发布渠道获取发布清单 JSON 与对应的服务端归档包。清单使用 `tsubasa.release-manifest` v1 架构，包含版本、运行时标识符、制品名称、归档包的 SHA-256、发布时间以及 ECDSA P-256 签名。将可信公钥放在 `/etc/tsubasa-sharp/release-public.pem`（或传入 `--public-key`），并使用匹配的密钥 ID（默认为 `release`，或使用 `--key-id`）。校验使用该配置的信任锚；下载包内自带的清单或公钥不会被自动信任。

```sh
sudo tsubasa-sharp upgrade --manifest /path/to/<release-manifest>.json --artifact-dir /path/to/downloads
sudo tsubasa-sharp rollback
sudo tsubasa-sharp rollout status
```

`upgrade` 在解压前校验清单签名以及归档包的大小与 SHA-256，要求语义版本更新，记录日志，备份当前负载与账本，切换发布版本，重启服务并做健康检查。失败会触发自动回滚。只保留一个上一个版本；`rollback` 成功后会消耗它。全新 bootstrap 没有上一个版本。`rollout recover` 会重试或完成中断的日志操作。配置、服务端状态与数据不会被备份或迁移，rollout 也不会生成、轮换或吊销密钥。使用 `--json` 获取结构化结果。退出码 0 表示成功或已是活动版本，1 表示失败（包括不健康或已回滚的结果），2 是用法错误。

bootstrap 路径不需要清单；之后的升级与回滚则需要。在更换发布版本前，请备份 `/etc/tsubasa-sharp` 及任何自定义配置。

## 卸载

- **Linux：** 运行 `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh`。它会停止并禁用服务，移除单元、受管链接与已安装负载。默认保留 `/etc/tsubasa-sharp`；传入 `--purge` 会移除默认配置目录。`/var/lib/tsubasa-sharp/rollout` 下的 rollout 状态永远不会被卸载脚本移除。
- **Windows：** 运行 `uninstall-server.ps1`（或一键安装脚本附带的服务器卸载程序）移除按用户计划任务 `Tsubasa-Sharp Server` 与已安装的服务端文件。然后按需删除其配置目录。手动删除文件前请先停止计划任务。桌面卸载程序只移除桌面客户端与 CLI。
- **两者：** 你创建的防火墙规则不会被移除。删除目录前请备份所需内容。

## 运维限制

- 安装脚本假定 Linux 使用 systemd。没有 systemd 的主机可以在自己的监督程序中运行 `serve`，但打包的 rollout 命令期望 systemd 布局，除非你传入显式的部署路径选项。
- `serve` 不应用 FEC/HARQ 或重排。失败或过载的 UDP 路径只会丢包；请仅在受控实验中用直接的 UDP 命令。
- Windows 上的后台运行由登录触发的按用户计划任务管理，而非 Windows 服务（SCM）；签名 rollout 不覆盖 Windows。macOS arm64 构建只提供 CLI 且没有后台服务，也没有 macOS launchd 设置。
- 没有内置的 TLS 终止、ACME 客户端、Web 管理界面或多租户账户系统。每个配置文件有一个共享密码。
- 安装脚本不会开放防火墙端口，`rollout` 也不会迁移配置或检查时钟偏差。诊断方法请参见[运维与故障排查](operations.md)。
