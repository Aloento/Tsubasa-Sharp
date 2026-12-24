# CLI 客户端 CPU 诊断（补充证据）

> 时间：2026-12-24 UTC+1。范围：既有 E1–E2 数据重算与本机参数一致的 Argon2id 微基准；未运行远端分阶段探针，未改产品源码。证据为补充诊断，不表示 G4 通过。

## 结论

- `client_cpu_seconds` 从 CLI 进程启动计到终止，包含 Argon2id 口令派生、握手以及数据面；它不等于稳态每包 CPU。E1–E2 basic 的多组历史数据里，Sharp 与上游的 ping-only 总 CPU 差已达约 +0.80…+0.91 s，bulk 总 CPU 差约 +0.82…+0.92 s；把 ping 成本从 bulk 减去后的数据面增量两者几乎相同（例如一组为 0.67 s 对 0.68 s），没有稳定方向。因此不能把总 CPU 差直接写成每包实现更慢。
- 可检验的启动成本来源是 BouncyCastle 2.7.0 的 Argon2id。`src/TsubasaSharp.Crypto/PasswordKeyDerivation.cs` 使用无参 `new Argon2BytesGenerator()`；其默认构造函数传 `taskFactory: null`，即使 Parallelism=4 也逐 lane 串行，并把 64 MiB 拆成大量小对象、结束清零。它与 Go 使用完全相同的 t=3、m=64 MiB、p=4、固定盐、32 字节输出，实际 PSK 已有跨语言向量验证。
- 本机 Windows/.NET 11 CoreCLR 微基准（同参数、0.15 s 预热；不是 Linux NativeAOT，只证明实现比值）：Go GOMAXPROCS=2 wall 中位 64.5 ms、CPU 125.0 ms；Sharp/BouncyCastle 默认 wall 239.1 ms、CPU 265.6 ms。显式传 `new TaskFactory()` 后 wall 降至约 86.3 ms，但 CPU 中位仍约 265.6 ms（最高 375 ms）。并行化只改善首包延迟墙钟，不降低 CPU 秒，也不能让 G4 的 90% CPU 目标达标。
- 结论边界：既有数据可证明固定启动 CPU 差和 BouncyCastle 串行 lane 的行为；尚缺 Linux NativeAOT 分阶段采样，未实现替代 Argon2id/原生库，G4 仍未通过。P0 候选是换 CPU 更高效的 Argon2id 并保持盐、参数、输出与上游逐字节一致；本轮没有采用仅改善墙钟却增加 CPU 的 TaskFactory 候选。

## 可复核位置

- 源码：`src/TsubasaSharp.Crypto/PasswordKeyDerivation.cs`、`Directory.Packages.props`。
- 本地诊断报告与微基准：`artifacts/cpu-diagnosis/README-zh.md`、`phase_probe.py`、`bin-linux/`（仅本地脱敏工作文件，不随仓库发布；远端临时目录已删除）。
- 正式性能报告：`docs/dev/benchmarks/public-links-v19-zh.md`。