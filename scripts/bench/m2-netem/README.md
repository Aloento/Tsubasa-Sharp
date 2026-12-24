# M2 netem 受控网络基线 harness

本目录是 M2/G1/G4/G5 之前的受控网络测量预备件：在 E2（Ubuntu，2 vCPU）上用两个隔离 network namespace 与 veth 建立**普通 v2 UDP echo** 路径，双侧 egress 施加同一组 netem 参数，交错运行 C# 与上游 Go CLI 的 client/server，并收集原始报告、日志、qdisc 快照和进程 CPU 数据。

> 范围限定：本 harness 只测普通 v2 UDP echo 路径（CLI 默认模式，C# caps=0；Go 的默认公告/协商见基线文档），**不是** G1 streams 验收，**不**证明 G4/G5 通过，**不**代表 M3 性能目标。

## 文件

| 文件 | 作用 |
|---|---|
| `run-e2.ps1` | Windows 控制器：构建 linux-x64 自包含 NetemBench 与 CLI；`git archive` 只读上游到 gitignored `benchmarks/tmp/` 后交叉编译 Linux Go CLI；打包（不含上游源码）上传 E2 `/tmp/tsubasa-netem`，以 detached 进程启动远端 harness，轮询结果，强制 `cleanup-only` 收尾、删除临时目录并独立验证残留；可选复制证据到 docs |
| `netem_bench.py` | 远端 root 侧编排：创建 netns/veth、预检、应用并记录 netem、smoke、交替正式轮次、指标聚合、清理与验证 |
| `run-remote.sh` | 远端有界运行包装（`timeout 600`），落盘 `run.log`/`run.exit`，供控制器在 SSH 抖动时轮询 |
| `src/TsubasaSharp.NetemBench/`（仓库根） | 独立控制台负载器（`echo`/`load` 子命令），零 NuGet 依赖；`echo` 是绑定指定地址的 UDP 原样回显，`load` 发带 run-id/seq 的 payload 并统计唯一 echo、RTT、goodput |

## 网络拓扑与受控链路

```text
远端主机 E2（Ubuntu 26.04 / kernel 7.0.0-1015-oracle，2 vCPU）
  ns tsubasa-client                       ns tsubasa-server
  ┌───────────────────────────┐  veth pair  ┌────────────────────────────────┐
  │ TsubasaSharp.NetemBench   │             │ TsubasaSharp.Cli server 或 Go  │
  │ load  --UDP--> 10.77.0.1  │  10.77.0.2  │ server: 10.77.0.2:17300         │
  │ :17301                    │             │   └─UDP localhost:17302→echo   │
  │ C#/Go client: 10.77.0.1  │  10.77.0.1  │ UDP echo (NetemBench echo)     │
  └───────────────────────────┘             └────────────────────────────────┘
```

- 两个 netns 内各有一端 veth（`tsubasa-vcli` / `tsubasa-vsrv`）；默认路由不动，ns 内仅为 veth 配置 `10.77.0.1/24`、`10.77.0.2/24` 并 up。
- **双侧 egress** 各挂一条 root netem：`delay 60ms loss 5% rate 100mbit limit 1000`（对应 JSON 的 `delay=0.06s`、`loss-random.loss=0.05`、`rate.rate=12500000 bytes/s`、`limit=1000`；jitter/correlation=0）。对称单程延迟 60ms + 60ms → 理想 RTT≈120ms；5% 独立随机丢包；100 Mbit/s 是每方向 egress 上限（字节速率 12.5 MB/s）。
- 应用监听 `10.77.0.1:17301`；tunnel 线监听 `10.77.0.2:17300`；echo 在 server ns 的 loopback `127.0.0.1:17302`（raw UDP 预检时也在 server ns 的 `10.77.0.2:17302` 直接回显，不经过隧道）。
- 所有临时文件在 `/tmp/tsubasa-netem`；netns/veth 名固定为 `tsubasa-client`、`tsubasa-server`、`tsubasa-vcli`、`tsubasa-vsrv`，如预先存在则拒绝运行，不碰别的 ns/路由/服务。

## 一键用法

在仓库根（Windows PowerShell 7）执行：

```powershell
pwsh -NoProfile -File scripts/bench/m2-netem/run-e2.ps1 `
  -Rounds 3 -Pps 2000 -PayloadBytes 1200 `
  -WarmupSeconds 2 -SettleSeconds 1 -DurationSeconds 10 -DrainSeconds 2 `
  -EvidenceDir docs/dev/evidence/m2-netem-baseline `
  -BenchmarkDir docs/dev/benchmarks/m2-netem-baseline
```

（Markdown 文档中换行续行符为 PowerShell 反引号；也可把全部参数写在单行，或直接省略使用默认值。实际命令见基线文档。）

主要参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `-Rounds` | 3 | 每个后端（C#、Go）的正式 1200B 轮数；顺序交替 C#→Go→C#→Go… |
| `-Pps` | 2000 | 测量阶段每秒应用 payload 数；默认点 offered 约 19.2 Mbit/s（1200B 分片后理论 IP 层每方向约 21.4 Mbit/s，见下）。8000pps 在 E2 上会先被端点 CPU 饱和，不作为默认 |
| `-PayloadBytes` | 1200 | 应用层 UDP payload 字节数（含 17B load header）；合法 64..65507 |
| `-WarmupSeconds` / `-SettleSeconds` | 2 / 1 | 测量前暖机/静默；负载器每阶段发 `PHASE` 行；测量开始前等待控制器 `GO` |
| `-DurationSeconds` / `-DrainSeconds` | 10 / 2 | 测量发送时长与筛出迟到 echo 的 drain 时长 |
| `-ShortRounds` | 0 | 可选的第二种 payload（默认 1100B，不触发 1200B 分片的对照）每后端轮数，同样交替 |
| `-EvidenceDir` | 空 | 仅允许 `docs/dev/evidence/m2-netem-*` 下的新空目录；不为空则拒绝以免覆盖 |
| `-BenchmarkDir` | 空 | 仅允许 `docs/dev/benchmarks/m2-netem-baseline`；仅复制 `summary.json`、`build-info.json`、`environment.json`，须为空 |

默认会构建并上传约 90 MB 自包含 bundle；远端有界 `timeout 600`，控制器最多轮询约 690s。每次结束后 `finally` 总会调用 `cleanup-only`、收集结果、删除临时目录并独立验证。若远端无 `state.json`（尚未 setup），不会凭空清理其他资源。

## 流程与门禁

1. `collect environment`：`uname`、`os-release`、`lscpu`、`meminfo`、sysctl、工具版本、仓库/上游 git 状态、二进制 sha256。
2. setup：检查不存在同名 netns/veth；创建两个 netns + veth + 地址/up；写 `state.json`（逐项记录 owned 资源）与 qdisc 初始快照。
3. 预检（每项新起 echo/server/client，日志单独落盘）：
   - `raw-no-netem`：无 netem 的原始 UDP 往返（50 pps、2s），门禁要求 echo 全部成功且 p50≤50ms；
   - `tunnel-no-netem-csharp`：无 netem 走 C# CLI 隧道，100 pps、2s，要求零 invalid/有 echo；
   - 应用双侧 netem，保存 `tc -j qdisc` / 文本 `tc -s qdisc`；
   - `raw-netem`：直接 UDP 往返，门禁要求 p50 在 [100,300]ms；
   - `smoke-csharp`、`smoke-go`：各 100 pps、2s 过完整隧道，要求 p50≥80ms、invalid=0、unique>0。
4. 正式轮次：按 `C# r01`, `Go r02`, `C# r03`, `Go r04`, … 交错；每轮新起 echo/server/client，先 warmup（期间发送），无发送 settle，在 `PHASE measurement_begin` 拍 begin 快照，向 load stdin 写 `GO\n`，测 `duration` 秒，`PHASE drain_end` 拍 end 快照后收尾。
5. 可选短 payload 对照（如 `-ShortRounds 3 -ShortPayloadBytes 1100`）同一流程。
6. `summary.json` 聚合每后端中位数；`finally` 清理并写 `cleanup.json` / `cleanup.txt`，控制器再做 `cleanup-only` 幂等复验与独立残留检查。

## 负载器与指标口径

- 负载器 `load` 以 `--target HOST:PORT` 连续发 UDP；payload schema：前 17B 为 `TSNBM2B1` magic(8B) + run_id(4B LE) + phase(1B) + seq(4B LE)，其余为确定性 pattern；接收线程按 (run_id, phase, seq) 去重，只把 `phase=1`（measure）且头部/正文完全匹配的回显计为唯一 echo。invalid 按 length/magic/run_id/body/phase_or_seq 分类。
- 发送调度以 1ms 为批粒度、绝对时间追赶；`measurement.sent`、`actual_pps`、`elapsed_seconds` 来自实测，`duration_seconds` 是目标。
- **goodput（echo payload）** = 唯一有效 echo 数 × `payload_bytes` × 8 / `measurement.elapsed_seconds`（Mbit/s，handler 同时报 MB/s 与十进制 GB）。分母是发送测量窗口（first-send..last-send），不含 drain；也就是**应用层 echo payload 吞吐**，不是完整 G1 streams 吞吐，也不是 wire 吞吐，不含 tunnel/UDP/IP 头与分片开销。
- **丢包（应用 echo loss）** = 1 − 唯一有效 echo / sent；包括链路随机丢包、分片后重组失败、任何内核/CLI 排队丢弃；另记录 qdisc 的每侧 drops（`tc -s` 的 Sent/dropped 计数差），两者不是同一个量。
- **RTT**：负载器发前取 `Stopwatch` 时间戳，收到匹配 echo 后计算；分位数 `nearest-rank`（p50/p95/p99），`samples` 为唯一 echo 样本数；网络成分约 120ms，另含端点处理与排队。
- **CPU 秒/GB**：begin→end 期间读 `/proc/<pid>/stat` 的 `utime+stime`（tick=100Hz，`CLK_TCK` 由 `os.sysconf` 记录），分别对 C#/Go 的 client 与 server 做差；`total_cpu_seconds = (client_delta + server_delta)/CLK_TCK`，再除以测量得到的 echo payload GB（十进制 1e9 B）。窗口从 `measurement_begin` 到 `drain_end`，**包含 drain 等待与全部线程 CPU**，因此是该口径下的偏保守（略高）估计；不是整机 CPU%。`task_stats` 用 `/proc/<pid>/task/*/schedstat` 做一致性旁证并另报 schedstat 秒/GB。
- **稳态内存**：begin/end 快照读取 `/proc/<pid>/status` 的 `VmRSS`、`VmHWM`（MiB）；报告给每进程 begin/end RSS、VmHWM、线程数。它只是两个时间点的采样，不是分配速率或峰值曲线的连续跟踪；未测 GC 分配量。
- **qdisc 计数**：begin/end 双侧 `tc -j qdisc show dev <veth>` 的 netem `bytes/packets/drops/overlimits/requeues`、`backlog`/`qlen` 做差；`qdisc_drops_total = client+server`。`tc` netem 的 packets/bytes 是指进入 qdisc 的包（含随后随机丢包/限速丢弃的），以原 JSON 为准；如果内核结构不同，harness 内置的 qdisc 字段解析会如实失败而非造数。

### 1200B 与分片

当前协议 `MaxWire=1200`、`DataOverhead=28`、`DataHdr=7`、`FragHdr=13`，所以 `MaxDataPayload=1165`、`MaxFragmentPayload=1159`。1200B 应用 payload 在每方向变成两个 FRAG 帧（应用字节 1159+41，wire/UDP payload 1200+82），两侧 5% 独立丢包下理想 echo 成功率 `0.95^4 ≈ 0.8145`（约 18.55% 应用丢包），不是 0.95²。1100B 不触发 FRAG（每方向一帧），理想 echo 成功率 `0.95² = 0.9025`（约 9.75% 丢包）。以上是协议算术预期，不是观测结果；观测见基线文档。8000pps×1200B 的线速率约 85.6 Mbit/s（计入每方向 FRAG 的 UDP+IP 头），数值上在 100 Mbit/s rate 内；但在 E2（1 物理核/2 线程）的探索性校准里，8000pps 连未修改 Go CLI 都因端点排队/RTT 激增而失真，故默认负载点取 2000pps（offered 应用层 19.2 Mbit/s，理论 IP 层每方向约 21.4 Mbit/s）。这是单一 offered-load 测量的选择，不是吞吐上限。

## 后端开关对齐（重要差异）

- **C#**：默认 v2 UDP 模式，现有 CLI 没有 fec/harq/obfs 等开关传入，因此 caps=0x0；其 ready 日志为 `tsubasa-sharp ... ready listen=...`（等待 marker `ready listen=`），established 行可出现 `caps=0x0`。
- **Go（stock upstream）**：使用真实上游 CLI，未打补丁；除协议原有握手外，关掉了可关项：client `-window none -calibrate=false -pmtu=false -fec=false -harq=false -cc=false -obfs=false -look '' -transport udp -paths 1 -reorder=false -keepalive 0 -autotune 0 -report 0 -mtu 1200`；server `-window none -fec=false -harq=false -cc=false -obfs=false -transport udp -reorder=false -workers 1 -mtu 1200`。Go CLI 没有关闭 PQ 公告的公开参数：client 公告 0x19、server 公告 0x1，握手协商出 `CapPQ=0x1`（能力升级），**因此 Go↔Go 不是 caps=0 同配置**。这是产品能力差异，必须在解释 C# vs Go 数字时说明；本 harness 不把二者说成完全等价协议。
- 未实施“临时副本强制 Go 公告 caps=0”的 secondary 方案；未修改上游源代码。
- `--obfs`/`--fec`/`--harq` 等均未启用；C# client/server 的参数仅 `--listen`、`--server`/`--upstream`、`--password`。测试口令每次运行随机生成，或通过 TSUBASA_TEST_PASSWORD 提供（不得使用可复用默认口令）；日志/摘要中的参数统一脱敏为 <test-password>。

## 清理与安全检查

- 远端只操作 `/tmp/tsubasa-netem`。用 marker 文件 `.netem-bench-owner` 内容 `tsubasa-netem-bench-v1` 标识归属；控制器删除前验证 marker（容忍 `\r\n`），不删别的路径。
- harness `finally`（包括收到 TERM/INT/HUP 时）只清理本次 `state.json` 记录的 owned netns、qdisc、veth 和这些 ns 内的进程；先 `ip netns pids` SIGTERM→1.5s→SIGKILL，再按记录删 qdisc/netns/veth。若初始不存在 `/var/run/netns` 且自己创建过，会在空时先 `umount /var/run/netns` 再 `rmdir`（Ubuntu 上它是独立 tmpfs 挂载点，直接 rmdir 会 EBUSY）。
- 验证项（harness `cleanup.json` + 控制器独立 `cleanup-verify.txt`）：`ip netns list` 无 `tsubasa-*`；host 无 `tsubasa-vcli`/`tsubasa-vsrv`；无本次 `/tmp/tsubasa-netem/bin/` 相关 CLI/负载器进程（控制器还 grep TsubasaSharp/tubasa-client/tubasa-server/NetemBench）；`/tmp/tsubasa-netem` 不存在；若初始不存在，`/var/run/netns` 也必须不存在。
- 不修改默认路由、DNS、防火墙、系统服务；netns 仅新建 `tsubasa-*` 资源。E2 的 `sudo -n` 必需。

## 已知限制

- 单次测量在共享 2 vCPU E2 上进行，client、server、echo、负载器同机；相互争抢 CPU，且宿主有少量其他负载。结果不是跨机、真实 WAN 或硬件卸载的测量。
- 每后端 n 轮交错，报告样本列表与中位数；不提供置信区间/显著性检验。
- 上游源码经 `git archive` 暂存到 gitignored `benchmarks/tmp/tsubasa-netem-upstream-<sha>` 仅用于编译，bundle 与 docs 证据不包含上游源码或二进制；`artifacts/m2-netem` 是 gitignored 本地构建产物。
- `scripts/bench/m2-netem/README.md` 中的示例是调用方式；实际采集参数与结果见 [受控网络基线文档](../../../docs/dev/benchmarks/m2-netem-baseline/README.md)。
