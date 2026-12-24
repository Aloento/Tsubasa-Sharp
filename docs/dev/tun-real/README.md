# 真实 Linux TUN → VpnHood.Net.TcpStack → TCP Stream 回显

| 项 | 内容 |
| --- | --- |
| 状态 | **通过**：在 Linux x64 的真实 TUN 上完成 `TUN 原始 IP 包 → VpnHood.Net.TcpStack 9.1.908 → ITcpListener → Stream` 握手与回显；4 次运行全部 PASS |
| 日期 | 2026-12-24（E2 UTC 00:25–00:32） |
| 关联 | [TUN 栈 ADR](../adr/tun-stack.md)（§4.2 的真实 TUN 闸门）、[内存链路 spike](../tun-spike/README.md)、PLAN §5.5、§5.7、§6.4 |
| 运行环境 | 仅 E2：`<ssh-target>`（Ubuntu 26.04.1 LTS，kernel `7.0.0-1015-oracle` x86_64，Python 3.14.4，.NET 11.0.1 自包含 linux-x64） |
| 代码 | [`scripts/tun-real-example/`](../../../scripts/tun-real-example/) |
| 证据 | `docs/dev/evidence/tun-real-*`（见 §6） |

> **范围**：本文补齐的是“至少一个桌面平台完成真实 TUN → 读 IP 包 → 候选栈 → `Stream` 握手与回显”这一 M0 闸门（Linux x64，隔离 /30 本地 TUN）。它不表示 M0 G0 的其他项（性能、平台矩阵、发布形态等）已经通过，也不是生产采用批准；Windows 真实 TUN（原 ADR §4.2 的阻塞）、macOS、Android、NativeAOT、LGPL 合规复核仍未验证，详见 §5。

## 1. 实测结果

四条运行都是真实内核 TCP socket 经 Linux 路由进入真实 `/dev/net/tun`，由 VpnHood 完成握手、`ITcpListener.AcceptAllAsync`、`ITcpClient.Stream` 回显；客户端校验回显字节与发送字节完全相等。

| 载荷 B | TUN 读/写包 | 其中 TCP 入/出包 | TUN 校验和错误（入/出） | Stream 读 / 回显 B | 客户端 | harness 用时 s | 客户端回显用时 s | 完整日志 |
| ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: | --- |
| 8,192 | 23 / 18 | 22 / 18 | 0 / 0 | 8,192 / 8,192 | exit 0，SHA 一致 | 4.273 | 1.392 | harness-8192 |
| 65,536 | 86 / 78 | 85 / 78 | 0 / 0 | 65,536 / 65,536 | exit 0，SHA 一致 | 2.403 | 0.779 | harness-65536 |
| 131,072 | 149 / 146 | 148 / 146 | 0 / 0 | 131,072 / 131,072 | exit 0，SHA 一致 | 2.664 | 0.887 | harness-131072 |
| 524,288 | 547 / 607 | 546 / 607 | 0 / 0 | 524,288 / 524,288 | exit 0，SHA 一致 | 2.990 | 1.177 | harness-524288 |

- 4 次运行合计：TUN 读 **805 包 / 771,052 B**；TUN 写 **849 包 / 763,080 B**；TCP 入/出 **801 / 849 包**；非 TCP 入 **4 包**（每次运行 1 个 ICMPv6，见 §5）；`inBadChecksums=0`、`outBadChecksums=0`；`readErrors=0`、`writeErrors=0`、`echoErrors=0`；`accepted=4`、`completed=4`、`streamBytesRead=streamBytesEchoed=729,088`；客户端 `exit 0` 四次、`interfaceRemoved=True` 四次。每条日志末尾均为 `RESULT: PASS`。
- 65536 B 那次由最终版 `run-on-e2.ps1` 端到端运行（退出码 0，随后清理校验 PASS）；其余三次为手工部署运行。四次的基线/结束快照在 §3、§6。
- 表中 `harness 用时` 是 harness 进程从启动到清理结束的时间（含启动、TUN/ip 配置、0.5 s 收尾等待），`客户端回显用时` 是 Python 从 `connect()` 到读到 EOF 的时间；**不是吞吐/性能基准**。
- 回显载荷的 SHA-256（客户端打印的 `payload_sha256` 与 `ECHO-MATCH sha256` 相同）：

```text
8192   518360c94c7f4d6508e61aa7da309d388568ae798cfd89e2024b129556e60bee
65536  5d683f2ab51065db7a6cbee97910f9319aa5d3328558c504219c880aeb6d2e4e
131072 5cfaa5de1f6b1025186641538f98f21fdbb527a87d3d417e46e20dc5c4ad503a
524288 462575a04b784b407fef55055654d86ebab8379a3b966386a095c21ec1d1f179
```

## 2. 真实数据路径与实现

```text
Python 3: AF_INET/SOCK_STREAM（reader 线程 recv + 主线程 sendall + shutdown(SHUT_WR)）
   │ connect 10.253.0.2:29123 / send / recv       真实 Linux socket，非伪造包
   ▼
Linux 内核 TCP/IP（路由：10.253.0.0/30 dev tsubasa-m0tun scope link src 10.253.0.1）
   │ 内核把原始 IPv4 包写入 TUN 队列；用户态一次 read(2) 得到一个完整 IP 包
   ▼
LinuxTun.Read（libc open("/dev/net/tun", O_RDWR) + ioctl(TUNSETIFF, IFF_TUN|IFF_NO_PI)）
   │ PacketBuilder.Parse → 校验和/IP/TCP 日志 → ITcpStack.ProcessIncoming(packet)
   ▼
VpnHood.Net.TcpStack 9.1.908 LocalTcpStack（真实 OnPacketSend + 定时重传）
   │ ITcpListener.AcceptAllAsync → ITcpClient.Stream.ReadAsync/WriteAsync（16 KiB 缓冲回显）
   ▼
TunBridge.OnStackPacket ← 栈的 OnPacketSend(IpPacket) 回调（可能并发调用）
   │ 校验和日志 → 加锁 write(2) 到同一 TUN fd（一包一次 write）
   ▼
Linux 内核 → 客户端 socket 收到回显字节；客户端 FIN 后 server FIN → recv EOF → SHA-256 比对
```

实现文件（均在 [`scripts/tun-real-example/`](../../../scripts/tun-real-example/)）：

- [`LinuxTun.cs`](../../../scripts/tun-real-example/LinuxTun.cs)：P/Invoke libc `open` / `ioctl` / `poll` / `read` / `write` / `close`；`ifreq` 为 x86_64 的 40 字节布局（16 字节名称 + `short ifr_flags` 位于偏移 16）；`TUNSETIFF = 0x400454CA`；flags 为 `IFF_TUN | IFF_NO_PI = 0x1001`。`poll` 每 100 ms 回应一次取消检查，读缓冲 64 KiB。
- [`TunBridge.cs`](../../../scripts/tun-real-example/TunBridge.cs)：读 TUN → `PacketBuilder.Parse` → `ProcessIncoming`；`OnPacketSend` 回调里**先校验 IP/TCP checksum 并记日志，再写回 TUN，最后 `Dispose` 该 `IpPacket`**。`OnPacketSend` 可能并发，所以写 TUN 和对应日志用一把锁串行化。`ProcessIncoming` 的输入包由调用方 `using` 释放（栈自己复制所需数据）。
- [`Program.cs`](../../../scripts/tun-real-example/Program.cs)：TUN 配置、`LocalTcpStack`、`ITcpStack.Listen(new IPEndPoint(10.253.0.2, 29123))`、`ITcpListener.AcceptAllAsync`、每个 `ITcpClient` 的 Stream 回显任务、Python 子进程、超时/取消、`finally` 清理与 PASS/FAIL 判定。栈选项设置 `MaxConnections=16`、`AcceptQueueCapacity=16`、`IdleTimeout=30s`、`IdleCheckInterval=1s`，其余默认。
- [`client.py`](../../../scripts/tun-real-example/client.py)：真实 socket 客户端；主线程按 8 KiB 分块 `sendall`，daemon reader 线程同时 `recv`，发送完 `shutdown(SHUT_WR)`，等待 EOF 后比对完整字节和 SHA-256；不一致、超时或异常返回非 0。
- [`Log.cs`](../../../scripts/tun-real-example/Log.cs)：带相对时间的线程安全 stdout 日志。
- [`remote-run.sh`](../../../scripts/tun-real-example/remote-run.sh)：在 E2 上运行；写基线/结束后快照，`trap cleanup EXIT` 兜底 `sudo -n ip link del tsubasa-m0tun`。
- [`run-on-e2.ps1`](../../../scripts/tun-real-example/run-on-e2.ps1)：一条命令的发布/上传/运行/取证/清理辅助脚本，见 §4。

关键实现与观察：

- **没有 TUN 卸载/特殊 tweak**：只请求 `IFF_TUN|IFF_NO_PI`，没有 `IFF_VNET_HDR`，没有 `TUNSETOFFLOAD`，没有改 sysctl；`ip -d link show dev tsubasa-m0tun` 记录为 `tun type tun pi off vnet_hdr off persist off addrgenmode random numtxqueues 1 numrxqueues 1 ...`，MTU 1500。TUN 上读到/写回的都是普通 IPv4 包（≤1500 B），没有 GSO 超级包；VpnHood 在 Linux 上不需要额外设置或重配置。更详细限制见 §5。
- **真实内核握手**：以 8192 B 日志 为例，第 22 行 TUN 读到 Linux SYN，TCP options `020405B40402080A...01030307`（MSS 1460、SACK-permitted、timestamp、NOP、WS shift 7）；第 23 行 VpnHood 写回 SYN-ACK，options `020405B401030300`（MSS 1460、NOP、WS shift 0），窗口 65535；随后内核 ACK 完成握手，`ACCEPT #1 local=10.253.0.2:29123 remote=10.253.0.1:<ephemeral>`，`STREAM #1 READ` / `ECHOED` 循环，客户端 FIN 后 `STREAM #1 EOF`，栈发 FIN，客户端 `RECV EOF` 且 `ECHO-MATCH`。524288 B 运行里栈共向 TUN 写 607 个包，包含超过 64 KiB 接收窗口后的持续窗口更新/流控（不是无窗口限制的假回显）。
- **校验和**：栈的 `OnPacketSend` 输出包在写 TUN 前逐一用 `IpV4Packet.IsHeaderChecksumValid()` 和 `TcpPacket.IsChecksumValid(...)` 校验，入站 TUN 包也逐一校验并记 `ipck=ok tcpck=ok`；4 次运行 0 个 BAD。
- **TUN 运行环境**：harness 通过 `sudo -n timeout ... TunRealExample ...` 以 root 运行，因为 `TUNSETIFF` 需要 `CAP_NET_ADMIN`；uid 0 时直接调用 `ip`（否则 `sudo -n ip`）。配置只执行 `ip addr add 10.253.0.1/30 dev tsubasa-m0tun`、`ip link set dev tsubasa-m0tun mtu 1500`、`ip link set dev tsubasa-m0tun up`；`finally` 中若接口仍在则 `ip link del tsubasa-m0tun` 并验证 `ip -d link show` 返回不存在。

## 3. 环境、权限与隔离

- **本地构建机**：Windows 10 22H2 x64；.NET SDK **11.0.101**（`%USERPROFILE%\.dotnet\dotnet.exe`）。构建/发布记录见 `tun-real-build-publish.txt`：`dotnet build -c Release` 0 警告 / 0 错误；`dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishTrimmed=true -p:InvariantGlobalization=true` 退出 0，**57 个文件、21 MB**，`TunRealExample` 为 ELF 可执行文件，内含 .NET 11.0.1 运行时（E2 上没有 dotnet/go）。发布产物只留在本机 `artifacts/tmp/tun-real/`（被 `.gitignore` 的 `artifacts/` 忽略），没有提交到仓库。
- **远端基线**（每次运行的 baseline 快照）：E2 是 `<ssh-target>`，`/dev/net/tun` 为 `crw-rw-rw- root root 10,200`，`ubuntu` 可 `sudo -n`；初始接口只有 `lo`、`ens3`、`wg0`、`CloudflareWARP`；不存在 `tsubasa-m0tun`、不存在 `10.253.0.0/30` 路由、不存在 `/tmp/tsubasa-tun`；`/tmp` 为 tmpfs（约 467 MB 可用），上传后工作目录约 21 MB。
- **只新增了测试对象**：每次运行只新增 `tsubasa-m0tun`、`10.253.0.1/30` 地址、其内核直连路由 `10.253.0.0/30 proto kernel scope link src 10.253.0.1`，以及临时本地 TCP 端口 29123。没有修改默认路由、DNS、防火墙、NetworkManager、现有接口/服务、SSH/Mesh；没有执行任何安装、重启或持久化配置。
- **结束后状态**：每次运行的 after 快照（如 `tun-real-after-524288.txt`）中 `ip -br link` 与 `ip -br addr` 和 baseline **完全一致**；`ip route show table all` 唯一差异是既有 IPv6 RA 默认路由的 `expires ...sec` 倒计时（如 `8966sec` → `8962sec`）；`ip -d link show dev tsubasa-m0tun` 返回 `Device "tsubasa-m0tun" does not exist.`，`ip -4 route show 10.253.0.0/30` 为空，且无 `TunRealExample`/`client.py` 进程。三次手工运行的基线/之后快照已逐项对比（links、addrs 相同；routes 仅 RA 倒计时），65536 B 的辅助脚本运行也记录了同类快照。
- **内核 IPv6 自动行为**：每个新 TUN 接口起来后，TUN 上出现过 1 个长度 48 字节的 ICMPv6 包（`fe80::... -> ff02::2`，`proto=IcmpV6 payload=8`），属于新接口的内核 IPv6 自动配置流量；VpnHood 按非 TCP 忽略（`inNonTcp=1`）。它只发生在新建的测试接口上，随接口删除消失；测试本身只使用 IPv4。
- **最终清理**：取证并核对远端/本地日志 SHA-256（8192/131072/524288 三组，`diff` 为 `HASH-MATCH`）后，手工清理在 00:27 UTC 删除 `/tmp/tsubasa-tun` 并验证接口、路由、目录、进程均无残留（`tun-real-final-cleanup.txt`、`tun-real-post-clean-recheck.txt`）。之后测试并再次运行辅助脚本，最后清理时间为 **2026-12-24T00:31:55Z**：`/tmp/tsubasa-tun` 删除、`tsubasa-m0tun` 不存在、`10.253.0.0/30` 及所有 `10.253.`/`tsubasa` 路由条目不存在、无 `TunRealExample`/`client.py` 进程、接口列表仍只有 `lo/ens3/wg0/CloudflareWARP`；见 `tun-real-helper-final-cleanup.txt`（`HELPER CLEANUP: PASS`）。
- **pgrep 自匹配说明**：最初的 `tun-real-final-cleanup.txt` 由 `ssh host 'bash -c ...'` 执行，远端 bash 自己的 argv 里含有 `[T]unRealExample`/`[c]lient.py` 模式文本，所以那两段 `pgrep -af` 打出了当前 bash 命令行本身，不是残留进程；文件末尾已追加说明。随后用 `ssh host 'bash -s' < script`（模式不在远端 argv）重查，两项均为 `OK: no ... process`（见 post-clean-recheck）；辅助脚本的最终清理把脚本 base64 管道给 bash，也无自匹配。

## 4. 复现

以下命令在仓库根目录 `<repo>` 下执行（Windows host，PowerShell 7）。远端只应使用 E2 `<ssh-target>`，所有远端文件位于 `/tmp/tsubasa-tun`。

### 4.1 一条命令（已端到端实测）

```powershell
pwsh -NoProfile -File scripts/tun-real-example/run-on-e2.ps1 -PayloadBytes 65536 -RunLabel 65536
```

- 默认 SSH key 路径为 `<ssh-key-path>`，默认主机为 `<ssh-target>`；可用 `-KeyPath`/`-RemoteHost` 覆盖，但本任务只授权 E2。
- 脚本先检查远端必须完全干净（没有 `tsubasa-m0tun` 且没有 `/tmp/tsubasa-tun`），否则拒绝运行；然后发布 `linux-x64` 精简自包含产物，把 `publish/`、`client.py`、`remote-run.sh` 暂存为 `tsubasa-tun/` 并一次 `scp -r` 上传到 `/tmp/`；在远端执行 `remote-run.sh`；取回 `logs/`，复制为 `docs/dev/evidence/tun-real-{baseline,harness,after}-<RunLabel>`；无论成功失败都在 `finally` 中删除仅属于本任务的接口/目录并验证，写 `docs/dev/evidence/tun-real-helper-final-cleanup.txt`。只有远端运行和清理校验都通过才返回 0。
- 2026-12-24 已用上面的命令（加 `-SkipPublish` 复用刚发布的产物）实测：`PASS: helper run payload=65536 label=65536; evidence under docs/dev/evidence/tun-real-*`，退出码 0；`-SkipPublish` 只跳过本机的 `dotnet publish`，不改变上传/运行/清理步骤。完整的发布路径在手工流程中也实测过（见 build-publish 记录）。

### 4.2 手工步骤（与辅助脚本等价）

辅助脚本按下列步骤执行；下面给出可复制的 PowerShell 步骤，方便在脚本失效或要改参数时手工重放。

```powershell
$KEY = "<ssh-key-path>"
$HOST = "<ssh-target>"
$SSH = @("-i", $KEY, "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "IdentitiesOnly=yes")

# 0) 确认远端没有任何遗留（应输出 CLEAN）
ssh @SSH $HOST 'if ip link show dev tsubasa-m0tun >/dev/null 2>&1 || [ -e /tmp/tsubasa-tun ]; then echo NOT_CLEAN; else echo CLEAN; fi'

# 1) 本地构建发布（TunRealExample 是 ELF；发布目录约 21 MB / 57 个文件）
& "$env:USERPROFILE\.dotnet\dotnet.exe" publish scripts/tun-real-example/TunRealExample.csproj -c Release -r linux-x64 `
    --self-contained true -p:PublishTrimmed=true -p:InvariantGlobalization=true `
    -o artifacts/tmp/tun-real/publish/linux-x64

# 2) 暂存并一次 scp -r 上传到 /tmp/tsubasa-tun（远端只新增这一个目录）
$stage = "artifacts/tmp/tun-real/upload/tsubasa-tun"
Remove-Item -Recurse -Force "artifacts/tmp/tun-real/upload" -ErrorAction SilentlyContinue
New-Item -ItemType Directory "$stage/publish", "$stage/logs" -Force | Out-Null
Copy-Item "artifacts/tmp/tun-real/publish/linux-x64/*" "$stage/publish/" -Recurse -Force
Copy-Item "scripts/tun-real-example/client.py", "scripts/tun-real-example/remote-run.sh" $stage -Force
scp @SSH -r $stage "<ssh-target>/tmp/"
ssh @SSH $HOST 'chmod +x /tmp/tsubasa-tun/publish/TunRealExample /tmp/tsubasa-tun/remote-run.sh /tmp/tsubasa-tun/client.py'

# 3) 远端运行：harness 自己创建/配置/删除 tsubasa-m0tun；remote-run.sh 抓取基线和 after 快照，trap 兜底删除接口
ssh @SSH $HOST 'cd /tmp/tsubasa-tun && RUN_LABEL=8192 PAYLOAD_BYTES=8192 TIMEOUT_SECONDS=45 ./remote-run.sh'

# 4) 取回日志（远端文件名 baseline-<label>.txt / harness-<label>.log / after-<label>.txt）；核对后删除远端
scp @SSH -r "<ssh-target>/tmp/tsubasa-tun/logs" artifacts/tmp/tun-real/manual-fetch
ssh @SSH $HOST 'if ip link show dev tsubasa-m0tun >/dev/null 2>&1; then sudo -n ip link del tsubasa-m0tun; fi; target=$(readlink -f /tmp/tsubasa-tun); echo "resolved=$target"; [ "$target" = "/tmp/tsubasa-tun" ] && rm -rf -- "$target"'
```

- 一条运行等价于 `remote-run.sh` 内：捕获基线快照 → `sudo -n timeout ... "$BIN" --tun tsubasa-m0tun --local 10.253.0.1 --peer 10.253.0.2 --port 29123 --client /tmp/tsubasa-tun/client.py --payload <N> --timeout 45` → 捕获 after 快照 → 退出。然后清理（只针对本任务对象，先确认目标）：`if ip link show dev tsubasa-m0tun; then sudo -n ip link del tsubasa-m0tun; fi`；确认 logs 已保存在本地且校验无误后 `target=$(readlink -f /tmp/tsubasa-tun); [ "$target" = "/tmp/tsubasa-tun" ] && rm -rf -- "$target"`；最后确认接口/路由/目录/进程均不存在（辅助脚本已自动完成并写入 helper-final-cleanup）。
- 手工四次运行中，最初三次用等价的 Bash/ssh/scp 命令完成（相同的 staging 上传思路；日志在 `artifacts/tmp/tun-real/remote-logs/` 取回并核对 SHA-256），65536 B 由 `run-on-e2.ps1` 完成。

## 5. 限制与观察

- **只覆盖本测试场景**：一个本地 IPv4 `/30` TUN、`IFF_TUN|IFF_NO_PI`、无 vnet header、无 offload、无丢包/乱序注入、单连接、最多 524288 B 回显。它是 M0 真实 TUN 回显闸门，不是吞吐/延迟/并发压力或长稳测试，也没有运行上游完整测试集。
- **VpnHood 的已知能力缺口仍在**（ADR §2.5）：无拥塞控制、不协商接收窗口缩放（本次 SYN-ACK 实测 WS shift 0，对端 shift 7 被接受并应用）、无乱序重组/SACK、无 TCP timestamp、接收窗口 ≤64 KiB、无 TIME_WAIT、不处理 IPv4 分片。本测试是本地有序链路，不回填这些缺口的证据。524288 B 运行覆盖了多次窗口更新和 >64 KiB 数据，但不代表高 BDP/高丢包场景。
- **TUN offload 未测试**：本次明确没有开启 `IFF_VNET_HDR`/`TUNSETOFFLOAD`，所以内核只给它普通 IP 包且校验和有效；`ip -d link` 中出现的 `gso_max_size`/`gro_max_size` 是内核对新 TUN 设备的默认能力显示，不代表本次启用了 GSO/GRO offload（`pi off vnet_hdr off`）。未来若适配层启用 vnet header/offload，需要单独验证头部、checksum 和分段/合并。
- **Windows/macOS/Android、NativeAOT 未验证**：本证据只来自 Linux x64。Windows 真实 TUN 仍受原 ADR 的无管理员/无 Wintun 条件阻塞；原生 AOT 发布仍受本地 C++ 工具链接器阻塞；`PublishTrimmed` 自包含 CoreCLR 发布本次已运行通过，但不能当作 NativeAOT 通过。
- **一次观察**：8192 B 运行中，内核在 T+3.177 s 左右紧接 FIN 之前重发了几段已发送的数据（`harness-8192.log` 的 `TUN->STACK #11–#15`，同 seq），VpnHood 回复了重复 ACK，Stream 没有拿到重复字节，客户端 SHA-256 仍然完全匹配。该现象未进一步归因；不影响本次 PASS，但说明真实内核流量会出现重复段，应与乱序/丢包测试一起纳入后续稳定性验证。
- **权限与自动配置**：`TUNSETIFF` 需要 `CAP_NET_ADMIN`，所以本次以 `sudo -n` 运行 harness；未尝试 setcap 最小权限部署。新接口的内核 IPv6 自动配置产生 1 个 ICMPv6 包/运行（被栈忽略），且接口删除后其自动生成的 IPv6 状态一并消失。
- **没有做**：DNS/fake-IP/NAT/规则、生产 `ITcpTerminator` 适配层、多队列/多连接压测、真实 TUN 上的重传/乱序测试、Windows 真机 TUN、法务结论、仓库 commit/push。ADR 未修改；由父任务汇总更新。

## 6. 证据与源码文件

每条运行都有三份原始文件：运行前基线、完整 harness 日志、运行后快照。

| 运行 | baseline | 完整日志 | after |
| --- | --- | --- | --- |
| 8192 B | baseline-8192 | harness-8192 | after-8192 |
| 65536 B | baseline-65536 | harness-65536 | after-65536 |
| 131072 B | baseline-131072 | harness-131072 | after-131072 |
| 524288 B | baseline-524288 | harness-524288 | after-524288 |

其他证据：

- `tun-real-build-publish.txt`：本地 .NET SDK/构建/发布输出、产物大小和 SHA-256。
- `tun-real-final-cleanup.txt`：第一次手工清理原始输出（含 pgrep 自匹配说明）；`tun-real-post-clean-recheck.txt`：用 `bash -s` stdin 重查的无自匹配结果。
- `tun-real-helper-final-cleanup.txt`：最终一次（辅助脚本运行后，UTC 00:31:55）清理校验，`HELPER CLEANUP: PASS`。
- `tun-real-remote-logs-sha256.txt`：取回的原始日志 SHA-256（其中 8192/131072/524288 三组在删除远端前与远端 `sha256sum` 逐项一致；65536 为辅助脚本取回）。
- 全部源码：[`TunRealExample.csproj`](../../../scripts/tun-real-example/TunRealExample.csproj)、[`Program.cs`](../../../scripts/tun-real-example/Program.cs)、[`LinuxTun.cs`](../../../scripts/tun-real-example/LinuxTun.cs)、[`TunBridge.cs`](../../../scripts/tun-real-example/TunBridge.cs)、[`Log.cs`](../../../scripts/tun-real-example/Log.cs)、[`client.py`](../../../scripts/tun-real-example/client.py)、[`remote-run.sh`](../../../scripts/tun-real-example/remote-run.sh)、[`run-on-e2.ps1`](../../../scripts/tun-real-example/run-on-e2.ps1)。
