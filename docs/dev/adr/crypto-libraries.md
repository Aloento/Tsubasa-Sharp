# ADR：密码学库与 AEAD/FEC 后端选择

| 项 | 内容 |
| --- | --- |
| 状态 | **M0 采纳**（仅热路径与密码原语；不是生产安全审计结论）。v12 更新：原生库路径仍仅 Windows x64；全解决方案 596 项（Crypto 38 + Protocol 124 + Carrier 45 + FakeTcp 62 等）测试与 CI run `51631027395` 通过 |
| 日期 | 2026-12-24（v12 更新测试/CI 状态） |
| 关联 | [PLAN](../../PLAN.md) §5.7、§5.8 O1/O2/O5、§10.2；[M0 报告](../m0-report.md)；[基准方法与结果](../benchmarks/final/summary.md)；[优化记录](../optimize/) |

## 1. 决策

1. **AES-256-GCM 封包（Seal）**：在 Windows x64 上，若随仓库提供的 Intel IPsec MB 3.1.0-dev（commit `9a691004278e34c85df42fe8902dbaf6564b2214`）动态加载成功、管理器自检通过且 CPU 具备 AES-NI + PCLMULQDQ，则 `Aes256GcmKey.SealBatch` 使用其 VAES/VPCLMULQDQ 多缓冲 AES-256-GCM burst 任务。任何一步失败或位于未打包平台/其他架构时，回退到 .NET 11 内置 `System.Security.Cryptography.AesGcm`。
2. **AES-256-GCM 解包（Open）**：M0 一律使用 .NET 11 内置 `AesGcm.Decrypt`，标签验证失败抛 `AuthenticationTagMismatchException`。原生库在 M0 只承担 Seal，不声称解密也已接入。
3. **PSK**：Argon2id 由 `BouncyCastle.Cryptography 2.7.0` 提供（t=3、m=65536 KiB、p=4、32 字节输出、固定域分隔 salt）。这是**现有上游格式的复现**，不是新设计。
4. **X25519 / HKDF**：优先 .NET 11 内置 X25519 与 `HKDF`；若 X25519 内置路径不可用，`X25519Agreement.DeriveSharedSecret` 回退到 BouncyCastle 的同一 RFC 7748 实现。
5. **ML-KEM-768**：使用 BouncyCastle 2.7.0（本机 .NET 11 `MLKem.IsSupported` 为 false；测试记录了该事实）。
6. **FEC**：项目自有的 `FecStripeEncoder` 实现上游 GF(256) 0x11D 条带关系。运行时选择：GFNI + AVX-512F → `gfni512` 四修复符号联合内核；否则 AVX2 → `avx2-pshufb`；否则标量查表。M0 只实现上游的 xorshift baseline 系数生成，**不是** streams 使用的 mixed 系数编码。
7. **不进入主线**：实验性的托管 AES-NI/PCLMUL SIMD `AesGcmSimd` 保留为 `internal`、由测试直接覆盖，未接入 `Aes256GcmKey`；原因是实测没有胜过 .NET 内置实现（见 §5）。M0 未链接 BoringSSL/OpenSSL；若未来跨平台原生 AEAD 需要，应另立 ADR，保留 BCL 回退与相同 KAT。

## 2. 版本、来源与许可证

| 组件 | 版本 / 证据 | 许可证 |
| --- | --- | --- |
| .NET SDK / 运行时 | SDK 11.0.101；`Microsoft.NETCore.App 11.0.1`（`dotnet --info`） | MIT |
| BouncyCastle.Cryptography | NuGet 2.7.0（`Directory.Packages.props` 固定） | MIT |
| Intel IPsec MB | 版本串 `3.1.0-dev (9a691004278e)`；上游 commit `9a691004278e34c85df42fe8902dbaf6564b2214`；构建时间 2026-12-24 | BSD-3-Clause；原库自带 `LICENSE` 与 `LICENSE.OpenSSL` 文本已随 DLL 放在 `native/win-x64/` |
| Go（仅上游 oracle，不进入运行时） | 构建工具链 go1.27.3（oracle 自报）；上游 tsubasa commit `808c8d6b231d4e1fc29f75843717d72ce63227ff` | 仅作基准/规范对照 |

> 更正与精确来源：Intel IPsec MB 仓库 `https://github.com/intel/intel-ipsec-mb.git` 的 commit 为 `9a691004278e34c85df42fe8902dbaf6564b2214`。本机用 MinGW-w64 GCC 16.2.0、NASM 2.16.03、Ninja 1.13.2、CMake 4.5.2、Git for Windows Perl 构建共享库（`-DBUILD_LIBRARY_ONLY=ON -DBUILD_SHARED_LIBS=ON`，默认 SAFE_OPTIONS）。仓库内 `native/win-x64/libIPSec_MB.dll` 是本次提交的产物，大小 5,405,184 字节，SHA-256 `87e0729e022db9ad9e82c8adc3f5429bb5492e2e2b2c879632c5297f1acd78b0`。相同脚本重建曾得到不同 SHA-256（例如首次构建 `dca62fec...`）；版本串与测试一致，因此哈希只标识提交的二进制，不承诺可重复构建比特一致。

原生 DLL 只依赖 `bcrypt.dll`、`KERNEL32.dll` 与 UCRT API 集，没有 MinGW 运行时 DLL 依赖。构建脚本：[scripts/native/build-ipsec-mb.ps1](../../../scripts/native/build-ipsec-mb.ps1)；许可证副本：`native/win-x64/LICENSE.intel-ipsec-mb`、`native/win-x64/LICENSE.OpenSSL`。

## 3. P/Invoke 边界

- 入口是 `Aes256GcmKey.SealBatch(ReadOnlySpan<AesGcmBatchItem>)`；M0 的基准每代一次提交 16 个源包。输入项是公开的 `AesGcmBatchItem`（nonce/明文/密文/tag/AAD 五个 `byte*` 加两个 `int` 长度），缓冲区归调用方所有并在调用期间必须固定。`Seal` 是单项重载。
- 原生包装 `AesGcmIpsacMb`（`internal sealed unsafe`，`IDisposable`）用 `NativeLibrary.TryLoad/GetExport` 与 `delegate* unmanaged[Cdecl]` 函数指针调用，不使用静态链接或 `DllImport` 解析器。
- 二进制布局在代码中显式声明并用本机 C 探针核对：`IMB_JOB` 为 184 字节（8 字节对齐），`GCM key_data` 为 1264 字节（64 字节对齐）。调用顺序：`alloc_mb_mgr` → `init_mb_mgr_auto` → `imb_get_features`（要求 AES-NI、PCLMULQDQ 位；若报告有自测位则要求自测通过）→ `imb_aes256_gcm_pre` → 用一个零长度模板 job 调一次 `imb_set_session` 并缓存 `suite_id[2]` → 每个 burst 用 `imb_get_next_burst` 取槽位、填 job、`imb_submit_burst_nocheck`；结束时 `imb_flush_burst`。每个 key 对象持有独立的 `IMB_MGR` 与扩展密钥，**不可并发调用**。
- 每个 job 清零后写 `enc_keys/dec_keys=&key_data`、`key_len=32`、`cipher_mode=IMB_CIPHER_GCM(5)`、`cipher_direction=ENCRYPT(1)`、`hash_alg=IMB_AUTH_AES_GMAC(9)`、`chain_order=1`、`msg_len_to_cipher/hash=明文长度`、`iv_len=12`、`tag_len=16`、AAD 指针与长度、`suite_id` 和 `session_id=0`。`src/dst` 允许分离（基准里明文在 pinned 输入缓冲、密文在 pinned 帧缓冲）；空明文用非空 dummy 指针配零长度。
- 失败处理：库缺失、加载失败、非 x64、CPU 特性不足、自测失败或 key 初始化错误均在 `TryCreate` 中返回 `null` 并写入诊断串，回退 BCL；burst 过程中若返回 0 进度、状态非 `IMB_STATUS_COMPLETED(3)` 或错误码非 0，则转为 `CryptographicException`，不会跨 P/Invoke 边界抛托管异常。释放时清零并释放 key_data，调用 `free_mb_mgr`。
- 解密仍由 BCL 负责；原生后端不接收未验证标签的密文输出。测试对每个样本用 BCL `Open` 校验原生 Seal 的密文和标签。

## 4. 运行时选择、回退与平台矩阵

- 环境变量 `TSUBASA_AEAD_BACKEND=bcl` 或 `builtin`（不区分大小写）：强制 .NET 内置，不加载原生库。
- 环境变量 `TSUBASA_IPSEC_MB_PATH`：指定单个原生库路径；文件不存在时直接回退并记录原因。未设置时按顺序找：`AppContext.BaseDirectory/libIPSec_MB.{dll,so,dylib}`、`AppContext.BaseDirectory/runtimes/<RID>/native/…`、从基目录向上最多 8 层的 `native/<RID>/…`。
- Windows 构建会把 `native/win-x64/libIPSec_MB.dll` 与两份许可证复制到输出/发布目录（`TsubasaSharp.Crypto.csproj` 中 `OS == Windows_NT` 条件）。仅承诺 Windows x64 已打包原生库；其他平台按非 x64、缺少同名文件或 OS 分支回退 BCL。

| 平台 / RID（目标） | M0 打包/路径 | 本会话验证状态 |
| --- | --- | --- |
| Windows x64（本机） | 原生 DLL 随输出；`Aes256GcmKey` 默认选 Intel IPsec MB；FEC 本机选 `gfni512` | **实测通过**：Crypto 38 项（含原生默认路径、强制回退与差分/解码器），全解决方案 596 项本地 Release 通过（`88cfd13`；CI run `51631027395` 两 OS 成功）；原生 burst 差分与基准见 [M2 报告](../m2-report.md)、[基准汇总](../benchmarks/final/summary.md) |
| Windows x64，无原生库/禁用 | `TSUBASA_AEAD_BACKEND=bcl` 或强制 BCL 测试构造 | **实测通过**：强制 BCL 的 Crypto 回退测试 27/27 通过，回退分支/差分与 NIST GCM 向量覆盖；当前 Crypto 共 38 项，不把 BCL 专项 27 项写成全解决方案 596 项均走 BCL |
| Linux x64 | 未随仓库打包 `.so`；回退 BCL；FEC 运行时选择 | CI run `51631027395`（`88cfd13`）在 `ubuntu-latest` 构建并通过全解决方案 596 项测试（Linux 走 Crypto BCL 回退路径）；未在 Linux 上构建/加载 Intel IPsec MB，也未做 Linux 原生加速基准 |
| macOS arm64/x64、Linux arm64、Android/iOS、Windows arm64 | 无 Windows 原生库；回退 BCL；FEC 依赖运行时特性 | **这些平台的原生加速/密码学专项未验证**：macOS/Linux arm64/Windows arm64/iOS 未在对应平台运行密码学测试，Android 只有 CI CoreCLR 壳层启动、没有原生密码学路径证据；桌面壳与 Linux x64 测试通过不能外推为这些平台的原生库通过 |
| x64 CPU 无 GFNI/AVX2 | 原生库仍需 AES-NI+PCLMULQDQ；FEC 降级 AVX2/scalar | 回退代码存在；本机只有 GFNI 主机，无降级实机数据 |

## 5. KAT、差分与测量证据

测试命令（Release，`.NET 11.0.1`）：

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
& "$env:USERPROFILE\.dotnet\dotnet.exe" build TsubasaSharp.slnx -c Release
& "$env:USERPROFILE\.dotnet\dotnet.exe" test TsubasaSharp.slnx -c Release --no-build
# 2026-12-24 最终结果（88cfd13）：全解决方案 596 passed（10 个测试项目，其中 Crypto 38）；0 warnings / 0 errors；CI run 51631027395 两 OS 成功
# 历史快照（456f2fc）：Crypto 38 + Protocol 55 = 93 passed；M0 时 Crypto 单套为 27，CI run 51485260867
```

| 原语 | 独立向量 / oracle | 测试文件 |
| --- | --- | --- |
| Argon2id→PSK | 两条独立 Argon2id 向量（非本实现产生）+ 确定性/口令分离 | `tests/TsubasaSharp.Crypto.Tests/Argon2KatTests.cs` |
| X25519 | RFC 7748 §6.1 内置与 BouncyCastle 回退各一遍 | `X25519AndHkdfTests.cs` |
| HKDF | RFC 5869 测试用例 1（PRK 与 42 字节 OKM） | 同上 |
| 会话密钥表 | Go 独立 oracle：初始 c2s/s2c/chain、普通升级 `sha256(ek||ct)`、hybrid 升级 `sha256(label||ek||ct)`、无 PQ capability 行为 | 同上 + `Vectors/session-key-schedule.json`；生成器 `benchmarks/oracle/katgen/main.go` |
| ML-KEM-768 | Go `crypto/mlkem` 固定 64 字节种子公钥、Go 密文解封装、BC 封装/解封装往返 | `MlKem768KatTests.cs` + `Vectors/mlkem768-kat.json` |
| AES-256-GCM | NIST GCM TC13（空明文）、TC16（64 字节明文，AAD 16 字节）、篡改拒绝；当前默认原生/BCL 路径覆盖 | `AesGcmKatTests.cs` |
| 托管 SIMD GCM（实验） | 与 BCL 在长度 0..1200、多种 AAD、随机密钥下逐字节差分；无 GFNI 主机上跳过 | `AesGcmDifferentialTests.cs`；`AesGcmSimd.cs` 仅 `internal` |
| Intel IPsec MB 原生批量 | 120 组长度 0..1201、AAD 0..65、超过 64-job burst 边界；与 BCL 密文/tag 逐字节一致并用 BCL Open 回读；空批、非法指针/长度拒绝 | `IpsacMbNativeTests.cs` |
| FEC 编码器 | 独立标量方程、上游 Go fixture 逐字节 4 个修复符号、混合长度与代数、零修复、零拷贝前缀源、参数校验、稳态 0 托管分配 | `FecEncoderTests.cs` + `Vectors/fec-upstream-kat.json` |
| FEC 解码器（M2） | 上游 Go encoder/decoder oracle 5 场景 KAT：不同长度与丢失、k=8 全丢、混合重复、多代交错、k=256 部分丢失 | `FecDecoderTests.cs` + `Vectors/fec-decoder-kat.json`；见 [M2 FEC 证据](../evidence/m2-fec-core.md) §2.1 |

关键会话表修正（依据 `PROTOCOL.md` §6 与 upstream `crypto/crypto.go:508-524`、`link/pq.go:339,372`、`crypto/hybrid.go:87-95`）：普通两阶段 ML-KEM 升级的 transcript 是原始 `ek||ct`；只有 QUIC look 一次性混合握手在 `ek||ct` 前加 `tsubasa-hybrid-v1|`。C# API 分为 `DeriveUpgraded`、`DeriveHybridUpgraded` 与通用的 `DeriveUpgradedFromTranscript`，两套 Go KAT 均通过。

FEC 验证向量来自上游 `internal/fec`（只读参考副本生成），实现未复制上游源码；上游算法仅作行为 oracle。解码器 KAT 与 CLI 外层 FEC 集成见 [M2 报告](../m2-report.md)：只覆盖 baseline xorshift 系数与普通 v2 UDP，不含 streams mixed FEC、HARQ/NACK 运行时或重排。

## 6. 被否决或暂缓的替代方案

- **纯托管 AES-NI + 128 位 PCLMUL GHASH (`AesGcmSimd`)**：实现并逐字节对拍通过，但 16×1200B 每代 Seal 约 8.9 µs（2.20 GB/s），与 .NET BCL 内置（约 8.6–9.0 µs、2.19–2.20 GB/s）相当或更慢；与 GFNI FEC 合并热循环约 1.8 GB/s，明显低于 BCL 基线。M0 主机没有可用的托管 VAES/VPCLMULQDQ API（`Avx10v1/v2` 报告 false），因此不满足“有可重复收益才进主线”的规则，保留代码仅作差分实验。详见 [优化记录 0003](../optimize/0003-rejected-managed-aes-gcm-simd.md)。
- **BoringSSL / OpenSSL 3.x**：用户已授权可链接，但 Intel IPsec MB 3.1.0-dev 在本机直接提供了匹配的 VAES/VPCLMULQDQ 多缓冲 GCM，先实现并测量；没有证据表明需要再引入 BoringSSL/OpenSSL。未来若 Linux/macOS/ARM 需要原生 AEAD，需另写 ADR（版本/许可证/KAT/回退/运行时选择）后再接入。
- **把原生解密一并接入**：目前 `Open` 仍由 BCL `AesGcm` 负责（已验证标签拒绝），原生库在主线只承担 Seal；M0 当时数据面尚未实现，后续若接入原生 Open 仍需基准、差分与回退证据后再评估。

## 7. 风险与未决

1. 原生库仅 Windows x64 构建/测试；Linux x64 仅验证 BCL 回退测试路径，macOS、ARM64、Android 的真实原生加密构建/运行证据缺失（Android 当前仅有 CI CoreCLR 壳层；见 [M0 报告](../m0-report.md) 与 [M2 报告](../m2-report.md)）。
2. 原生 `imb_set_session` 只在 key 创建时调用一次、之后复用 `suite_id`/`session_id=0`；这依赖当前 3.1.0-dev 的实现行为。升级 IPsec MB 时必须重跑全部原生测试与基准并核对上游源码；若行为变化需要恢复“每 job 调用 `imb_set_session`”或显式验证 session 字段。当前全解决方案 596 项测试（`88cfd13`，其中 Crypto 38 项，含原生/回退/差分/解码器）与基准 digest 均通过。
3. Intel IPsec MB 项目版本带 `-dev` 后缀（commit 固定）；发布二进制与许可证随仓库保存，但不构成长期供应链或安全审计。重新构建可能得到不同 SHA-256（见 §2），需重新记档。
4. `AesGcmSimd` 为内部实验代码，不在生产路径；在无 GFNI 的主机上测试会提前返回（跳过），因此不产生该后端的覆盖率声明。
5. BouncyCastle 与 .NET 内置的侧信道/定时属性不在 M0 威胁模型审计范围；M0 只证明正确性向量和 API 可用。

## 8. 复现

```powershell
# 全量构建/测试（隐式构建 Benchmark 与 Avalonia 外壳）
& "$env:USERPROFILE\.dotnet\dotnet.exe" build TsubasaSharp.slnx -c Release
& "$env:USERPROFILE\.dotnet\dotnet.exe" test TsubasaSharp.slnx -c Release --no-build

# 可选：验证 Windows 原生 BCL 回退（结果应为 AesGcm (.NET built-in)）
$env:TSUBASA_AEAD_BACKEND = 'bcl'
& "$env:USERPROFILE\.dotnet\dotnet.exe" test TsubasaSharp.slnx -c Release --no-build
# 或仅跑原生/回退测试
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release --no-build --filter IpsacMbNativeTests

# 从上游固定 commit 重建原生库并复制到 native/win-x64（需 MinGW/NASM/CMake/Ninja）
pwsh -File scripts/native/build-ipsec-mb.ps1
```
