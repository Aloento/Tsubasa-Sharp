# 六条公网链路：上游原版 vs Tsubasa-Sharp 实测报告

日期：2026-12-24（Europe/Paris 晚间；原始记录为 UTC）。状态：**正式三轮基本档测量完成，但 G2 的“性能不得低于上游、争取更高”未整体通过，G1/G4/G5/G0 也均未通过**。本报告只把这个测试轮次的事实说清楚，不把局部持平或切片包装为闸门通过。

## 1. 结论（先看限制）

- 六条指定链路均用公网地址完成：NL–E1、CN–HK（防火墙绕路）、E1–E2、CN–E1（防火墙直连跨洋）、CN–NL（普通跨洋）、NL–HK。拓扑方向见 §2；双向 TTL 路由摘要在 [routes-zh.md](routes-zh.md)。
- 正式对比：每链路 3 轮、同一脚本/载荷/参数；轮次 1、3 先上游后 Sharp，轮次 2 先 Sharp 后上游。**goodput 中位数达到≥上游的有 4/6 条**（NL–E1 100.00%、CN–HK 100.73%、E1–E2 100.20%、CN–E1 100.58%）；**未达到的有 2/6 条**（CN–NL 98.66%、NL–HK 99.93%）。达到的链路中多数只是贴近 500 pps × 1100 B 的 4.4 Mbit/s 供给上限，不能当成容量或加速优势。
- **延迟并非全面不劣于上游**：按 ping p50 中位数，NL–E1、CN–E1 的 Sharp 更低；CN–HK、E1–E2、CN–NL、NL–HK 的 Sharp 更高（如 NL–HK 241.80 对 192.33 ms）。bulk RTT p50 同样有升有降（CN–HK、NL–E1 的 Sharp 较低，CN–NL 等较高）。
- **资源效率不占优**：bulk 客户端进程 CPU 时间中位数每条链路都是 Sharp 更高（范围约 1.05–2.28 s，对上游 0.31–1.34 s）；该值含启动/预热/排空，不是归一化 CPU 秒/GB，不能单独作为 G4 结论。
- 单轮探索性饱和在 E1–E2 上：Sharp basic 重算 goodput 16.14 对上游 15.89 Mbit/s，但 Sharp 丢包 4.06%、bulk RTT p50 8.81 ms；Sharp enhanced（FEC/HARQ/重排/TLS obfs）只有 11.43 Mbit/s、丢包 20.16%、p50 86.09 ms，对上游 enhanced 16.98 Mbit/s、0% 丢包、5.33 ms 明显更差。详见 §6，仅探索性、不是正式中位数。
- 因此：**不满足“强制性能不低于上游”**，本轮没有证据说明 Sharp 已取得更高性能；如实记录差距。Pilot 中增强档在部分丢包路径曾更好，但高方差/单轮，不足以推翻正式基本档的结论。

## 2. 环境、二进制与拓扑

### 2.1 主机

| 标签 | 角色 | 系统/内核 | CPU/内存（主机报告） |
|---|---|---|---|
| CN | 防火墙出口、多数链路客户端 | Ubuntu 26.04.1 / 7.0.0-42-generic | 2 vCPU / 约 1.9 GiB |
| NL | 服务器/客户端（NL→E1、NL→HK） | Ubuntu 22.04.5 / 5.15.0 | 2 vCPU / 约 3.8 GiB |
| HK | 服务器 | Ubuntu 24.04.5 / 6.8.0 | 1 vCPU / 约 709 MiB |
| E1 | 服务器/客户端（E1→E2） | Ubuntu 24.04.5 / 7.0.0-1013-oracle | 2 vCPU / 约 950 MiB |
| E2 | 服务器 | Ubuntu 26.04.1 / 7.0.0-1015-oracle | 2 vCPU / 约 950 MiB |

链路及方向：`NL→E1`、`CN→HK`、`E1→E2`、`CN→E1`、`CN→NL`、`NL→HK`。E1/E2 的两个逻辑 CPU 已确认是同一物理核的两个 SMT 线程；其余 2 vCPU 主机不据此推断物理核数；HK 只有 1 vCPU。全部测试流量走节点的公网地址/Egress NAT，PC 上的 Cloudflare Mesh 内网未用于数据或控制；主机上存在 WARP 类接口也未作为目标路由。

### 2.2 软件与产物

- **Sharp CLI**：Linux x64 NativeAOT ELF，来自 GitHub Actions CLI NativeAOT run `51631027362`（当时提交 `88cfd13`；历史重写后旧 SHA 仅作开发标识），3,742,792 B，SHA-256 `15d2734590b2b73a0ad54226ba6471a0641ec04f274086e762317b4a170addd5`。该构建包含 v13 时点的 CLI（普通 v2 UDP、`--fec`/`--harq`/`--reorder`/`--obfs`、M3 TSMS proxy）。
- **上游原版**：`AFK-in-RL/tsubasa` main `d6cf4c093d4a83f612ddde01053c2f8f82f99070`（2026-12-24 13:10:32Z），Go 工具链 `go1.27.3`，Linux amd64 静态 ELF。client 13,217,738 B，SHA-256 `383d3d82cd1248c23f6147ba3f6db3c3d0d37723fdc600e0978a1c0d1724aa8`；server 11,042,369 B，SHA-256 `89bea56bb9c3a551961ac0264abd38e00dc358e56fa12c236e06cb3b276a1090`。可由只读 gitignored 上游副本重新构建，不把上游源码复制进本仓库。
- 测试机 Python 标准库 harness、Linux 内核原生 UDP、无额外系统调优或安装包。驱动脚本只通过 SSH 在远端运行 `/tmp/tsubasa-perf/`；每次轮次随机生成测试口令并仅保存于 0600 临时文件，通过环境变量传给两端；写日志前替换为占位符。

### 2.3 控制脚本已脱敏、可复现

公开目录 [scripts/bench/public-links](../../../../scripts/bench/public-links) 保存脱敏脚本：`perf_agent.py`（远端 serve/bench/echo）、`perf_driver.py`（六链路编排、SSH/端口/临时口令、汇总）、`make_report.py`（三轮中位数/比率）。真实连接信息不写入仓库；复现时在本地环境提供：

```powershell
$env:TSUBASA_PERF_SSH_KEY='<ssh-key-path>'
$env:TSUBASA_PERF_HOSTS_JSON='{"NL":"<host>","E1":"<host>","E2":"<host>","CN":"<host>","HK":"<host>"}'
$env:TSUBASA_PERF_PUBLIC_IPS_JSON='{"NL":"<egress-ip>","E1":"<egress-ip>","E2":"<egress-ip>","CN":"<egress-ip>","HK":"<egress-ip>"}'
$env:PERF_STAGES_JSON='[{"kind":"ping","payload":64,"count":25,"warm":3},{"kind":"bulk","payload":1100,"rate":500,"duration":6,"warmup":1.5,"window":2048}]'
$env:PERF_IMPL_ORDER='upstream,sharp'
python scripts/bench/public-links/perf_driver.py formal --links all --configs basic --out artifacts/public-links-r1
# 第二轮设 PERF_IMPL_ORDER='sharp,upstream'、第三轮设 'upstream,sharp'，输出到不同目录。
python scripts/bench/public-links/make_report.py artifacts/public-links-r1 artifacts/public-links-out  # r1/r2/r3 三目录布局见脚本
```

运行前需要把 `perf_agent.py` 放到各远端 `/tmp/tsubasa-perf/perf_agent.py`，并准备根目录和日志目录；远端允许临时 UDP 端口与控制规则由本地管理员按实际主机执行并在测试后清理。公开脚本只保留逻辑，不含真实主机/IP/密钥/口令。

## 3. 测试方法

- **每组流程**：远端启动对应实现的 tunnel server（UDP 监听，转发到本地 UDP echo），客户端连接同一 echo 服务。Sharp CLI 是惰性握手：`perf_agent.py` 先等 `ready`，由本地应用 socket 发带唯一前缀的触发报文，等已建立握手后清空接收入口，再执行测量；上游客户端等 `tunnel up`/session 后开始。此修复避免了两种客户端因启动/握手时序不同被误判为失败。
- **Ping 模式**：payload 64 B，先 3 个预热，再顺序 25 个 ping，每 ping 超时 3 s；记录 min/mean/p50/p95/p99/max 和丢失。各自独立启动 server。
- **Bulk 模式**：payload 1100 B，目标速率 500 pps，时长为预热 1.5 s、测量 6 s、窗口上限 2048，序列号与固定填充放在应用负载中；每端只统计 echo 回来的同长度报文。发送可能因调度略低于 500 pps（原始 `sent`、`actual_send_pps` 可查）。
- **公式与口径**：`loss_pct=(sent-received)/sent*100`；`goodput_mbps=received_bytes*8/min(elapsed,6)/1e6`，测量窗口结束后最多再等 4 s 收尾的迟到包计入已收字节，但不扩展分母；`received` 包含收尾成功返回的包，`unreceived_at_end` 是最终未回包数。RTT 仅统计收到且序号匹配的包。
- **统计**：每链路/实现/模式进行 3 轮；每轮先得到一个值（RTT 用该轮所有样本的 p50/p95），报告的三轮中位数是**每轮值的 median**。goodput 比率使用两实现的“三轮中位 goodput”相除，不是比率的 median。三轮 `raw-results.jsonl` 保留每轮数值和样本统计，`aggregate.json` 保留数组、中位数与比率。
- **CPU**：`client_cpu_seconds` 是远端客户端进程从启动（含 Argon2id 初始化、握手、预热、测量、等待和关闭）到被终止的 `/proc/<pid>/stat` CPU 秒数，不是纯测量段；不含服务端 CPU、内核收包和测试 harness 的 Python CPU。故只能用于发现“客户端进程开销更高”的线索，不能代替 §10.2 的 CPU s/GB。

## 4. 配置与不等价边界

- **Sharp basic**：不加 `--fec/--harq/--reorder/--obfs`；`capabilities=0x0`。这是当前 CLI 的普通 v2 UDP 基线。
- **上游 basic**：`-transport udp -mtu 1200 -window none -calibrate=false -pmtu=false -fec=false -harq=false -cc=false -obfs=false -look '' -paths 1 -reorder=false -keepalive 0 -autotune 0 -report 0 -v`（client；server 无 calibrate/pmtu/paths/keepalive/autotune/report/lookName 等选项）。上游当前 CLI 没有关闭能力公告的开关：客户端仍公告 `CapPQ|CapStream|CapDatagram`，服务端公告 PQ/Datagram，双方协商会做 PQ/Hybrid 升级；Sharp 固定 `caps=0`。**这使本次不是同能力/同代码量的 A/B**；上游多出的 PQ 协商可能影响其 CPU 与握手时延，Sharp 也没有相应算法，因此不能把差异简单归因于语言实现。
- **Sharp enhanced**（仅 pilot/探索性饱和使用）：`--fec --fec-gen 16 --harq --reorder --obfs --obfs-prefix tls`，仍是 caps=0 的自定义增强（上游对端不会协商这些能力；在同实现 Sharp↔Sharp 之间才生效）。
- **上游 enhanced**：`-fec=true -fec-gen 16 -fec-min 1 -harq=true -reorder=true -obfs=true -obfs-prefix tls -keepalive 0 ... -paths 1 -autotune 0 -report 0`，不是与 Sharp enhanced 的线级同构方案；仅作各自实现功能档的探索参考，不能作为同能力公平结论。
- 公开公网路径不是受控 `netem` 环境；丢包、路由和弹性均随时间变化（CN–HK 尤其明显）。本报告不用于 G1/G3/G4/G5 的协议受限通过判定。

## 5. 正式三轮结果（basic，均为公网）

### 5.1 goodput、丢包与是否≥上游

| 链路 | 上游 goodput 中位 (Mbit/s) | Sharp goodput 中位 (Mbit/s) | Sharp/上游 | 上游丢包率中位 | Sharp 丢包率中位 | 吞吐达到≥100% |
|---|---:|---:|---:|---:|---:|:---:|
| NL–E1 | 4.4000 | 4.4000 | 100.00% | 0.00% | 0.00% | 是 |
| CN–HK | 3.0155 | 3.0375 | 100.73% | 31.26% | 30.81% | 是 |
| E1–E2 | 4.3105 | 4.3193 | 100.20% | 0.00% | 0.00% | 是 |
| CN–E1 | 3.0389 | 3.0565 | 100.58% | 30.73% | 30.49% | 是 |
| CN–NL | 3.0712 | 3.0301 | 98.66% | 30.18% | 31.11% | 否 |
| NL–HK | 4.3985 | 4.3956 | 99.93% | 0.00% | 0.00% | 否 |

注：无丢包的三条链路均贴近 4.4 Mbit/s 的供给上限；100.00–100.20% 的差异主要是调度/供给略异，不是加速。CN–HK、CN–E1、CN–NL 两条公网路径存在约 30% 的应用层丢包（随机丢包，非本实验注入）；两者的 goodput 都在 3.0 Mbit/s 附近。

### 5.2 延迟与客户端 CPU

| 链路 | 上游 ping p50 / p95 (ms) | Sharp ping p50 / p95 (ms) | 上游 bulk RTT p50 / p95 (ms) | Sharp bulk RTT p50 / p95 (ms) | 上游 client CPU 中位 (s) | Sharp client CPU 中位 (s) |
|---|---:|---:|---:|---:|---:|---:|
| NL–E1 | 147.43 / 147.63 | 145.25 / 145.36 | 145.18 / 145.70 | 143.50 / 144.34 | 0.31 | 0.40 |
| CN–HK | 307.78 / 315.07 | 367.28 / 371.65 | 371.44 / 378.11 | 357.15 / 362.86 | 0.75 | 1.05 |
| E1–E2 | 0.50 / 0.58 | 0.61 / 0.76 | 0.58 / 2.73 | 0.64 / 1.98 | 1.34 | 2.28 |
| CN–E1 | 180.78 / 185.20 | 174.36 / 185.71 | 175.58 / 178.14 | 190.21 / 196.89 | 0.76 | 1.04 |
| CN–NL | 189.68 / 191.34 | 222.41 / 222.83 | 189.64 / 198.32 | 222.44 / 230.93 | 0.77 | 1.09 |
| NL–HK | 192.33 / 205.54 | 241.80 / 242.73 | 189.96 / 190.45 | 189.96 / 208.08 | 0.32 | 0.40 |

表里每个延迟格是该实现三轮中“每轮 RTT p50 或 p95”的中位数；完整每轮值在 [aggregate.json](aggregate.json)。CPU 时间口径见 §3，切勿把它换算为 CPU 秒/GB 或 G4 通过。

### 5.3 每轮离散性（goodput Mbit/s / loss %）

| 链路 | 上游 bulk goodput 三轮 | Sharp bulk goodput 三轮 | 上游丢包三轮 | Sharp 丢包三轮 |
|---|---|---|---|---|
| NL–E1 | 4.4, 4.3971, 4.4 | 4.3956, 4.4, 4.4 | 0, 0, 0 | 0, 0, 0 |
| CN–HK | 3.0345, 1.8055, 3.0155 | 1.8524, 3.1211, 3.0375 | 30.5938, 58.9667, 31.2604 | 57.7874, 28.877, 30.8052 |
| E1–E2 | 4.3105, 4.3883, 3.8324 | 4.1287, 4.3883, 4.3193 | 0, 0, 0 | 0, 0, 0 |
| CN–E1 | 3.1137, 3.0389, 3.0023 | 3.0815, 2.9935, 3.0565 | 29.2333, 30.7255, 31.6984 | 29.9667, 31.9667, 30.487 |
| CN–NL | 3.0712, 3.1035, 3.0155 | 3.0301, 3.036, 3.0243 | 30.1767, 29.3253, 31.4438 | 31.1104, 30.977, 31.1059 |
| NL–HK | 4.3956, 4.4, 4.3985 | 4.3677, 4.3956, 4.4 | 0.0667, 0, 0 | 0.7333, 0, 0 |

CN–HK 的三轮极不稳定：第 1 轮 Sharp 丢包 57.79% 而中游 30.59%，第 2 轮反过来上游 58.97%、Sharp 28.88%，第 3 轮两者约 31%。中位数刚好让 Sharp 的 goodput 高 0.73%，**不能**据此说稳定胜出；ping 中位数更差（367 对 308 ms）。E1–E2 的 RTT p50 Sharp 高约 0.06–0.11 ms，但 p95 反而较低；这是本地回环级差异，须结合噪声看。CN–HK ping loss 中位数上游 28%、Sharp 4%，但两方向三轮样本都很少（25 个），不能作为可靠性结论。

## 6. 探索性 pilot、饱和与调优记录（不作为正式中位数）

### 6.1 调优实际做了什么

本轮只修了测试 harness 的两个真实错误，没有取得可保留的产品性能优化收益：① Sharp 是惰性握手，早期直接等 `established` 会永远等不到；增加触发应用报文后正常。② 流量函数原先把测量窗口结束后最多 4 s 的收尾 drain 也算入 goodput/pps 分母，会把 Sharp basic 在饱和时的 goodput 从 16.14 压成 9.68 Mbit/s；正式测试前改为 `active=min(elapsed,duration)`，收尾只影响 loss/RTT，不扩大分母。旧分母下的 pilot 大多未触及收尾（无 outstanding），故影响有限，但旧 pilot JSON 的 `goodput_mbps` 原样保留并标明口径。没有证据支持把 FEC/HARQ/重排/obfs 设为默认；它们只会加重高负载时的开销。

### 6.2 Pilot（单轮、每链路 basic 与 enhanced 各测一次）

Pilot 位于 [pilot-runs.jsonl](pilot-runs.jsonl)，是 4 s/500 pps、上游先 Sharp 后的单轮；旧分母口径。观察：basic 在 NL–E1/NL–HK 约 99.9–100.1%，E1–E2 Sharp 约 98.0%（发送调度略低于目标），CN–NL 约 97.4%，CN–HK/CN–E1 Sharp 在随机丢包下反而较高；enhanced 在 CN–HK（1.481 对 1.384 Mbit/s）与 NL–HK（4.182 对 2.198）单轮更好，但在 E1–E2 ping p50 约 0.64 对 0.54 ms，且对上游 Go 的同名配置并不同能力。pilot 的单轮差异不能替代正式三轮中位数，也不能证明增强默认更好。

### 6.3 饱和探索（E1–E2，20,000 pps 供给，单轮上游→Sharp）

[sat-exploratory.json](sat-exploratory.json) 保留 4 个观测及重算公式。这是 1100 B、窗口 2048、6 s、旧分母原始记录；对 `received_bytes*8/min(elapsed,6)/1e6` 重算后：

| 配置 | 实现 | 重算 goodput (Mbit/s) | 应用丢包 | bulk RTT p50 / p95 (ms) | client CPU (s) |
|---|---|---:|---:|---:|---:|
| basic | 上游 | 15.8884 | 0.00% | 1.30 / 82.36 | 3.79 |
| basic | Sharp | 16.1407 | 4.06% | 8.81 / 89.30 | 5.83 |
| enhanced | 上游 | 16.9825 | 0.00% | 5.33 / 87.21 | 4.43 |
| enhanced | Sharp | 11.4297 | 20.16% | 86.09 / 194.87 | 6.81 |

basic 的 Sharp 交付量略高（比率约 101.6%）但以 4.06% 丢包和约 7.5 ms 更高 p50 为代价；enhanced Sharp 只有上游约 67.3%，丢包 20.16%、p50 高约 81 ms。与正式基本档一致的线索是：**Sharp 客户端处理开销/排队更高，enhanced 的额外 FEC/HARQ 在高负载下明显不占优**。E1–E2 每个端点只有同一物理核的两个 SMT 线程，harness 与 Sharp 又各占一个逻辑 CPU；不能区分是 Sharp 实现、SMT 竞争还是两者叠加，未做硬件计数器/逐线程剖析，因此不给确定因果。两者对端能力仍不同（上游 basic 也协商了 PQ），饱和结论只能作线索。下一步若要追 CPU/吞吐，需先优化 Sharp CLI 热路径与握手/Argon2 启动分摊，再在非 SMT 物理核或真实 NIC 上重测；不得降低 G2/G1/G4/G5 门槛。

## 7. 证据文件与复现

- [routes-zh.md](routes-zh.md)：六链路双向 TTL 探测脱敏摘要（12 个方向，含跳数、静默 TTL、目标跳 RTT）。原始未脱敏 traceroute 只在本地临时留存并已清除。
- [aggregate.json](aggregate.json)：每链路、每实现的三轮数组、中位数、比率及 `verdict` 布尔值。
- [raw-results.jsonl](raw-results.jsonl)：72 条提交安全的逐次观测（保留 RTT 汇总、sent/received/received_bytes、loss、goodput、active/elapsed、unreceived_at_end、client_cpu/ready_s、亲和设置等；剥离 SSH stdout/stderr 与主机信息）。
- [runs.jsonl](runs.jsonl)：72 条 driver 原始摘要行（同字段子集，另带 tag/round）。
- [pilot-runs.jsonl](pilot-runs.jsonl) 与 [sat-exploratory.json](sat-exploratory.json)：探索性单轮数据，明确标注旧分母/重算；不得当正式结果。
- 脱敏脚本与汇总生成器：[perf_agent.py](../../../../scripts/bench/public-links/perf_agent.py)、[perf_driver.py](../../../../scripts/bench/public-links/perf_driver.py)、[make_report.py](../../../../scripts/bench/public-links/make_report.py)。
- 隐私清理与服务器收尾见 [隐私清理报告](../../privacy-cleanup-zh.md) 与 [测试清理记录](../../evidence/v13-public-cleanup-zh.md)。
- 正式测量开始/结束约 18:13–18:38 UTC（三轮各约 8 分钟）；代码工作树在正式三轮开始时包含未提交的隐私清理文档/脚本改动，未在测试期间改协议/CLI 二进制；测试结束后才重建 Git 历史，所以旧提交 SHA 不再可达。

## 8. 闸门与后续

- **G2（性能不得低于上游）未通过**：2/6 goodput 中位数低于上游，且延迟/CPU 多项不占优，饱和探索的 enhanced 明显落后。不得用 4/6 goodput 达标或 pilot 的个别优势说整体达到。
- **G1/G4/G5 未通过**：本报告是无控制的公网基本档，不是 netem/Linux 受控下协议受限 goodput、CPU s/GB 或稳态分配测量；先前 E2 netem/消融的结论仍为未通过，详见 [M2 报告](../../m2-report.md) 与 [基准方法](../methodology.md)。
- 服务器已经清理并另见证据：四台服务器临时 INPUT UDP 21100 规则已删除，五台主机的临时性能目录、测试进程已清除，无持久安装；详见清理记录。原始未脱敏数据不进入仓库。