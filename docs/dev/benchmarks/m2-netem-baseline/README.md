# M2 受控网络基线：普通 v2 UDP echo（E2，2026-12-24）

> **范围声明**：这是**普通 v2 UDP echo 路径基线**，不是 G1 streams（没有 TUN/streams），不证明 G4/G5 通过，也不声明 M3 性能达标。它只能作为后续优化的同路径对照。

正式运行产物：`artifacts/m2-netem/runs/20261224-161908`（本机 gitignored），于 2026-12-24 15:19–15:25 UTC 在 E2 执行；汇总 `summary.json` 生成于 `2026-12-24T15:25:02Z`。本目录的 `summary.json`、`build-info.json`、`environment.json` 是原始副本；全部原始 JSON/日志在 `docs/dev/evidence/m2-netem-baseline`（下称“证据目录”）。

## 1. 结果摘要

- 受控路径：E2 上两个 network namespace 用 veth 连接，**双侧 egress** 各挂 `delay 60ms loss 5% rate 100mbit limit 1000`。小流量校验通过：无 netem 的 raw UDP 100/100、RTT p50 0.131 ms；加 netem 后 raw RTT p50 120.37 ms（`tc -s` 配置见 §2）。
- 正式主基线（1200B 应用 payload，**2000 pps offered**，10s 测量窗口，每后端 3 轮交替）：**C# echo 丢包中位数 73.20%、echo goodput 5.145 Mbit/s（0.643 MB/s）；Go 丢包中位数 18.72%、goodput 15.604 Mbit/s（1.951 MB/s）**。Go 的丢包与该负载下 1200B 分片的算术预期 18.55% 接近；C# 则远差于该预期，且 C# 的 qdisc drops 明显少于其应用层丢失。
- 副对照（1100B 不触发 FRAG，同 2000 pps、10s、每后端 3 轮交替）：**C# 丢包 55.33%、goodput 7.863 Mbit/s；Go 丢包 9.88%、goodput 15.863 Mbit/s**。Go 与单帧往返的算术预期 9.75% 接近；C# 仍显著额外丢失。
- **配置并非完全对等**：C# 当前普通 UDP 模式固定 `caps=0x0`；未修改的上游 Go CLI 公告 `0x19`（client）/`0x1`（server），握手协商出 `CapPQ=0x1`（尽管 fec/harq/cc/obfs/calibrate/pmtu/autotune 等均已关闭）。这是产品能力差异，不是相同协议配置的 A/B；C# vs Go 差距不能全部归因于单一实现细节。可选“强制 Go 公告 caps=0”的二次对照**未做**。
- **负载点不是容量上限**：E2 只有 1 个物理核、2 个 SMT 线程和约 951 MiB 内存。探索性校准显示 8000pps（即使线速率名义上在 100 Mbit/s 内）连 Go 参考也会被端点 CPU/排队拖垮（RTT p50≈3.9s、丢包 68%）；故正式点选 2000pps，在 Go 仍接近链路随机丢包预期的范围内比较。详见 §6。

### 主基线关键中位数（1200B / 2000pps，3 轮范围）

| 指标 | C# | Go |
|---|---:|---:|
| 唯一 echo / sent（每轮 sent=20000，中位数） | 5359（4242–5707） | 16256（15711–16339） |
| 应用 echo 丢包 | 73.20%（71.47%–78.79%） | 18.72%（18.30%–21.45%） |
| echo goodput（Mbit/s） | 5.145（4.072–5.479） | 15.604（14.972–15.686） |
| echo goodput（MB/s） | 0.643（0.509–0.685） | 1.951（1.872–1.961） |
| RTT p50（ms） | 203.0（202.5–206.9） | 202.0（201.0–1099.0） |
| 客户端+服务端 CPU 秒/GB | 1614.1（1502.5–2054.8） | 250.2（214.2–428.0） |
| qdisc drops 合计（client+server） | 2279（1812–2369） | 3851（3735–4927） |
| 结束 RSS MiB（client / server） | 130.4 / 131.5 | 11.1 / 10.1 |

Go 的 r04 是唯一明显离群的一轮（RTT p50 1099 ms、总 CPU 8.07 s）；其余两轮 Go RTT p50 201–202 ms、CPU 4.20–4.88 s。C# 的 r01 也有偏高的 p95（594.8 ms，其余两轮 298.8–315.7 ms）。中位数和范围都列出，未剔除任何轮次。

## 2. 受控路径与生效证据

```text
ns tsubasa-client (10.77.0.1/24)                 ns tsubasa-server (10.77.0.2/24)
  NetemBench load --UDP--> 10.77.0.1:17301          TsubasaSharp.Cli server 或 Go server: 10.77.0.2:17300
  C#/Go client: 10.77.0.1:17301                     server --UDP--> 127.0.0.1:17302 (NetemBench echo)
      | tsubasa-vcli (veth)  <=== veth pair ===>  tsubasa-vsrv (veth) |
      +-- egress netem (delay/loss/rate) on vcli    egress netem on vsrv --+
```

- netns/veth 名固定且带 `tsubasa-` 前缀：`tsubasa-client`、`tsubasa-server`、`tsubasa-vcli`、`tsubasa-vsrv`。不修改默认路由、DNS、防火墙或系统服务。
- 双侧 root netem 参数（JSON 解析）：client 侧 `delay.delay=0.06s`、`loss-random.loss=0.05`、`rate.rate=12500000` bytes/s、`limit=1000`；server 侧同样；jitter=0、correlation=0、overlimits=0。qdisc 由 setup 一次建立后在各轮沿用（无每轮重置），内核随机种子记录为 client `13404803767524658701`、server `6885718900677598054`。
- 生效证据（正式运行 setup 后、流量前的 `tc -s` 快照原文，文件：证据目录 `preflight/qdisc-client-initial.txt` 与 `qdisc-server-initial.txt`）：

```text
qdisc netem 8009: root refcnt 3 limit 1000 delay 60ms loss 5% rate 100Mbit seed 13404803767524658701
 Sent 0 bytes 0 pkt (dropped 0, overlimits 0 requeues 0)
 backlog 0b 0p requeues 0
qdisc netem 800a: root refcnt 3 limit 1000 delay 60ms loss 5% rate 100Mbit seed 6885718900677598054
 Sent 0 bytes 0 pkt (dropped 0, overlimits 0 requeues 0)
 backlog 0b 0p requeues 0
```

（对应 JSON 在 `preflight/qdisc-client-initial.json`、`preflight/qdisc-server-initial.json`；每轮 `measurement_begin` 与 `drain_end` 的 begin/end 快照在 `rounds/<round>/snapshots/`，例如 r03 的 client qdisc 快照 `Sent 53836134 bytes 78740 pkt (dropped 4162)` → `Sent 74292758 bytes 108698 pkt (dropped 5761)`，可直接核对 `qdisc_drops_client=1599`。）

### 预检门禁结果（正式运行）

| 预检 | 唯一 echo / sent | echo 丢包 | RTT p50（ms） | RTT p95（ms） | invalid | qdisc drops 合计 | 结论 |
|---|---:|---:|---:|---:|---:|---:|---|
| raw-no-netem（原始 UDP，不经隧道） | 100 / 100 | 0.00% | 0.131 | 2.223 | 0 | —（无 netem） | 通过；无 netem 路径可用 |
| tunnel-no-netem-csharp（C# 隧道，100pps） | 200 / 200 | 0.00% | 4.47 | 83.92 | 0 | 0 | 通过；隧道基本往返可用 |
| raw-netem（原始 UDP，双侧 netem） | 91 / 100 | 9.00% | 120.37 | 120.73 | 0 | —（经 veth egress） | 通过；p50≈120ms，5%×2 跳随机丢包 |
| smoke-csharp（C# 隧道，100pps） | 165 / 200 | 17.50% | 209.64 | 616.47 | 0 | 36 | 通过；所有门禁满足 |
| smoke-go（Go 隧道，100pps） | 171 / 200 | 14.50% | 120.63 | 148.97 | 0 | 29 | 通过；所有门禁满足 |

门禁：raw-no-netem p50≤50ms 且 0 丢包；raw-netem p50∈[100,300]ms；两个 netem smoke p50≥80ms、invalid=0、unique>0。全部通过；完整预检日志在证据目录 `preflight/`。

## 3. 被测构建与主机环境

| 项 | 值 |
|---|---|
| 仓库 HEAD（正式构建时） | `51c049d7e18d9134cfc676795fe2200a01284957` |
| 构建时工作树状态 | 无 tracked 修改；`build-info.json` 的 porcelain 仅列出未跟踪项（含本 harness/NetemBench、其他并行工作目录；不影响本次构建的 CLI/依赖项目）。完整列表见 `build-info.json` |
| 上游 | `C:/CaChe/tsubasa-ref` 只读，HEAD `808c8d6b231d4e1fc29f75843717d72ce63227ff`，工作树干净；stock 未修改 |
| .NET | SDK 11.0.101；runtime 11.0.1；Linux x64 self-contained 发布（`PublishSingleFile=false`，RuntimeIdentifier=linux-x64，Release，`DebugType=None`） |
| Windows 构建侧 | Windows 10 x64（NT 10.0.19045），PowerShell 7.6.9；`dotnet` 11.0.101；Go 宿主 `go1.27.1 windows/amd64`，模块有效 toolchain `go1.27.3`；`GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build -trimpath` |
| E2 主机（环境采集） | Ubuntu 26.04.1 LTS，kernel `7.0.0-1015-oracle` x86_64（`#16-Ubuntu SMP PREEMPT Mon Oct 19 20:02:48 UTC 2026`）；KVM 客户机 |
| E2 CPU / 内存 | AMD EPYC 7551，2 vCPU = **1 物理核 2 线程**（1 socket、1 core、2 threads/core）；`MemTotal 974044 kB`，`MemAvailable 207576 kB`，swap 2 GiB（`SwapFree 1082112 kB`）；采集时 loadavg `0.81 0.72 0.65` |
| E2 工具与 sysctl | Python 3.14.4；iproute2 6.19.0（ip/tc, libbpf 1.6.3）；`net.core.rmem_max=wmem_max=4194304`，`net.core.netdev_max_backlog=1000`；`CLK_TCK=100`（环境文件内置 `lscpu.txt`/`meminfo.txt`） |

二进制 SHA-256（`binary-sha256.json`；路径为 E2 运行时路径）：

| 二进制 | 字节数 | SHA-256 |
|---|---:|---|
| C# CLI apphost (`/tmp/tsubasa-netem/bin/cli/TsubasaSharp.Cli`) | 32288 | `b6cf59d0174b65743e794c888b839d84d2295315f7818db3f78922f9f2af3101` |
| NetemBench (`/tmp/tsubasa-netem/bin/netembench/TsubasaSharp.NetemBench`) | 32288 | `6bd844488af3a794a4404740996e98b8ebc2a8c902bebd6663922b85b491c971` |
| 上游 Go client (`/tmp/tsubasa-netem/bin/go/tsubasa-client`) | 13217321 | `f4721809bb4dd83282f04cadcc3964bba06b7858f89647d0cb1fb72c01cd04c0` |
| 上游 Go server (`/tmp/tsubasa-netem/bin/go/tsubasa-server`) | 11041736 | `541194b053e4cf7618371f63b66133e04d371c6a4084cb5ebb7010b8d2a55fc3` |

说明：SHA 是 apphost 的哈希；.NET managed DLL（`TsubasaSharp.Cli.dll` 等）与 runtime 随 manifest 一并发布。完整发布命令在 `build-info.json` 的 `build_commands`，构建日志在证据目录 `controller/build-logs/`。Go 的 `-trimpath` 构建二进制不含上游源码；上游源码仅通过 `git archive` 暂存在 gitignored `benchmarks/tmp/tsubasa-netem-upstream-808c8d6b231d` 用于编译，本证据不复制上游源码。

### 后端命令行（对齐可关闭项）

```text
# C#（仅默认参数）
client --listen 10.77.0.1:17301 --server 10.77.0.2:17300 --password <test-password>
server --listen 10.77.0.2:17300 --upstream 127.0.0.1:17302 --password <test-password>
# stock upstream Go（可关闭项均关闭）
tsubasa-client -listen 10.77.0.1:17301 -server 10.77.0.2:17300 -password <test-password> -mtu 1200 -window none -calibrate=false -pmtu=false -fec=false -harq=false -cc=false -obfs=false -look '' -transport udp -paths 1 -reorder=false -keepalive 0 -autotune 0 -report 0
tsubasa-server -listen 10.77.0.2:17300 -upstream 127.0.0.1:17302 -password <test-password> -mtu 1200 -window none -fec=false -harq=false -cc=false -obfs=false -transport udp -reorder=false -workers 1
```

**能力差异（必须随数字一起引用）**：C# 日志显示 `capabilities=0x0` / `established ... caps=0x0`（`caps=0x0`）；Go client 公告 `0x19`、server 公告 `0x1`，协商交集中的 `CapPQ=0x1`（工作树源码 `crypto/crypto.go` 的 `CapPQ=1<<0`、`Capabilities=CapPQ|CapStream|CapDatagram`；`relay/pq.go`/`relay/peers.go` 的 Announce/negotiation）。Go CLI 没有公开参数关闭 PQ 公告；因此这是 C# 与 stock Go 的能力差异，不能把结果解读成同配置协议对照。没有做修改上游源码的“Go 公告 caps=0”secondary。

## 4. 正式主结果：1200B / 2000pps / 10s

每轮新起 echo、server、client；warmup 2s、settle 1s、测量发送 10s（`PHASE measurement_begin` 后等控制器快照并写 `GO`；`elapsed_seconds` 按首末次发送计，不含 drain）、drain 2s。顺序 C#→Go→C#→Go→C#→Go（r01–r06）。每轮 `sent=20000`。

### 4.1 每轮性能

| 轮次 | 后端 | 唯一 echo / sent | 应用 echo 丢包 | echo goodput (Mbit/s) | RTT p50 (ms) | RTT p95 (ms) | 实测 pps |
|---|---|---:|---:|---:|---:|---:|---:|
| r01-csharp | C# | 4242 / 20000 | 78.79% | 4.07 | 206.9 | 594.8 | 1999.7 |
| r02-go | Go | 16256 / 20000 | 18.72% | 15.60 | 202.0 | 304.1 | 1999.8 |
| r03-csharp | C# | 5359 / 20000 | 73.20% | 5.14 | 202.5 | 315.7 | 2000.1 |
| r04-go | Go | 15711 / 20000 | 21.45% | 14.97 | 1099.0 | 1716.1 | 1985.4 |
| r05-csharp | C# | 5707 / 20000 | 71.47% | 5.48 | 203.0 | 298.8 | 2000.1 |
| r06-go | Go | 16339 / 20000 | 18.30% | 15.69 | 201.0 | 285.3 | 2000.1 |

### 4.2 每轮资源与 qdisc

| 轮次 | CPU 秒（client + server） | CPU 秒/GB | qdisc drops（client / server / 合计） | 结束 RSS MiB（client / server） | 结束 VmHWM MiB（client / server） | 线程数（client / server） |
|---|---:|---:|---:|---:|---:|---:|
| r01-csharp | 10.46 (6.71+3.75) | 2054.8 | 1252 / 560 / 1812 | 130.1 / 71.8 | 130.1 / 122.3 | 16 / 12 |
| r02-go | 4.88 (2.49+2.39) | 250.2 | 2020 / 1831 / 3851 | 11.1 / 9.9 | 68.9 / 68.5 | 9 / 9 |
| r03-csharp | 10.38 (6.01+4.37) | 1614.1 | 1599 / 680 / 2279 | 133.4 / 131.5 | 133.4 / 131.5 | 13 / 13 |
| r04-go | 8.07 (4.45+3.62) | 428.0 | 2707 / 2220 / 4927 | 11.8 / 10.2 | 69.6 / 69.1 | 9 / 9 |
| r05-csharp | 10.29 (6.13+4.16) | 1502.5 | 1652 / 717 / 2369 | 130.4 / 134.0 | 130.4 / 134.0 | 15 / 12 |
| r06-go | 4.20 (2.11+2.09) | 214.2 | 1904 / 1831 / 3735 | 11.0 / 10.1 | 69.5 / 69.2 | 9 / 9 |

口径：CPU 为每轮 `measurement_begin` 快照到 `drain_end` 快照之间 `client+server` 的 `/proc/<pid>/stat` utime+stime 差值（CLK_TCK=100），再除以应用层 echo payload 的十进制 GB；窗口包含 drain 等待，因此略偏保守（偏高）。qdisc drops 为两侧 `tc -s` 同一窗口的 drops 差；其中含测量流量及少量 drain 期间的回包/残留。RSS/VmHWM 来自 end 快照 `/proc/<pid>/status` 的 VmRSS/VmHWM，只是时间点采样。

### 4.3 聚合中位数（每后端 n=3；范围=min–max）

| 指标 | C# 中位数（3 轮范围） | Go 中位数（3 轮范围） |
|---|---:|---:|
| 唯一 echo（中位数） | 5359（4242–5707） | 16256（15711–16339） |
| 应用 echo 丢包 | 73.20%（71.47%–78.79%） | 18.72%（18.30%–21.45%） |
| echo goodput（Mbit/s） | 5.145（4.072–5.479） | 15.604（14.972–15.686） |
| echo goodput（MB/s） | 0.643（0.509–0.685） | 1.951（1.872–1.961） |
| RTT p50（ms） | 203.0（202.5–206.9） | 202.0（201.0–1099.0） |
| RTT p95（ms） | 315.7（298.8–594.8） | 304.1（285.3–1716.1） |
| 总 CPU 秒（client+server） | 10.38（10.29–10.46） | 4.88（4.20–8.07） |
| CPU 秒/GB | 1614.1（1502.5–2054.8） | 250.2（214.2–428.0） |
| schedstat 秒/GB | 1614.2（1488.8–2050.7） | 250.2（214.9–428.1） |
| qdisc drops 合计 | 2279（1812–2369） | 3851（3735–4927） |
| 实测 pps | 2000.1（1999.7–2000.1） | 1999.8（1985.4–2000.1） |
| 结束 RSS MiB（client / server） | 130.4 / 131.5（130.1–133.4 / 71.8–134.0） | 11.1 / 10.1（11.0–11.8 / 9.9–10.2） |
| 结束 VmHWM MiB（client / server） | 130.4 / 131.5（130.1–133.4 / 122.3–134.0） | 69.5 / 69.1（68.9–69.6 / 68.5–69.2） |

## 5. 副对照：1100B / 2000pps / 10s（不触发 FRAG）

同一正式运行内紧接着执行 s01–s06，每后端 3 轮交替，参数同主基线仅 payload 改为 1100B。1100B 装入单帧（每方向一个 wire 数据报），理想 echo 成功率 `0.95^2=0.9025`（丢包 9.75%）；1200B 分两帧每方向、理想成功 `0.95^4≈0.8145`（丢包 18.55%）。

### 5.1 每轮性能

| 轮次 | 后端 | 唯一 echo / sent | 应用 echo 丢包 | echo goodput (Mbit/s) | RTT p50 (ms) | RTT p95 (ms) | 实测 pps |
|---|---|---:|---:|---:|---:|---:|---:|
| s01-csharp-1100b | C# | 8468 / 20000 | 57.66% | 7.45 | 202.9 | 299.8 | 2000.1 |
| s02-go-1100b | Go | 18017 / 20000 | 9.92% | 15.86 | 189.3 | 205.4 | 2000.1 |
| s03-csharp-1100b | C# | 9133 / 20000 | 54.34% | 8.04 | 202.3 | 210.5 | 1999.9 |
| s04-go-1100b | Go | 18024 / 20000 | 9.88% | 15.86 | 201.4 | 393.0 | 2000.2 |
| s05-csharp-1100b | C# | 8935 / 20000 | 55.33% | 7.86 | 200.9 | 301.8 | 2000.1 |
| s06-go-1100b | Go | 18075 / 20000 | 9.63% | 15.91 | 183.8 | 205.2 | 2000.1 |

### 5.2 每轮资源与 qdisc

| 轮次 | CPU 秒（client + server） | CPU 秒/GB | qdisc drops（client / server / 合计） | 结束 RSS MiB（client / server） | 结束 VmHWM MiB（client / server） | 线程数（client / server） |
|---|---:|---:|---:|---:|---:|---:|
| s01-csharp-1100b | 8.53 (5.99+2.54) | 915.7 | 723 / 467 / 1190 | 130.6 / 131.6 | 130.6 / 131.6 | 14 / 13 |
| s02-go-1100b | 4.18 (2.04+2.14) | 210.9 | 975 / 1008 / 1983 | 10.1 / 9.8 | 68.9 / 68.7 | 8 / 8 |
| s03-csharp-1100b | 8.73 (5.54+3.19) | 869.0 | 913 / 525 / 1438 | 130.4 / 130.8 | 130.4 / 130.8 | 14 / 12 |
| s04-go-1100b | 3.72 (2.27+1.45) | 187.6 | 1044 / 933 / 1977 | 9.6 / 9.7 | 69.4 / 68.9 | 9 / 9 |
| s05-csharp-1100b | 8.80 (5.22+3.58) | 895.4 | 822 / 496 / 1318 | 130.8 / 133.9 | 130.8 / 133.9 | 14 / 13 |
| s06-go-1100b | 3.70 (2.11+1.59) | 186.1 | 949 / 976 / 1925 | 9.6 / 9.7 | 69.6 / 69.1 | 9 / 8 |

### 5.3 聚合中位数（每后端 n=3；范围=min–max）

| 指标 | C# 中位数（3 轮范围） | Go 中位数（3 轮范围） |
|---|---:|---:|
| 唯一 echo（中位数） | 8935（8468–9133） | 18024（18017–18075） |
| 应用 echo 丢包 | 55.33%（54.34%–57.66%） | 9.88%（9.63%–9.92%） |
| echo goodput（Mbit/s） | 7.863（7.452–8.037） | 15.863（15.856–15.907） |
| echo goodput（MB/s） | 0.983（0.932–1.005） | 1.983（1.982–1.988） |
| RTT p50（ms） | 202.3（200.9–202.9） | 189.3（183.8–201.4） |
| RTT p95（ms） | 299.8（210.5–301.8） | 205.4（205.2–393.0） |
| 总 CPU 秒（client+server） | 8.73（8.53–8.80） | 3.72（3.70–4.18） |
| CPU 秒/GB | 895.4（869.0–915.7） | 187.6（186.1–210.9） |
| schedstat 秒/GB | 886.2（861.3–914.6） | 187.5（186.1–210.5） |
| qdisc drops 合计 | 1318（1190–1438） | 1977（1925–1983） |
| 实测 pps | 2000.1（1999.9–2000.1） | 2000.1（2000.1–2000.2） |
| 结束 RSS MiB（client / server） | 130.6 / 131.6（130.4–130.8 / 130.8–133.9） | 9.6 / 9.7（9.6–10.1 / 9.7–9.8） |
| 结束 VmHWM MiB（client / server） | 130.6 / 131.6（130.4–130.8 / 130.8–133.9） | 69.4 / 68.9（68.9–69.6 / 68.7–69.1） |

## 6. 解读与校准依据

1. **Go 在正式点接近受控链路的随机丢包预期**：1200B 主基线 Go 丢包 18.72%（中位数）vs 理论 18.55%；1100B 副对照 9.88% vs 理论 9.75%。Go 的 p50 RTT 中位数约 202 ms（1100B 为 189–201ms），高于最小网络 RTT≈120ms 的部分来自端点/负载器调度与排队；因此不能把 RTT 直接当纯链路时延。Go r04（RTT p50 1099 ms）是明显离群轮，说明这台 2 SMT 线程主机对调度干扰敏感，n=3 的范围已披露。
2. **C# 在正式点明显受端点侧限制，而不是仅由 5% netem 丢包解释**：1200B C# 应用丢包 73.20%，但 qdisc drops 仅 2279（中位数，双侧合计）；同轮 qdisc 计数为 43089 packets / 29.4 MB（client+server）。1100B C# 丢包 55.33%，qdisc drops 仅 1318。大量应用 datagram 在到达 qdisc 前或端点内部就未完成 echo；同时 C# 总 CPU 10.38 s/轮（Go 4.88 s）且 10 轮测量窗口内几乎稳定在 10.3–10.5 s。可复核的源码线索（**仅线索，非消融实验结论**）：测量所用 HEAD `51c049d7` 的 `src/TsubasaSharp.Cli/ClientRuntime.cs:108-112` 中，C# client 每个 peer 的有界出站 Channel 容量 512 且 `FullMode=BoundedChannelFullMode.DropOldest`；在入站速率超过出站处理速率时会静默丢旧包，表现为客户端侧瓶颈和额外排队。本基线没有替换/调大该队列、绑定 CPU 或做其他 A/B 来证明因果占比，因此只按观测说“端点限制，C# 侧为主”，不把源码线索写成已证实的唯一根因。
3. **为什么正式负载点是 2000pps 而不是 8000pps**：探索性校准（每点仅 1 轮/后端、3–5s 测量、不同时间点的构建）如下；原始校准结果在证据目录 `calibration/`。

| 校准目录 | 参数（测量 / warmup / settle / drain） | 构建 HEAD（见下） | 后端 | 唯一 echo / sent | echo 丢包 | echo goodput (Mbit/s) | RTT p50 (ms) | CPU 秒/GB |
|---|---|---|---|---:|---:|---:|---:|---:|
| pps2000 | 2000pps / 3s / 1s / 0.5s / 1s | `e430cdfd560e` | C# | 1114 / 6000 | 81.43% | 3.563 | 322.1 | 4443.4 |
| pps2000 | 2000pps / 3s / 1s / 0.5s / 1s | `e430cdfd560e` | Go | 4921 / 6000 | 17.98% | 15.749 | 198.3 | 210.0 |
| pps1000 | 1000pps / 3s / 1.5s / 0.5s / 1s | `7ba91091aab6` | C# | 654 / 3000 | 78.20% | 2.093 | 510.2 | 5874.1 |
| pps1000 | 1000pps / 3s / 1.5s / 0.5s / 1s | `7ba91091aab6` | Go | 2442 / 3000 | 18.60% | 7.817 | 182.6 | 450.5 |
| pps8000 | 8000pps / 5s / 2s / 1s / 5s | `e9d6c1143c95` | C# | 1552 / 40000 | 96.12% | 2.979 | 306.2 | 4478.1 |
| pps8000 | 8000pps / 5s / 2s / 1s / 5s | `e9d6c1143c95` | Go | 12652 / 40000 | 68.37% | 23.878 | 3905.2 | 809.5 |

校准用的是正式运行之前的三个不同工作树快照（`build-info.json` 记录了当时 tracked/untracked 状态，分别有 77/64/19 项 porcelain 条目；正式运行为 HEAD `51c049d7` 且无 tracked 修改），warmup/drain 也不同，因此**不能**把它们与正式结果混做同配置对照；它们只用于选择正式 offered-load 点。观察：在 1000/2000pps，Go 的丢包/RTT 基本可解释为受控链路 + 端点调度，而 8000pps 时连 Go 也出现严重 RTT 膨胀（中位数 3.9s）和 68% 丢包，此时 E2 的 1 物理核/2 线程已被 client+server+echo+负载器争抢，测得更像主机 CPU 饱和而非受控网络。因此正式点取下限一侧仍能让参考 Go 工作的 2000pps；代价是这不是吞吐上限/容量曲线。

4. **分片效应**：1200B 与 1100B 的 Go 结果变化与“两帧 vs 单帧”的期望一致（丢包 18.72%→9.88%），C# 丢包也下降（73.20%→55.33%）但仍远高于网络理论值。这支持“额外丢包主要不是随机 netem 抽样，而是端点处理/排队”的解读；但同样没有做 C# 单帧/多帧单独消融。
5. **绝对值只适用于本口径**：echo goodput 是应用层唯一有效 echo 的 payload 字节速率，不含 tunnel 头、分片头、UDP/IP 头、控制流量、重传/修复或完整 G1 streams 的 framing；不能与 wire throughput、TCP 吞吐或 G1 stream goodput 直接比较。

## 7. 限制与未做事项

- **只覆盖普通 v2 UDP echo**；无 TUN/streams，不测 TCP/streams、不声明 G1/G4/G5/M3。
- **单机、共享资源**：load、echo、client、server 全在同一 E2 上，且 E2 只有 1 物理核/2 SMT 线程、约 951 MiB 内存；同机 CPU 争抢、调度、SMT 与外部负载耦合不可避免。不是跨机/WAN/硬件卸载结果。
- **每个负载点 n=3、单次正式运行、单一 2000pps offered-load**：没有置信区间或显著性检验；未做正式多 pps 容量曲线/饱和点/队列曲线；未做重复独立运行来检验运行间方差。Go r04 离群轮与 C# r01 p95 偏高均保留并披露。
- **后端不是同配置对照**：C# caps=0x0；stock Go 握手协商 `CapPQ=0x1`（公告与协商见 §3）。fec/harq/obfs/calibration/pmtu/cc/autotune/reorder/keepalive 等已按可用开关关闭；但没有可关闭 PQ 公告的公开 Go 参数，未做 patched Go caps=0 secondary。
- **CPU 口径**：仅 client+server 两进程 `/proc/<pid>/stat` 的 utime+stime 和（全线程、10ms tick）；不含 load 生成器、echo、内核 softirq、其他进程；窗口含 drain 等待，CPU 秒/GB 略偏高。schedstat 作为交叉检查与 tick 值一致在约 1% 内。没有测整机 CPU% 或隔离 CPU 的因果实验。
- **内存口径**：只采 begin/end 的 VmRSS/VmHWM 点位（VmmHWM 为进程生命周期峰值）；不是稳态连续曲线，不含 allocation rate、GC 次数/停顿、LOH/池、内核 socket 缓冲。C# RSS ~130 MiB 为 self-contained 运行时进程；Go ~10 MiB RSS 且 VmHWM ~69 MiB。
- **随机性**：netem 种子在 setup 时由内核选定并记录（client 13404803767524658701 / server 6885718900677598054）；各轮沿用同一 qdisc 且随机状态前进，重复整套运行不会逐包复现同样丢包模式，只保证参数/负载/序列确定。
- **负载器**：独立 C# 控制台 `TsubasaSharp.NetemBench`（零 NuGet）；`echo` 为单线程 UDP 原样回显，`load` 以 1ms 批调度（实际 pps 已记录：正式轮 1985.4–2000.1）。与客户端同机竞争 CPU；没有 socket 缓冲调优/CPU pinning/实时优先级。`actual_pps` 与 `offered_mbps` 随每轮报告。
- **证据快照**：正式构建的仓库 HEAD 为 `51c049d7`，porcelain 只有未跟踪项（不含 tracked 修改）；并行工作的其他未跟踪目录/文件被构建时列出在 `build-info.json`。apphost SHA 与 Go 二进制 SHA 已记录；.NET 依赖 DLL 的逐文件 SHA 未列出，但 build-info 记录构建命令与提交。
- **清理**：harness 和 controller 都清理了 E2；最终独立只读检查见 §8。

## 8. 复现、清理与证据索引

### 复现命令（真实执行命令）

```powershell
pwsh -NoProfile -File scripts/bench/m2-netem/run-e2.ps1 -Rounds 3 -Pps 2000 -PayloadBytes 1200 -WarmupSeconds 2 -SettleSeconds 1 -DurationSeconds 10 -DrainSeconds 2 -ShortRounds 3 -ShortPayloadBytes 1100 -EvidenceDir docs/dev/evidence/m2-netem-baseline -BenchmarkDir docs/dev/benchmarks/m2-netem-baseline
```

（这次运行外层的控制台输出同时重定向到 `artifacts/m2-netem/formal-controller-console.log`，副本在证据目录 `controller/controller-console.log`；对 docs 写入只发生在清理和采集成功之后。）脚本参数、默认值与安全约束见 [`scripts/bench/m2-netem/README.md`](../../../../scripts/bench/m2-netem/README.md)。写本文档时将控制器的默认 `-Pps` 同步为正式点 2000pps；正式运行本身用的也是显式 `-Pps 2000`。重跑时 `-EvidenceDir`/`-BenchmarkDir` 不能指向非空目录（控制器会拒绝覆盖），请换新目录标签。

### 清理与最终验证

远端 harness 的 `finally` 和控制器随后调用的 `cleanup-only` 均报告 `verified=True`（`cleanup.json` 的 checks：`owned_netns_absent`、`owned_veth_absent`、`benchmark_processes_absent`、`netns_run_dir_absent` 全为 true），控制器删除 `/tmp/tsubasa-netem` 得 `TMP_REMOVED`。正式运行 controller 验证（证据目录 `controller/cleanup-verify.txt`，2026-12-24T15:25:21Z）：

```text
VERIFY_UTC=2026-12-24T15:25:21Z
NETNS_BEGIN
NETNS_END
LINKS_BEGIN
LINKS_END
PROCS_BEGIN
PROCS_END
QDISC_BEGIN
QDISC_END
TMPDIR_STATE=ABSENT
NETNS_DIR_STATE=ABSENT
```

文档完成后又做了一次独立只读 SSH 复核（不依赖 harness；结果文件 `final-cleanup-verify.txt`）：命令为 `ssh -i "<ssh-key-path>" -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes <ssh-target> '<read-only checks>'`（exit_code=0；完整命令语义与输出如下）：

```text
VERIFY_UTC=2026-12-24T15:28:29Z
NETNS_BEGIN
NETNS_END
LINKS_BEGIN
LINKS_END
NETNS_DIR=ABSENT
TMPDIR_STATE=ABSENT
PROCS_BEGIN
PROCS_END
HOST_TSUBASA_QDISC_BEGIN
HOST_TSUBASA_QDISC_END
LOADAVG=0.17 0.84 0.91 1/237 471480
```

其中 `NETNS`/`LINKS`/`PROCS`/`HOST_TSUBASA_QDISC` 四段均为空（无 `tsubasa-*` netns/veth/进程/qdisc），`/var/run/netns` 与 `/tmp/tsubasa-netem` 均不存在。读远端检查覆盖 `ip netns list`、`ip -o link show` 过滤 `tsubasa-`、`ps -eo pid,args` 匹配 `TsubasaSharp|tsubasa-client|tsubasa-server|NetemBench`、`tc qdisc show` 过滤 `tsubasa`、`test -e` 两个目录以及 `/proc/loadavg`。E1 全程未访问。

### 证据索引

- `summary.json`：完整机器可读汇总（schema `tsubasa-netem-summary/1`；含所有轮指标、预检、配置、构建信息、清理字段）。
- `build-info.json`、`environment.json`、`environment/`（lscpu/meminfo/os-release 原文）、`binary-sha256.json`。
- `harness.log`（远端全程日志）、`controller/remote-run.log`、`controller/cleanup-only.log`、`controller/cleanup-verify.txt`、`controller/remote-remove.log`、`controller/controller-console.log`、`controller/build-logs/`、`controller/controller-logs/`。
- `preflight/`：raw/tunnel smoke 的 `report.json`、`load.log`、client/server/echo 日志、begin/end 快照、qdisc 初始与运行快照。
- `rounds/r01-csharp/` … `r06-go/`、`rounds/s01-csharp-1100b/` … `s06-go-1100b/`：每轮 `report.json`（`tsubasa-netem-load/1`）、`result.json`（参数、argv、退出码、强制终止、快照路径）、`load.log`、`client.log`、`server.log`、`echo.log`、`snapshots/begin.json`/`end.json` 及每侧 qdisc JSON/txt。
- `calibration/pps1000/`、`pps2000/`、`pps8000/`：探索性校准的原始结果副本（非正式，n=1/后端；各自 `summary.json` 与日志）。
- `cleanup.txt`、`cleanup.json`、`final-cleanup-verify.txt`：清理和最终只读验证原文。

### 执行状态（真实结果分类）

| 类别 | 内容 |
|---|---|
| **通过** | 正式运行：构建、上传、E2 setup、全部预检门禁、r01–r06（1200B）与 s01–s06（1100B）共 12 轮、汇总、cleanup-only 复验、结果下载、docs 复制、controller 独立清理验证、文档后只读 SSH 复核；控制器在失败一轮后修正参数前缀校验并重新启动，最终 exit 0。 |
| **探索性通过（非正式）** | 校准 pps2000、pps1000、pps8000 各 1 轮/后端（参数见表），用于选择正式负载点；不参与正式中位数。 |
| **失败/已修复（不计入正式结果）** | harness 开发期间：dev #1 因无 netem 预检快照强制要求 netem 失败；dev #2 遇 SSH `Connection closed by remote host` 中断（非 OOM，harness 信号清理）；修复为容忍 noqueue、清理 `/var/run/netns` 前 umount、marker 去 CRLF、controller 改为 detached 运行+轮询+SSH 重试。另一次正式启动在参数校验阶段因 `EvidenceDir` 前缀检查过严被拒绝，未创建任何远端资源；修正后重跑成功。 |
| **未做/未验证** | G1 streams/TUN；G4/G5；M3 性能达标；patched Go caps=0 二次对照；正式多负载点容量曲线；长跑/内存分配率/GC 曲线；逐项 CPU 亲和性或队列消融；跨主机/WAN。 |
