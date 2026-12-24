# v13 公共链路测速：远程清理与独立复查记录

日期：2026-12-24。范围：本次公共链路性能测试使用的五台授权测试主机（NL、E1、E2、HK、CN）；E1 另被 M5 hardening 使用一次子范围 `/tmp/tsubasa-m5hardening`，以其单独证据为准。公开版本只记录主机标签和计数，不包含地址、登录名或密钥路径。

## 1. 测试期间临时改动（仅以下）

- 在四台作为服务端的主机 NL、E1、E2、HK 的 INPUT 链顶部各加一条窄规则：仅目的 UDP 21100、带注释 `tsubasa-perf-20261224`、动作 ACCEPT；CN 未改防火墙（只作客户端）。插入前先确认当时无同注释规则，并保存了本机基线的规则/进程/临时目录计数。
- 五台主机的 `/tmp/tsubasa-perf/`：随机口令文件（0600）、脱敏前的 perf_agent 与测试日志、Sharp/上游二进制副本；均为临时文件。没有安装系统包、写 systemd、改默认路由/DNS、改用户数据或调用云 API。
- 测试用端口 21100；结束后清理。`/tmp/tsubasa-perf` 在正式三轮完成后删除，4 条临时规则在完成后用相同的完整规则描述逐条 `iptables -D` 删除。

## 2. 结果

| 主机 | 测试期间规则标签 | 清理后规则标签计数 | `/tmp/tsubasa-*` 计数 | 相关进程 comm 计数 | 监听 UDP 21100 |
|---|---|---:|---:|---:|---:|
| NL | 1 条临时 INPUT ACCEPT | 0 | 0 | 0 | 0 |
| E1 | 1 条临时 INPUT ACCEPT | 0 | 0 | 0 | 0 |
| E2 | 1 条临时 INPUT ACCEPT | 0 | 0 | 0 | 0 |
| HK | 1 条临时 INPUT ACCEPT | 0 | 0 | 0 | 0 |
| CN | 未添加（无） | 0 | 0 | 0 | 0 |

- 四台服务端临时规则全部删除（4 插入 / 4 删除，残留标签 0）；五台 `/tmp/tsubasa-*`（同时覆盖本次性能目录与 M5 hardening 临时目录）为 0；`ps -eo comm=` 中没有 `Tsubasa*`、`tsubasa-*`、`M5Reliable*`、`udp_echo` 等测试进程；`nft list tables` 中没有 `tsubasa` 方向表；`ss -lun` 中没有 UDP 21100 监听。
- 清理脚本早期打印 `PROC_COUNT=2`，经直接 `ps -eo pid,comm,args | grep` 复核为 `pgrep` 自身/远端 shell 模式自匹配，不是残留进程；随后用 `ps comm` 计数独立确认全部为 0。
- M5 hardening 在 E1 的一次真实 raw 多流测试（详见 [M5 hardening 证据](m5-faketcp-hardening/README.md)）运行于 18:40 UTC 前后，用 `/tmp/tsubasa-m5hardening`、仅 loopback、运行后自行清理并独立 SSH 复核；本轮最终复查也确认无 `/tmp/tsubasa-*`、无相关进程/规则/表，基线 iptables/nft 数量未变。
- 最终复查时间约 18:43 UTC（2026-12-24）；之后没有新的远程测试或持久改动。

## 3. 限制

- 清理验证是通过只读 SSH 计数与列出规则/表/进程完成，不是云端控制台的完整磁盘快照或系统包审计；未检查用户私有目录/SSH 日志等与本次测试无关的持久文件。
- 其它未授权服务器、用户本机服务、已有系统服务均未改变。E2 上此前存在的无关用户进程没有被触碰。
- 远程没有留下可供公开下载的原始 trace/日志；原始未脱敏记录只在本机临时工作区，随本轮收尾删除。公开证据是脱敏汇总与逐次数值观测。