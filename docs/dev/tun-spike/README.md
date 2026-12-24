# TUN 用户态 TCP 栈无特权内存链路 spike

> **范围声明**：本目录验证的是“在内存中构造 IP 包 → `VpnHood.Net.TcpStack` → `Stream` 握手/回显/重传”的包级链路。
> 它**不创建 TUN 设备、不安装驱动、不需要管理员权限，也不代表通过了 M0 的真实 TUN 闸门**。
> 决策、完整证据、阻塞与触发条件见 [TUN 栈 ADR](../adr/tun-stack.md)。

## 文件

| 文件 | 用途 |
| --- | --- |
| [`TunStackSpike.csproj`](TunStackSpike.csproj) | `net11.0` 控制台工程；独立于仓库中央包管理，唯一直接包引用是 `VpnHood.Net.TcpStack 9.1.908`。 |
| [`Program.cs`](Program.cs) | 六项功能检查；`--memory` 进入可选内存采样。默认运行只做内存包注入。 |
| [`MemoryTcpPeer.cs`](MemoryTcpPeer.cs) | 进程内对端：用 `VpnHood.Net.Packets.PacketBuilder` 构造 IPv4/IPv6 TCP 包，校验 checksum，通过 `OnPacketSend` 捕获栈输出。 |
| [`SpikeSession.cs`](SpikeSession.cs) | 一个 stack/listener/peer 会话，执行 SYN → SYN-ACK → ACK 并等待 accept。 |
| [`MemoryProbe.cs`](MemoryProbe.cs) | 可选的粗粒度内存采样：已建立连接、未读数据缓冲、Default 与 Ios preset。 |

## 环境（实测）

- 日期：2026-12-24；工作目录 `<repo>`。
- OS/运行时：Windows 10.0.19045（Windows 10 22H2），X64；.NET SDK **11.0.101**，运行时 **11.0.1**。
- `dotnet` 不在 Bash 的 PATH 中；本机实际路径是 `%USERPROFILE%\.dotnet\dotnet.exe`。以下 PowerShell 命令用 `$dotnet`。
- 无管理员操作、无驱动安装、无 TUN 设备；本机不存在 `C:\Windows\System32\wintun.dll`。
- `dotnet workload list` 为空（无 Android/iOS 工作负载）。
- 无 Visual Studio C++ Build Tools：`vswhere.exe -all -prerelease` 返回 `[]`，未找到 `link.exe`；因此 NativeAOT 的本地链接步骤不可用（详见下文）。

## 复现功能检查

```powershell
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
& $dotnet run -c Release --project docs/dev/tun-spike/TunStackSpike.csproj
```

预期退出码 0，末尾为 `Summary: 6/6 passed`。检查内容：

| 检查 | 断言的行为 |
| --- | --- |
| `ipv4-handshake-echo-fin` | IPv4 SYN/SYN-ACK/ACK、55 B 数据回显、双向 FIN；checksum 有效，窗口 65535 B，MSS 1460。 |
| `ipv6-handshake-echo-fin` | 同样的流程走 IPv6；MSS 1440。 |
| `rto-retransmit-unacked-data` | 配置 RTO=300 ms，不 ACK 已发数据时约 305–314 ms 后观察到同序号同负载的重传。 |
| `out-of-order-no-reassembly` | 先发后一段：栈丢弃并回 duplicate ACK；只发前一段后只确认连续部分；重发后一段才交付给 Stream。证明**无乱序重组、无 SACK**。 |
| `unknown-endpoint-rst` | 释放 listener 后对原端口发 SYN：收到 RST，ACK 为该 SYN 的 seq+1；不会静默接受。 |
| `max-connections-admission` | `MaxConnections=2` 时两个 SYN 得到 SYN-ACK，第三个 SYN 得到 RST。 |

## 可选：连接/缓冲内存采样

```powershell
& $dotnet run --no-build -c Release --project docs/dev/tun-spike/TunStackSpike.csproj -- --memory
```

这项检查只建立进程内连接、发送带 PSH 的入站数据并读取 `TcpStackDiagnostics.TotalPipeBufferedBytes`。它**不是** TUN 峰值 RSS 测量，也不是泄漏测试。2026-12-24 的采样（GC 后 managed 堆增量；工作集/私有字节受 GC/OS 回收时机影响，不能直接相加）：

| 场景 | 连接数 | 已确认缓冲的入站字节 | managed 增量 | 约每连接 managed |
| --- | ---: | ---: | ---: | ---: |
| Default preset，仅已建立连接 | 512 | 0 | 1,191,568 B | 2,327 B |
| Default preset，每连接 32 KiB 未读 | 256 | 8,388,608 B | 12,499,960 B | 48,827 B |
| Ios preset，仅已建立连接 | 40 | 0 | 97,480 B | 2,437 B |
| Ios preset，每连接 8 KiB 未读 | 40 | 327,680 B | 603,632 B | 15,090 B |

原始输出保存在 `docs/dev/tun-spike/results/memory-probe.txt`。采样说明：`MemoryProbe` 只持有 `LocalTcpClient` 并让 Stream 保持未读；没有真实 TUN、真实应用、长稳运行或逐包压力。工作集的单次增量（如 Default idle +5.27 MB）也不能当作生产预算。

## 裁剪、自包含与 NativeAOT

### 裁剪 + 自包含（本机可用，实测通过）

```powershell
& $dotnet publish docs/dev/tun-spike/TunStackSpike.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishTrimmed=true -p:InvariantGlobalization=true -o benchmarks/tmp/tun-stack/publish/trimmed
& .\benchmarks\tmp\tun-stack\publish\trimmed\TunStackSpike.exe
```

- 发布退出码 0；工程仍开启 `TreatWarningsAsErrors=true`，没有裁剪警告或错误。
- 输出：**52 个文件，22,769,858 字节**（win-x64）；运行裁剪后的 exe 仍为 **6/6 passed**。
- 构建时分析器（不是 NativeAOT 产物）：`dotnet build ... -r win-x64 --no-incremental -p:EnableAotAnalyzer=true -p:EnableTrimAnalyzer=true` 得到 **0 警告 / 0 错误**。

### NativeAOT（本机阻塞）

```powershell
& $dotnet publish docs/dev/tun-spike/TunStackSpike.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishAot=true -p:InvariantGlobalization=true -o benchmarks/tmp/tun-stack/publish/aot
```

本机失败于本地工具链探测，而不是候选库的 IL 编译错误：

```text
vswhere.exe failed to locate Visual Studio with Microsoft.VisualStudio.Component.VC.Tools.x86.x64.
Ensure you have all the required prerequisites ... in particular the Desktop Development for C++ workload in Visual Studio.
```

完整输出见 `docs/dev/tun-spike/results/aot-publish-failure.txt`。需要在装有 VS C++ Build Tools（Windows）或 clang（Linux）的机器/CI 上重试才能给出 NativeAOT 产物通过的结论。

## 边界与未验证项

- **没有真实 TUN**：本机非管理员且无 Wintun 驱动；未创建、加载或安装任何 TUN/驱动。真实 `TUN 读 IP 包 → 候选栈 → Stream` 握手与回显仍需有权限的桌面测试机完成。
- **没有平台覆盖**：Linux、macOS、Android 均未构建/运行；未安装任何 workload。
- **没有 NativeAOT 产物**：上述链接工具链阻塞；只有裁剪构建、分析器与 CoreCLR 运行证据。
- **没有长稳/吞吐/峰值内存/模糊测试**：六项检查是定向行为检查，未运行上游完整测试集，也没有把本 spike 当成性能基准。
- 这个 spike 直接调用候选 API；PLAN 中的生产 `ITcpTerminator` 适配层尚未实现。

## 证据位置

最终采集脚本：`benchmarks/tmp/tun-stack/capture-results.ps1`。原始日志在 `docs/dev/tun-spike/results/`（含 `build.txt`、`framework-dependent-tests.txt`、`trimmed-tests.txt`、`trimmed-size.txt`、`memory-probe.txt`、`aot-trim-analyzer-build.txt`、`aot-publish-failure.txt`）。NuGet 包、解包文件、上游源码快照和发布产物位于 `benchmarks/tmp/tun-stack/` 下；这些临时目录都被根 `.gitignore` 忽略。
