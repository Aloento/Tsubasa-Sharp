# 优化记录 0001：GFNI/AVX-512 FEC 内核与零拷贝源视图

| 项 | 内容 |
| --- | --- |
| 状态 | **采纳**（M0 热路径） |
| 日期 | 2026-12-24 |
| 范围 | `src/TsubasaSharp.Crypto/Fec/FecStripeEncoder.cs`、`src/TsubasaSharp.Benchmarks/Program.cs` |
| 关联 | [PLAN](../../PLAN.md) §5.2.4、§5.8 O1/O2；[crypto ADR](../adr/crypto-libraries.md)；[基准方法](../benchmarks/methodology.md) |

## 假设

上游 FEC 在本机已是 GFNI/AVX-512 内核；只做标量/AVX2 会把 C# 合成热循环的 FEC 部分拖到约 3.4–3.6 µs/代。把 0x11D GF(256) 乘加映射到 .NET 11 暴露的 `Gfni.V512.GaloisFieldAffineTransform`，用一次 64 字节加载同时更新 4 个修复符号，并把源符号按 64 字节补齐、以指针视图交给编码器，可以消除逐源复制与尾部标量循环。

## 改动

1. 保留标量查表（`scalar-table`）作为无 SIMD 主机回退与测试 oracle；保留 AVX2 nibble LUT 路径（`avx2-pshufb`）处理非 4 倍数修复符号。
2. `GfniMatrices` 在类型初始化时为每个系数构造 8×8 GF(2) 矩阵；本机用探针对全部 256×256 个 `(c,x)` 与查表结果对拍（0 个不一致）。矩阵布局必须匹配 GFNI 的行/位序，不能用直觉上的单位矩阵。
3. 新增 512 位四修复符号内核 `AddFourRepairsGfni`：外层每次处理 64 字节块，内层遍历源符号，一次加载 source vector 后与 4 个修复累加器做 GFNI 相乘并 XOR；修复缓冲按 64 字节步长读取。剩余的 1–3 个修复走单修复 AVX2 路径。
4. 源符号内部行跨度 `_stride = Align64(maxSymbolLength)`；新增 `AddPrefixedSource(byte* symbol, int symbolLength)` 零拷贝入口，要求调用方提供 BE16 长度前缀、实际载荷及对齐后的零填充，并在 `Seal` 前保持固定。`Seal` 直接把外部指针传入内核，不再复制到内部 slab。`AddSource` 复制路径仍保留给普通调用者与基准的 `fec-only` 组件。
5. 缓存 `_sealPointers` 数组，避免 `Seal` 每次分配；新增 `GetPaddedSymbolLength` 作为调用方缓冲大小契约。基线的 xorshift 系数生成保持不变，线格式与上游 fixture 逐字节一致。

## 证据（Windows x64，Release，同机分时组件测量，非严格三次交替 A/B）

| 阶段 | 负载 | 结果 |
| --- | --- | --- |
| 仅 AVX2/标量内核（早期基线） | `--mode components`，16×1200B 明文、4 个修复符号 | FEC-only 中位 5.59 GB/s（约 3.41–3.55 µs/代） |
| GFNI 512 四修复内核 | 同上；`artifacts/m0/gfni-components.json` | FEC-only 8.68–9.02 GB/s（约 2.13–2.21 µs/代），约 1.55× 提升 |
| 零拷贝源视图 + 64B 补齐 | `artifacts/m0/native-components-quick3.json`（原生 AEAD 已启用，与 FEC 无关） | FEC-only 10.32 GB/s（1.85–1.91 µs/代）；combined 5.34 GB/s（3.565–3.676 µs/代） |
| 功能对拍 | `dotnet test ... -c Release` | 27/27 通过（含上游 Go fixture、标量方程、零拷贝校验、稳态 0 分配） |

注：组件模式中的 `fec-only` 走复制入口 `AddSource`，所以上表最后一行比 GFNI 初版多出的收益不能全部归因于零拷贝；每次运行的原始 JSON（本会话 gitignored 的 `artifacts/m0/`）保留在本地，正式提交的原始数据位于 [docs/dev/benchmarks/final/raw/](../benchmarks/final/)，正式 gate 结论看 [最终汇总](../benchmarks/final/summary.md)。本记录的数据是 M0 探索性前后对照，未满足 O7 所述“每项至少三次交替 A/B 中位数”的完整治理格式；最终 gate 使用逐轮交替三次的正式结果。

## 风险 / 回滚

- 正确性由 `FecEncoderTests`（上游 fixture、混合长度、代数、零拷贝校验、分配为 0）保护；本项目没有为加速而改变 GF(256) 多项式、系数生成或修复符号语义。
- 不支持 GFNI 的 CPU 走 AVX2/标量；该回退只有代码与单元测试覆盖，没有实机基准。
- 回滚：将 `FecStripeEncoder.cs` 与基准帧布局恢复到 `9f8d5b5` 的基线版本（保留 `Aes256GcmKey` 原生批次实现）；或在运行时通过移除 `GfniMatrices` 的探测路径回退 AVX2。基准 JSON 与摘要保留供复查。
