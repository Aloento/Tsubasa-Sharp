# 六条授权公网链路性能修复实测（v19，2026-12-24）

## 0. 结论先行

**强制目标未达成，不能宣称通过 G1/G4/G5。** 在不改门槛、不隐藏失败的前提下，最终三轮交替实测的 6 条链路中，只有 3 条的中位 goodput 不低于上游（2 条无损持平、1 条高丢包 CN–NL 胜 4.25%）；另外 3 条仍略低（E1–E2 99.93%、CN–HK 98.25%、CN–E1 99.33%）。Sharp 的客户端 CPU 秒中位数 6 条均高于上游，RTT 也未全面更优。没有任何证据确认这是 .NET 底层不可突破的限制；当前结论是实现、调参和测量稳定性仍不够，目标保持。

本轮实际交付了可复现的调优/公平测量修复、AWS-LC 迁移和跨平台矩阵；以下同时保留通过项与失败项。原始汇总见本目录 `aggregate.json` 与 `r1-runs.jsonl`…`r3-runs.jsonl`。

## 1. 环境与版本

| 项 | 值 |
|---|---|
| 被测网络 | 五台 Linux 主机，六条授权公网路径 NL–E1、E1–E2、NL–HK、CN–HK、CN–E1、CN–NL；CN 为客户端，其余为服务端；临时 UDP 21100 规则与测试目录在结束后删除 |
| 主机系统 | E1 Ubuntu 24.04.5 / 7.0.0-1013-oracle；E2 Ubuntu 26.04.1 / 7.0.0-1015-oracle；NL Ubuntu 22.04.5 / 5.15；CN Ubuntu 26.04.1 / 7.0.0-42；HK Ubuntu 24.04.5 / 6.8。E1/E2 为 2 vCPU 同物理核两个 SMT；HK 1 vCPU |
| Sharp Linux 二进制 | NativeAOT ELF，commit b0995b3 构建；产品代码与最终 eef41c1 相同（其后仅 benchmark 脚本与文档）；3,759,272 B，SHA-256 `e9b686322937f38a36b6406d26c7678e1da25bb8323f0ab508f4136ae35ba070` |
| Sharp 原生 AEAD | AWS-LC v5.19.0，`native/linux-x64/libtsubasa_awslc.so`，4,559,704 B，SHA-256 `D605ADD0DB8D4B1B1BE5ED9E71FE72E34FEBF11A942023D6896E5F8C14BDCCA8`；NativeAOT 镜像构建工具链 .NET SDK 11.0.101，运行时测试在 Linux 未加载 CoreCLR |
| 上游 oracle | 只读上游 main commit d6cf4c093d4a83f612ddde01053c2f8f82f99070，Go 1.27.3，Linux amd64 静态官方 CLI；未修改上游源码、未向其提交 |
| 最后提交 | eef41c1；全量 CI 运行 51678599292 Windows+Ubuntu success；此前 Release 本地 638 项通过（Crypto51 Protocol132 Socks5 44 Streams26 Obfs24 Config94 Look117 UpstreamStreams22 Carrier45 FakeTcp83） |

## 2. 方法

- 测量在 Linux 公网主机间，脚本与配置由本仓库 `scripts/bench/public-links/perf_agent.py` / `perf_driver.py` 控制，SSH 与主机映射只从本地环境变量读取，不写入仓库。三轮 r1=upstream→Sharp、r2=Sharp→upstream、r3=upstream→Sharp；每轮每链路每实现对同一套配置各跑一次。
- 负载：UDP echo 上 1100 B payload，500 packet/s，测量窗口固定 6 s，warmup 1.5 s，在途窗口 2048。发送器现以整数预算准确提供 3000 个请求（消除浮点累计产生 3000/3001 或接收阻塞丢最后时隙）；goodput 统一为 `received * 1100 * 8 / 6 / 1e6` Mbit/s，RTT 只统计本次请求的 echo 往返，客户端 CPU 秒从进程启动到终止（含 Argon2id/握手），服务端与生成器 CPU 不计入。
- 每条链路的最终值是三轮各自观测的 **上下中位数比较**；同时保留所有轮次原始汇总，不挑选单轮。下表比率=Sharp 中位 goodput / 上游中位 goodput。
- 公平性披露：Sharp 命令行当前协商 capabilities=0；未修改的上游 stock CLI 默认宣布并协商非零能力（含 PQ）。Sharp 的 lossy 配置按路径选择 FEC/HARQ；上游使用其自带的 FEC 自适应与 HARQ，`-fec-min 8` 为下限，并不等于强制只发 8 个修复包。上游并未针对我们的每条路径重编译或专门调参；因此这是调优 Sharp 对比上游可用 CLI 的实测，而非相同算法参数的同构比较。

### 2.1 各路径配置（实测选择）

| 路径 | Sharp | 上游 |
|---|---|---|
| NL–E1、E1–E2、NL–HK | 基础快路，无额外参数（FEC/HARQ/obfs/reorder 全关） | `-transport udp -window none -calibrate=false -pmtu=false -fec=false -harq=false -cc=false -obfs=false -reorder=false -keepalive 0 -autotune 0 -report 0 -paths 1 -mtu 1200` |
| CN–HK | `--fec --fec-gen 16 --fec-repairs 13`（不开 HARQ） | `-fec=true -fec-gen 16 -fec-min 8 -fec-target 0.001 -harq=true -reorder=false -obfs=false -mtu 1200` |
| CN–E1 | `--fec --fec-gen 16 --fec-repairs 8 --harq` | 同上 FEC/HARQ 命令 |
| CN–NL | `--fec --fec-gen 16 --fec-repairs 8`（不开 HARQ） | 同上 FEC/HARQ 命令 |

## 3. 最终结果（三轮中位）

| 路径/配置 | 上游 Mbit/s | Sharp Mbit/s | 比率 | 中位丢包 上/Sharp | CPU 秒 上/Sharp | RTT p50 ms 上/Sharp | RTT p95 ms 上/Sharp | 结论 |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| NL–E1 basic | 4.4000 | 4.4000 | 100.00% | 0 / 0 | 0.33 / 0.37 | 145.25 / 144.19 | 146.52 / 148.30 | goodput 持平；延迟/CPU 非全优 |
| E1–E2 basic | 4.4000 | 4.3971 | 99.93% | 0 / 0.0667 | 1.37 / 3.41 | 0.59 / 0.66 | 5.76 / 5.70 | **goodput 未达标**；CPU 明显更差 |
| NL–HK basic | 4.4000 | 4.4000 | 100.00% | 0 / 0 | 0.32 / 0.38 | 189.93 / 238.00 | 205.99 / 239.37 | goodput 持平；RTT/CPU 更差 |
| CN–HK fec13nh | 2.6811 | 2.6341 | 98.25% | 39.07 / 40.13 | 0.92 / 1.28 | 303.58 / 336.74 | 332.77 / 350.10 | **未达标**；三轮波动大 |
| CN–E1 fec8min(HARQ) | 2.6136 | 2.5960 | 99.33% | 40.60 / 41.00 | 0.93 / 1.36 | 176.21 / 184.15 | 177.65 / 193.29 | **未达标**；三轮方向反转 |
| CN–NL fec8noharq | 2.6239 | 2.7353 | 104.25% | 40.37 / 37.83 | 0.91 / 1.22 | 194.65 / 218.57 | 195.29 / 219.34 | goodput 达标；RTT/CPU 更差 |

### 3.1 三轮各自 goodput（Mbit/s）与稳定边界

| 路径 | 上游 r1/r2/r3 | Sharp r1/r2/r3 | 解释 |
|---|---|---|---|
| NL–E1 | 4.4000 / 4.4000 / 4.4000 | 4.4000 / 4.4000 / 4.4000 | 双方均 3000/3000 回显，无损供给封顶 |
| E1–E2 | 4.4000 / 4.4000 / 4.4000 | 4.3971 / 4.4000 / 4.3032 | r1 少 2 个回显（丢 0.0667%），r2 持平，r3 由于 2.2% 丢包明显落后；中位数低于上游 0.0667 个百分点 |
| NL–HK | 4.4000 / 4.4000 / 4.4000 | 4.4000 / 4.4000 / 4.4000 | 无损供给封顶 |
| CN–HK | 2.6356 / 2.6811 / 2.6869 | 2.6341 / 2.6825 / 2.2396 | 前两轮几乎同值（±1 包），第三轮 Sharp 丢包 49.1% 明显异常；即使剔除第三轮是中位仍为 Sharp 2.6341<2.6811，因此按预定三轮中位数判失败，不挑轮次 |
| CN–E1 | 2.5872 / 2.6473 / 2.6136 | 2.7397 / 2.4875 / 2.5960 | 第一轮 Sharp +5.9%、第二轮 −6.0%、第三轮 −0.67%，高丢包路径随机性/调度影响大于参数差；中位判失败 |
| CN–NL | 2.6239 / 2.5872 / 2.7148 | 2.7353 / 2.7353 / 2.7280 | Sharp 三轮均不低于 2.728；对上游三轮均胜（中位 +4.25%） |

补充：CN–E1 第三轮中位 RTT 与丢包支持“随机高丢包”而非单纯 CPU；CN–HK 第三轮 Sharp 的 49.1% 丢包远高于同日预筛选的 37–39%。没有证据证明异常由单一 .NET 特性造成，因此不援引“底层限制”豁免。

## 4. 已用的调试与已拒绝项

- 修复发送器三类测量偏差：接收 draining 后跳过到期发送、浮点累计产生 3000/3001、吞吐分母随极小 elapsed 漂移。修复后无损 3000/3000 时 goodput 精确 4.4000。未修改任何门槛；最终脚本 commit eef41c1。
- 曾实现 PROBE/SIZES 自动包长探测并 `--auto-size`；高丢包链路原始扫描非单调（CN→E1 在 256 B 已丢 8%，512–1120 B 常 26–59%，1200 B 反而 20%），试跑 CN–E1 仅约 6% 交付；按 PLAN §5.8 完整回退（bc4b0f6），记录 `docs/dev/optimize/0005-rejected-auto-sizing.md`，不留在默认。
- 自动包长之外，筛选了 Sharp 静态 FEC repairs 8/10/11/12/13/14/16、是否 HARQ、上游 `-fec-min 8` 对不同路径的影响。CN–E1 上 HARQ 曾使单轮由 2.75 附近提高到 2.7529 Mbit/s 对上游 2.6429，但正式三轮反转；CN–HK/CN–NL 上 HARQ 常增开销，因此采用路径配置。没有把任何探索性单轮当作最终通过。
- 补充诊断 `docs/dev/evidence/cpu-diagnosis-zh.md`：总 CPU 秒包含启动；历史 E1–E2 数据中启动成本约 0.9 s，扣除 ping 后稳态增量两者相近，不能把总 CPU 差全归为每包成本。BouncyCastle Argon2id 默认串行 lanes、分配 67.72 MiB/次，比 Go CPU 约 2.1×；显式 TaskFactory 只降墙钟不降 CPU，因此未采用。替代高效 Argon2id 未实现，G4 仍未通过。

## 5. 影响与未完成

- **G1：未通过**（3/6 中位 goodput 不低于；E1–E2、CN–HK、CN–E1 低于上游）。
- **G4：未通过**（CPU 秒中位数六条均高于上游，不能用有效载荷/总 CPU 解释为达标）。
- **G5：未因本轮改变口径**；v14 的 638 测试及历史零分配/长稳是不同代码版本/后端证据，本轮未重跑 AWS-LC 10 分钟长稳或 G4 矩阵。
- **M0/G0、M2 完整数据面、M3/G3、M4/G6/G7/G11、M5/G2/G7/G8/L4 仍未宣称通过**。本轮新增：AWS-LC 替换 Intel IPsec MB；Crypto 51、Protocol 132 等共 638 本地测试；全量 CI 成功；CLI NativeAOT Windows/Linux M3/M4 smoke 成功；跨平台 AEAD 矩阵 4 RID 原生、win-arm64 回退 BCL；性能仅部分链路 goodput 达标。
- 若要继续而不降标：优先降低无损 E1–E2 在高 CPU/SMT 竞争下的发收抖动与 CPU；为 CN–HK/CN–E1 提供基于反馈的自适应 FEC/HARQ 策略减少尾部灾难轮次，并进行更多独立轮次/预注册统计；同时替换慢 Argon2id 并重测 G4。当前没有 .NET 不可突破底层限制的证据。

## 6. 复现

需由操作者在本地环境变量 `TSUBASA_PERF_SSH_KEY`、`TSUBASA_PERF_SSH_USER`、`TSUBASA_PERF_HOSTS_JSON`、`TSUBASA_PERF_PUBLIC_IPS_JSON` 提供授权主机；公开仓库不保存真实端点、用户名或口令。二进制由 CI artifact `m1-cli-aot-linux-x64`（run 51671182857，b0995b3）取得，根目录 AWS-LC 库随 artifact 提供。

```powershell
. artifacts/perf/env.ps1
$env:PERF_STAGES_JSON='[{"kind":"bulk","payload":1100,"rate":500,"duration":6,"warmup":1.5,"window":2048}]'
$env:PERF_IMPL_ORDER='upstream,sharp'
python scripts/bench/public-links/perf_driver.py formal --links 'E1-E2' --configs basic --out artifacts/perf/repro
python scripts/bench/public-links/perf_driver.py formal --links 'CN-E1' --configs fec8min --out artifacts/perf/repro
python scripts/bench/public-links/perf_driver.py formal --links 'CN-HK' --configs fec13nh --out artifacts/perf/repro
python scripts/bench/public-links/perf_driver.py formal --links 'CN-NL' --configs fec8noharq --out artifacts/perf/repro
```

最终原始汇总（已脱敏，无 SSH stdout、真实地址或口令）：[aggregate.json](public-links-v19/aggregate.json)、[r1](public-links-v19/r1-runs.jsonl)、[r2](public-links-v19/r2-runs.jsonl)、[r3](public-links-v19/r3-runs.jsonl)。聚合脚本在本地 artifacts/perf/analyze_profile.py（未入仓库的临时工具）；聚合 JSON 已保留每轮全部字段。