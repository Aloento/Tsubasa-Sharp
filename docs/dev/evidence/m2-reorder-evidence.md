# M2 重排缓冲验收证据（本地 loopback，Release）

- 生成时间（UTC）：2026-12-24 15:41:51 UTC
- 仓库 HEAD（代码已提交；运行时仅有文档/证据工作树变更）：`c47c1b5b93d3994115d7c703c1b27eb13a6752bb`
- 运行命令：`python scripts/interop/m2-reorder-run.py`（可选 `--skip-build`、`--timeout N`）
- 配置：每个方向 3 个独立应用数据报，每个 160 B；proxy 在显式 `arm` 后按到达序 0,1,2 缓存，再按 1,2,0 发送（`order=1..2,0`）；小于 `80 B` 的 ACK/控制报文不进批次也不丢失。双方外层 FEC generation=4、静态修复=1；HARQ 开启；我方 `--reorder` 默认 depth=256、hold=40 ms、late=1000 ms；上游 `-window none`、`-calibrate=false`、`-pmtu=false`、`-reorder=true`（server）/`-reorder=false`（client）。每场景 `--timeout 15s`。
- 二进制 SHA-256：
  - `<repo>/artifacts/m2-reorder/cli/TsubasaSharp.Cli.dll`：`5d3d1d0377f77feab879ffdca5048c61385aadc462362adb4139c73ecd3a8a18`
  - `<repo>/artifacts/m1/upstream/tsubasa-client.exe`：`4f81ed49599d500dcda11614038839517cfb4983bfa40332d3a9ae473980d529`
  - `<repo>/artifacts/m1/upstream/tsubasa-server.exe`：`9e619e58ab76f054074f8fcb6f16e4e092a0f7540a70b3cecabaa5844f8686ea`

## 场景与结果

| 场景 | 拓扑 | 注入方向 | 接收侧重排 | 应用层回显顺序 | 结果 |
|---|---|---|---|---|---|
| r1 our client -> our server, c2s, server reorder on | our-our | c2s | on | [0, 1, 2]（期望 [0, 1, 2]） | PASS |
| r2 our client -> our server, c2s, baseline reorder off | our-our | c2s | off (baseline) | [1, 2, 0]（期望 [1, 2, 0]） | PASS |
| r3 upstream client -> our server, c2s, server reorder on | upstream-client-our-server | c2s | on | [0, 1, 2]（期望 [0, 1, 2]） | PASS |
| r4 our client -> upstream server, s2c, client reorder on | our-client-upstream-server | s2c | on | [0, 1, 2]（期望 [0, 1, 2]） | PASS |
| r5 our client -> upstream server, s2c, baseline reorder off | our-client-upstream-server | s2c | off (baseline) | [1, 2, 0]（期望 [1, 2, 0]） | PASS |

- 断言总数：30；已记录场景：5；cleanupFailures=0
- 说明：r1 证明 server 接收侧重排在 FEC+HARQ 开启时把 1,2,0 还原为 0,1,2；r2 证明同一注入在旧默认关闭行为下实际产生 1,2,0，不是代理没生效；r3 用上游客户端验证我方 server 重排；r4/r5 对称验证我方 client 对上游服务端的重排开启/关闭。

## 逐场景见证（原始日志节选）

### r1 our client -> our server, c2s, server reorder on
```text
tsubasa-sharp server: ready listen=127.0.0.1:57319 upstream=127.0.0.1:57318 capabilities=0x0 fec=gen=4,repairs=1 harq=on obfs=off reorder=on depth=256 hold=40ms late=1000ms
tsubasa-sharp client: ready listen=127.0.0.1:57322 server=127.0.0.1:57320 capabilities=0x0 fec=gen=4,repairs=1 harq=on obfs=off reorder=on depth=256 hold=40ms late=1000ms
tsubasa-sharp client: established 127.0.0.1:62488 -> 127.0.0.1:57320 sid=f176f35b version=2 caps=0x0
tsubasa-sharp server: session f176f35b established peer=127.0.0.1:62487
hold direction=c2s ordinal=1/3 bytes=213
hold direction=c2s ordinal=2/3 bytes=213
hold direction=c2s ordinal=3/3 bytes=213
reorder-batch direction=c2s size=3 order=1..2,0
release direction=c2s ordinal=2/3 position=1 bytes=213 reordered=true
release direction=c2s ordinal=3/3 position=2 bytes=213 reordered=true
release direction=c2s ordinal=1/3 position=3 bytes=213 reordered=true
echo 160 bytes to 127.0.0.1:62490
echo 160 bytes to 127.0.0.1:62490
echo 160 bytes to 127.0.0.1:62490
STATS token=r1 established=true armed=false direction=c2s batch=3 minBytes=80 held=0 batches=1 heldPackets=3 releasedPackets=3 ignoredSmall=0 clientPostPackets=6 serverPostPackets=6
```

### r2 our client -> our server, c2s, baseline reorder off
```text
tsubasa-sharp server: ready listen=127.0.0.1:62495 upstream=127.0.0.1:62494 capabilities=0x0 fec=gen=4,repairs=1 harq=on obfs=off reorder=off
tsubasa-sharp client: ready listen=127.0.0.1:62498 server=127.0.0.1:62496 capabilities=0x0 fec=gen=4,repairs=1 harq=on obfs=off reorder=off
tsubasa-sharp client: established 127.0.0.1:60112 -> 127.0.0.1:62496 sid=764545b1 version=2 caps=0x0
tsubasa-sharp server: session 764545b1 established peer=127.0.0.1:60111
hold direction=c2s ordinal=1/3 bytes=213
hold direction=c2s ordinal=2/3 bytes=213
hold direction=c2s ordinal=3/3 bytes=213
reorder-batch direction=c2s size=3 order=1..2,0
release direction=c2s ordinal=2/3 position=1 bytes=213 reordered=true
release direction=c2s ordinal=3/3 position=2 bytes=213 reordered=true
release direction=c2s ordinal=1/3 position=3 bytes=213 reordered=true
echo 160 bytes to 127.0.0.1:60114
echo 160 bytes to 127.0.0.1:60114
echo 160 bytes to 127.0.0.1:60114
STATS token=r2 established=true armed=false direction=c2s batch=3 minBytes=80 held=0 batches=1 heldPackets=3 releasedPackets=3 ignoredSmall=0 clientPostPackets=6 serverPostPackets=6
```

### r3 upstream client -> our server, c2s, server reorder on
```text
tsubasa-sharp server: ready listen=127.0.0.1:60119 upstream=127.0.0.1:60118 capabilities=0x0 fec=gen=4,repairs=1 harq=on obfs=off reorder=on depth=256 hold=40ms late=1000ms
tsubasa-sharp server: session 7d1980a7 established peer=127.0.0.1:60684
2026/12/24 16:42:04 tsubasa-client tunnel up, session 2098823335 -> 127.0.0.1:60120
hold direction=c2s ordinal=1/3 bytes=221
hold direction=c2s ordinal=2/3 bytes=221
hold direction=c2s ordinal=3/3 bytes=221
reorder-batch direction=c2s size=3 order=1..2,0
release direction=c2s ordinal=2/3 position=1 bytes=221 reordered=true
release direction=c2s ordinal=3/3 position=2 bytes=221 reordered=true
release direction=c2s ordinal=1/3 position=3 bytes=221 reordered=true
echo 160 bytes to 127.0.0.1:60686
echo 160 bytes to 127.0.0.1:60686
echo 160 bytes to 127.0.0.1:60686
STATS token=r3 established=true armed=false direction=c2s batch=3 minBytes=80 held=0 batches=1 heldPackets=3 releasedPackets=3 ignoredSmall=0 clientPostPackets=10 serverPostPackets=4
```

### r4 our client -> upstream server, s2c, client reorder on
```text
tsubasa-sharp client: ready listen=127.0.0.1:60696 server=127.0.0.1:60694 capabilities=0x0 fec=gen=4,repairs=1 harq=on obfs=off reorder=on depth=256 hold=40ms late=1000ms
tsubasa-sharp client: established 127.0.0.1:60698 -> 127.0.0.1:60694 sid=8aa66c03 version=2 caps=0x0
hold direction=s2c ordinal=1/3 bytes=218
hold direction=s2c ordinal=2/3 bytes=213
hold direction=s2c ordinal=3/3 bytes=213
reorder-batch direction=s2c size=3 order=1..2,0
release direction=s2c ordinal=2/3 position=1 bytes=213 reordered=true
release direction=s2c ordinal=3/3 position=2 bytes=213 reordered=true
release direction=s2c ordinal=1/3 position=3 bytes=218 reordered=true
echo 160 bytes to 127.0.0.1:60700
echo 160 bytes to 127.0.0.1:60700
echo 160 bytes to 127.0.0.1:60700
STATS token=r4 established=true armed=false direction=s2c batch=3 minBytes=80 held=0 batches=1 heldPackets=3 releasedPackets=3 ignoredSmall=0 clientPostPackets=6 serverPostPackets=10
```

### r5 our client -> upstream server, s2c, baseline reorder off
```text
tsubasa-sharp client: ready listen=127.0.0.1:60708 server=127.0.0.1:60706 capabilities=0x0 fec=gen=4,repairs=1 harq=on obfs=off reorder=off
tsubasa-sharp client: established 127.0.0.1:53032 -> 127.0.0.1:60706 sid=1682de0c version=2 caps=0x0
hold direction=s2c ordinal=1/3 bytes=218
hold direction=s2c ordinal=2/3 bytes=213
hold direction=s2c ordinal=3/3 bytes=213
reorder-batch direction=s2c size=3 order=1..2,0
release direction=s2c ordinal=2/3 position=1 bytes=213 reordered=true
release direction=s2c ordinal=3/3 position=2 bytes=213 reordered=true
release direction=s2c ordinal=1/3 position=3 bytes=218 reordered=true
echo 160 bytes to 127.0.0.1:53034
echo 160 bytes to 127.0.0.1:53034
echo 160 bytes to 127.0.0.1:53034
STATS token=r5 established=true armed=false direction=s2c batch=3 minBytes=80 held=0 batches=1 heldPackets=3 releasedPackets=3 ignoredSmall=0 clientPostPackets=6 serverPostPackets=10
```

## 原始日志

- `r1-echo`：`m2-reorder-r1-echo.log`
- `r1-our-server`：`m2-reorder-r1-our-server.log`
- `r1-proxy`：`m2-reorder-r1-proxy.log`
- `r1-our-client`：`m2-reorder-r1-our-client.log`
- `r2-echo`：`m2-reorder-r2-echo.log`
- `r2-our-server`：`m2-reorder-r2-our-server.log`
- `r2-proxy`：`m2-reorder-r2-proxy.log`
- `r2-our-client`：`m2-reorder-r2-our-client.log`
- `r3-echo`：`m2-reorder-r3-echo.log`
- `r3-our-server`：`m2-reorder-r3-our-server.log`
- `r3-proxy`：`m2-reorder-r3-proxy.log`
- `r3-upstream-client`：`m2-reorder-r3-upstream-client.log`
- `r4-echo`：`m2-reorder-r4-echo.log`
- `r4-upstream-server`：`m2-reorder-r4-upstream-server.log`
- `r4-proxy`：`m2-reorder-r4-proxy.log`
- `r4-our-client`：`m2-reorder-r4-our-client.log`
- `r5-echo`：`m2-reorder-r5-echo.log`
- `r5-upstream-server`：`m2-reorder-r5-upstream-server.log`
- `r5-proxy`：`m2-reorder-r5-proxy.log`
- `r5-our-client`：`m2-reorder-r5-our-client.log`

## 限制与未覆盖

- 仅本地回环，未触碰 E1/E2；采用 CoreCLR Release，未在此 runner 中重测 NativeAOT 发布。
- 只验证同一时间单一方向、刚好 3 个报文的确定性批次重排；未在端到端中覆盖深 ring 溢出、AcceptLate、超时释放、modulo-2^32 回绕或 Reset（这些由 Protocol 单元测试覆盖）。
- FEC/HARQ 同时在路径上，但本 runner 不丢包、不验证自适应冗余或包长窗口发现。
- 上游 oracle 仅使用预构建 Go 二进制；上游自身重排开启状态按场景如上，不声称覆盖上游所有默认组合。

完整转录见 `m2-reorder-run.log`。
