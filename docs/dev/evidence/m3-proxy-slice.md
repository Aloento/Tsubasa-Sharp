# M3 第一切片：SOCKS5 → TSMS/1 STREAM → v2 UDP → TCP 回环证据

## 范围

- `tsubasa-sharp relay` 终止口令 PSK 的 v2 UDP 会话（`capabilities=0x8`，仅 stream），从加密的隧道数据报中解码 STREAM (`0x0F`) 载荷并交给 `StreamMux(Server)`；每个 OPEN 目标在 relay 上解析/连接 TCP。
- `tsubasa-sharp socks5` 在本地提供 RFC 1928 无认证 CONNECT 代理；TCP 字节流经 `StreamMux(Client)` 分包后放入 STREAM 帧，再交给现有 v2 `Session.Send` 加密和重放保护。域名在 relay（出口）解析，不在本地 SOCKS5 侧解析。
- 此切片的流控/帧协议是**自研临时 TSMS/1**，不是上游 streams 线协议，也不与上游 streams 互通。其设计/限制见 [m3-local-streams-slice-zh.md](../specs/m3-local-streams-slice-zh.md) 与 [m3-socks5-slice-zh.md](../specs/m3-socks5-slice-zh.md)。此切片不等于完整 M3，不宣称 G3、G4、G5 通过。

## 运行与原始结果

- 执行：`pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild`（先 Release build CLI 或允许脚本重建）。
- 结果：`M3_PROXY_RESULT PASS checks=12 passed=12`。机器可读原始结果：[docs/dev/benchmarks/m3-proxy/result.json](../benchmarks/m3-proxy/result.json)；进程日志：`docs/dev/evidence/m3-proxy-logs/`。
- 断言记录的往返载荷：echo 1 B、1 KiB、64 KiB、1 MiB；domain `localhost` 8 KiB；半关闭 128 KiB；8 路并发各 128 KiB；连接已关闭端口应返回非零 REP，随后 2 KiB echo 正常；客户端 RST 后 4 KiB echo 正常；结束时 relay 与 socks5 两个进程仍存活。
- 本次回环累计 `connections=17`（含探测/拒绝/RST 测试），echo 测试代理方向 `bytes_in=2325505`、`bytes_out=2325505`，harness 记录 `errors=[]`。这些是测试字节计数，不是吞吐或性能基准。
- 进程日志：`socks5.err.log` 显示 `caps=0x8`、`session sid=... version=2` 建立；`relay.err.log` 有每个 stream 的 `accepted`/`closed`、拒绝 closed port 的 `Rejected (Refused, ConnectionRefused)`、以及 RST 后 `failed: Stream ... reset (Disposed)` 而后续 stream 正常。

## 本次集成修复

- 初版 `RunSocks5Async` 把 `Socks5Server.StartAsync` 返回的 Task 当作整个监听生命周期，但该 API 契约是“accept loop 已启动即返回”，因此 SOCKS5 进程在 ready 后立即退出（exit 0）。改为启动后等待隧道接收循环（长生命周期任务），再次运行通过 12/12。该缺陷在提交前发现，未进入主分支历史。

## 自动化测试

- TsubasaSharp.Streams.Tests：Release **26 passed / 0 failed / 0 skipped**（13 个 mux 用例 + 13 个可靠性用例；含 1 MiB+ 双向无损、种子 10% 丢包/5% 重复/0..20 ms 延迟、24 并发流、窗口背压、丢失释放 ACK 的探测恢复、400 轮畸形/fuzz；仅内存网络模拟器）。最终一次复跑见全量测试日志，详见 [TSMS/1 规格](../specs/m3-local-streams-slice-zh.md#8-测试证据2026-12-24windows-本机release)。
- TsubasaSharp.Socks5.Tests：Release `44 passed / 0 failed / 0 skipped`（无认证 CONNECT、IPv4/IPv6/domain 目标、无本地 DNS、半关闭、RST、16 并发、生命周期/取消/错误映射；详见库规格）。
- Release 全解构建：0 warnings / 0 errors（TreatWarningsAsErrors=true）。最终全量测试计数与 CI 记录由收口报告统一给出。

## 未完成 / 不宣称

- 这只是本地 SOCKS5 经 v2 UDP 会话的最小流复用闭环，不是完整 M3 streams：没有与上游 streams 互通，没有分支/分段/混合 FEC/尾部修复/接收报告/pacing/上游自适应窗口/带宽估计，也没有远程 DNS、HTTP 代理、系统代理、持久连接池或独立性能测量。
- SOCKS5 仅实现无认证 CONNECT；没有 USER/PASS、BIND、UDP ASSOCIATE。拒接/建连错误统一映射为 SOCKS REP 0x01；无连接数上限/空闲超时。
- 仅本机 Windows 10 x64、.NET 11.0.1 Release CoreCLR 回环验证；不是丢包/弱网/跨主机测试，不代表 G3。
