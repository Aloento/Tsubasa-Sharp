# 优化记录 0002：Intel IPsec MB 多缓冲 AES-256-GCM + 帧零拷贝

| 项 | 内容 |
| --- | --- |
| 状态 | **历史（已被取代，不再对应当前代码）**：Intel IPsec MB 原生路径已由 AWS-LC v5.19.0 取代并从仓库移除（见 [原生 AEAD 矩阵 ADR](../adr/native-aead-matrix.md)）；下文文件与性能数字仅作历史记录，不代表当前实现或门槛通过。 |
| 日期 | 2026-12-24 |
| 范围 | `src/TsubasaSharp.Crypto/AesGcmIpsacMb.cs`、`AesGcmBatchItem.cs`、`Aes256GcmKey.cs`、`src/TsubasaSharp.Benchmarks/Program.cs` |
| 关联 | [PLAN](../../PLAN.md) §5.8 O1/O2、§5.7；[crypto ADR](../adr/crypto-libraries.md)；[基准方法](../benchmarks/methodology.md) |

## 假设

托管/AES-NI 每次 Seal 的调用与调度开销，以及 .NET BCL `AesGcm` 在 1200B 短包上的单次 API 成本，使 16 包/代只到约 2.17 GB/s。使用 Intel IPsec MB 的 VAES/VPCLMULQDQ burst 接口一次提交 16 个独立 GCM 任务，分摊进入原生库、session 与密钥调度成本，可达到 Go 上游相近或更好的 AEAD 吞吐。

## 改动

1. `AesGcmIpsacMb.TryCreate`：运行时 `NativeLibrary` 加载 + 函数指针；校验管理器特性（AES-NI、PCLMULQDQ、自检）；设置每 key 的 `imb_aes256_gcm_pre` 扩展密钥。`Aes256GcmKey` 在 `Seal/SealBatch` 自动选用，失败回退 BCL；Open 始终 BCL。
2. `SealBatch` 每代按 64 个任务上限自动 burst；`IMB_JOB`（184 B）与 key context（1264 B，64B 对齐）在代码中显式布局，并用 MinGW C 探针核对 `offsetof`/`sizeof`。原生失败转为托管异常；释放时清零密钥材料。
3. 优化点：原本每个 job 前调用 `imb_set_session` 获取 suite id，改为创建时用零长度模板 job 调用一次，缓存 `suite_id[0..1]` 并在每个 job 中写 `session_id=0`（核对上游库写入字段语义）；每次调用的这个开销消失。
4. 基准帧布局改为 `[BE16 sealedLen][ciphertext][tag][zero padding to 1280]`，AEAD 的输出直接落在 FEC 源帧中；`AddPrefixedSource` 直接把固定帧传给 FEC，组合路径不再复制 16×1216B。
5. 分配：所有 job 结构、密钥数据、明文/密文缓冲、job 指针数组在构造时分配/固定；`SealBatch` 与 `AddPrefixedSource` 稳态不分配托管堆内存。

## 证据（Windows x64，Release，同机分时快速测量，非 O7 严格交替 A/B）

| 阶段 | 配置 | 结果 |
| --- | --- | --- |
| 基线 | .NET 11 内置 AesGcm + AVX2 FEC | combined 约 1.87–2.17 GB/s（10.1–10.3 µs/代）；AEAD-only 约 2.17–2.19 GB/s（8.6–9.0 µs/代） |
| GFNI FEC 已合入、AEAD 仍 BCL | `artifacts/m0/gfni-components.json` | AEAD-only 2.192 GB/s；combined 2.169 GB/s（组件模式） |
| 原生 IPsec MB 首批（每 job 重新 `set_session`） | `artifacts/m0/native-components-quick.json` | AEAD-only 7.62 GB/s；combined 4.07 GB/s |
| 缓存 session/suite（每次 key 一次） | `artifacts/m0/native-components-quick2.json` | AEAD-only 9.004 GB/s（2.119–2.138 µs/代）；combined 4.437 GB/s |
| FEC 帧零拷贝后（零拷贝在两侧生效） | `artifacts/m0/native-components-quick3.json` | AEAD-only 8.958 GB/s（2.098–2.151 µs/代）；FEC-only 10.32 GB/s；combined 5.34 GB/s（3.565–3.676 µs/代） |
| 功能/差分 | `dotnet test ... -c Release` | 27/27；`IpsacMbNativeTests` 与 BCL 密文/tag 逐字节一致并通过 BCL Open；NIST GCM 向量；digest 与 Go oracle 同值 `4c5946ad20ec737b` |
| 同机固定 CPU 探索性单轮（CPU3，脚本逐进程设 affinity） | C# 5.460210 GB/s（3516.35 ns/代） vs Go 4.745650 GB/s（4045.81 ns/代） | **1.15057× = 115.06%**；正式三次结果见 [最终汇总](../benchmarks/final/summary.md) |

注：表中早于 `5097ea1` 的快速测量是在 gitignored 的 `artifacts/m0/` 中；正式提交数据在 docs/dev/benchmarks/final/raw/。逐项前后测量并非每项三次交替，因此不把它们冒充 O7 完整治理；gate 结论只以正式三次交替中位数与原始 JSON 为准。Go 上游 oracle 使用自己的 VAES512/VPCLMULQDQ 与 GFNI 实现。

## 风险 / 回滚

1. 原生库仅打包/验证 Windows x64；Linux/macOS/ARM/Android 回退 BCL（缺失平台构建/实测，不宣称通过）。可通过 `TSUBASA_AEAD_BACKEND=bcl` 在任意 Windows x64 运行中切换为 BCL 验证回退。
2. suite/session 缓存依赖 IPsec MB 3.1.0-dev 当前实现；升级库时必须重跑 `IpsacMbNativeTests` 与最终基准并复核。
3. 原生库在 M0 只做 Seal；解密仍 BCL。API 每个 key 实例非线程安全（与库的 manager 一致），M0 没有并发数据面。
4. 回滚：`git revert 5097ea1` 会同时回滚本项、FEC 内联优化与规范修正（需要拆分 revert 时仅回滚 `AesGcmIpsacMb.cs/AesGcmBatchItem.cs`、`Aes256GcmKey.cs` 原生分支及 Benchmarks 改动）；运行期最小回滚是设置环境变量强制 BCL。回滚后基线数据（BCL+GFNI）与当前正式 JSON 仍保留。
