# 优化记录 0003：否决的托管 AES-NI/PCLMUL AES-256-GCM SIMD

| 项 | 内容 |
| --- | --- |
| 状态 | **否决进主线，代码留作 internal 实验** |
| 日期 | 2026-12-24 |
| 位置 | `src/TsubasaSharp.Crypto/AesGcmSimd.cs`（internal）、`tests/TsubasaSharp.Crypto.Tests/AesGcmDifferentialTests.cs` |
| 关联 | [PLAN](../../PLAN.md) §5.8 O2、O5；[crypto ADR](../adr/crypto-libraries.md) |

## 假设

如果 .NET 11 内置 `AesGcm` 在短包上受 CNG/BCrypt 调用开销拖累，手写托管 AES-NI 8 块并行 CTR + PCLMULQDQ GHASH，可能减少每次调用开销并让整条 C# 路径达标。计划要求先与内置实现逐字节对拍，并且只有可重复收益才进入主线。

## 实现摘要

- 以 `System.Runtime.Intrinsics.X86.Aes`（AES-NI 128 位）构造 AES-256 轮密钥；CTR 以 8 个块交错推进，counter 起始 2，J0 标签掩码用 counter 1。
- GF(256) 的 GHASH 用 `Pclmulqdq` 128 位 Karatsuba 3 次 CLMUL + 4 块聚合，预计算 H¹..H⁴；GFNI.V128 矩阵 `0x8040201008040201` 实现字节位反转以匹配 GCM 的多项式位序。归约包括 `u^128 = u^7+u^2+u+1` 与溢出项。
- `Open` 先以固定时间比较验证标签再解密；标签长度为 16，支持任意 AAD。
- 验证：NIST GCM TC13/TC16 通过；`AesGcmDifferentialTests` 对长度 0..1200、多种 AAD、随机密钥与 BCL 逐字节对比（固定长度表 + 120 个随机用例）通过；坏标签测试通过。诊断期间曾修正位反转矩阵与归约溢出项，最终版本通过。

## 实测（Windows x64，Release，16×1200B 明文/代，GFNI FEC 已在同树）

| 指标 | .NET 11 内置 AesGcm 基线 | 托管 AES-NI/PCLMUL |
| --- | --- | --- |
| `--mode components` AEAD-only | 约 2.19–2.20 GB/s（8.6–9.0 µs/代） | 2.2027 GB/s（8.49–8.82 µs/代） |
| `--mode components` combined（+GFNI FEC） | 约 2.17 GB/s（`artifacts/m0/gfni-components.json`） | 1.7455 GB/s（10.67–11.47 µs/代，`artifacts/m0/simd-components.json`） |
| `--mode hotloop` | 约 1.87–2.17 GB/s（早前基线） | 1.7941 GB/s（10.70 µs/代，`artifacts/m0/simd-hotloop.json`） |

根因微基准（`.probe`，同机）：单独 AES-NI CTR 为 4.662 GB/s（4.118 µs/代，约 257 ns/消息），完整 Seal 为 2.150 GB/s（8.931 µs/代），差额约 4.8 µs/代在 GHASH 与归约；即使 GHASH 零成本，4.118 µs CTR + 2.13 µs FEC 也只能到约 3.1 GB/s（19200 B / 6.25 µs），低于当时的 Go 4.77 GB/s 所需的约 5.25 GB/s（3.66 µs/代，110% 门槛）。本机 .NET 11 的托管 API 未暴露 VAES/VPCLMULQDQ（`Avx10v1/v2.IsSupported=false`，`Aes` 只有 Vector128，`Pclmulqdq.V512` 有但不足以补 CTR 的 128 位限制），因此在托管层无法沿用上游 512 位多缓冲收益。

## 决定与回滚

- 按 PLAN“未经对拍/无重复收益不进主线”的规则，**否决其作为默认 AEAD**：`Aes256GcmKey` 不实例化 `AesGcmSimd`，生产路径为 Intel IPsec MB（可用时）或 BCL。该实验在主线选项出现前曾短暂设为默认，已撤回；没有发布过带它作为默认的实现。现在它只是 internal 实验代码，由 `AesGcmDifferentialTests` 直接实例化测试（无 GFNI 的主机提前返回跳过）。
- 具体证据：同机单次组件/热循环测量而非三次交替 A/B（在该阶段已明确比 BCL 更慢，无需继续投入）；保留原始数据路径供复查：`artifacts/m0/simd-components.json`、`simd-hotloop.json`（本机 gitignored），以及与本记录同提交的文档。
- 回滚/清理：未来若删除实验代码，删 `AesGcmSimd.cs` 与 `AesGcmDifferentialTests.cs` 的 `AesGcmSimd` 调用即可，不影响默认后端；相关矩阵/归约修正经验仅作为记录。不得以本实验替代原生后端或降低 gate。
