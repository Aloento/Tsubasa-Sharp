# ADR：密码学库与 AEAD 后端选择（AWS-LC；Intel IPsec MB 历史）

| 项 | 内容 |
| --- | --- |
| 状态 | **v19 当前：AWS-LC 原生 AES-256-GCM + BCL 回退**；Intel IPsec MB 已删除。当前库级运行时矩阵见 [全平台原生 AEAD ADR](native-aead-matrix.md)，本文记录密码库总体决策与历史变更；不是生产安全审计结论 |
| 日期 | 2026-12-24（v19） |
| 关联 | [原生 AEAD 矩阵 ADR](native-aead-matrix.md) · [PLAN](../../PLAN.md) §5.7、§5.8、§10.2 · [M0 报告](../m0-report.md) · [基准汇总](../benchmarks/final/summary.md) · [优化记录](../optimize/) · [原生来源清单](../../../native/PROVENANCE.md) · [第三方声明](../third-party-notices.md) |

## 1. 当前决策

1. **AES-256-GCM 首选原生实现：AWS-LC v5.19.0**。通过动态加载的 `libtsubasa_awslc` 调用 `EVP_AEAD_aes_256_gcm`（16 B tag），支持 Seal/SealBatch/Open 与认证失败映射。缺库、平台不支持、AES 硬件能力或自检失败时整个进程回退 .NET BCL `System.Security.Cryptography.AesGcm`；原生不可用不应导致协议实现崩溃。
2. **版本固定与来源**：AWS-LC tag `v5.19.0`，commit `99ba05918ab9a80159d7404f8aefc2c21fb668ed`；源归档 SHA-256 `c11806b5b53c781916d31e1e966ba68ee76d5c3ec30e0b11fab25702736a2929`。原生库由固定源码构建后随仓库提供（win-x64 为本地 MinGW，其余已记录 RID 由 CI 构建），不是从包管理器取得；具体 RID 文件/哈希见 [native/PROVENANCE.md](../../../native/PROVENANCE.md)，许可文本随库放在 `native/<rid>/`。
3. **禁用与诊断**：`TSUBASA_AEAD_BACKEND=bcl`（或 `builtin`）强制 BCL；`TSUBASA_AEAD_LIBRARY_PATH` 指定原生库；测试可用 `TSUBASA_AEAD_REQUIRE_NATIVE=1` 禁止回退、`TSUBASA_AEAD_EXPECT_BACKEND=awslc|bcl` 断言实际后端。状态通过 `NativeBackendStatus` 暴露。
4. **保留的其它原语**：Argon2id 用 `BouncyCastle.Cryptography 2.7.0`（t=3、m=65536 KiB、p=4、32 B、固定域分隔 salt，复现上游格式）；X25519/HKDF 优先 .NET 11 内置，X25519 不可用时回退 BC RFC 7748；ML-KEM-768 用 BC 2.7.0（本机 .NET 11 `MLKem.IsSupported=false` 有测试记录）。
5. **FEC 仍为项目自有托管内核**：`FecStripeEncoder`/解码器实现上游 GF(256) 0x11D baseline 系数；运行时优先 GFNI + AVX-512F → `gfni512`，否则 AVX2 → `avx2-pshufb`，否则标量。不是 streams 的 mixed 系数，也不是原生 AEAD 的替代。
6. **不再保留 Intel IPsec MB**：提交 `7d87540` 删除其实现、专用测试、脚本、DLL 与许可证；v19 不保留 IPsec 构建/加载路径，不再将其记录为当前通过项。实验性托管 AES-NI/PCLMUL SIMD 实现不进入主线。

## 2. 原生后端矩阵（库级）

| RID | 随仓库库 | 实测后端 | 结果与边界 |
| --- | --- | --- | --- |
| win-x64 | `native/win-x64/libtsubasa_awslc.dll` | AWS-LC | 运行矩阵 51/51，`EXPECT=awslc` 且 `REQUIRE_NATIVE=1`；本地用 MinGW 构建，不宣称与 CI MSVC 产物逐字节相同 |
| linux-x64 | `native/linux-x64/libtsubasa_awslc.so` | AWS-LC | 运行矩阵 51/51 `awslc`；仅 glibc 类发行版，musl/静态未测 |
| linux-arm64 | `native/linux-arm64/libtsubasa_awslc.so` | AWS-LC | 运行矩阵 51/51 `awslc`；交叉编译，未做该 RID NativeAOT 产品/性能验收 |
| osx-arm64 | `native/osx-arm64/libtsubasa_awslc.dylib` | AWS-LC | 运行矩阵 51/51 `awslc`；未做 macOS 公网性能/产品 AOT 验收 |
| win-arm64 | 无 | BCL | 运行矩阵 51/51，`EXPECT=bcl`；AWS-LC 该 RID 链接失败 `LNK1112`，仅证明自动回退 |
| android-arm64 / android-x64 | `native/android-*/libtsubasa_awslc.so` | AWS-LC（若打包加载），否则 BCL | **仅 NDK 交叉编译**；未打包进 APK、未在模拟器/真机加载，不宣称加速 |
| ios-arm64 | 无 | BCL（设计预期） | 没有 iOS 工程目标，未构建/运行；Apple CryptoKit/CommonCrypto 未接入，不是实测通过 |

- 运行时验证为 GitHub Actions run **`51664077736`**（`e45d355`）五 job 全部 success：前四个原生 RID 各 51/51 通过，win-arm64 51/51 的 BCL 断言通过；原始记录 [run.json](../evidence/awslc-runtime-51664077736/run.json)、[jobs.tsv](../evidence/awslc-runtime-51664077736/jobs.tsv)。原生构建 run `51656560628`（`a3b3f39`）产出 linux-x64、linux-arm64、osx-arm64、android-arm64、android-x64 共享库；win-x64 另有本地 MinGW 构建。
- **结论边界**：只证明 Crypto 库的加载/回退与 51 项测试，不证明 CLI/服务 NativeAOT、Android APK、iOS App、端到端吞吐或所有 RID 测试。v19 本地全解 Release 638 项通过、构建 0 警告/错误；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认历史全量 CI 为 `51646942315`（`3cb0cd3`，617 项）。

## 3. P/Invoke 与回退安全

- `AesGcmAwsLc` 动态解析 `EVP_aead_aes_256_gcm`、`EVP_AEAD_key_length/nonce_length`、`EVP_AEAD_CTX_new/free`、`EVP_AEAD_CTX_seal_scatter/open_gather`、`EVP_has_aes_hardware`、`OpenSSL_version`。每次加载先做版本、AES 硬件能力、NIST/AAD/篡改自检；失败才选 BCL。
- 每个 `Aes256GcmKey` 有独立上下文，允许易失非托管缓冲与零拷贝批次；密钥由原生上下文持有；认证失败抛 `AuthenticationTagMismatchException`，不移交未认证明文。释放走 `EVP_AEAD_CTX_free`；调用方保证缓冲生命周期覆盖调用。
- 搜索顺序：显式路径、应用目录、`runtimes/<rid>/native`、向上有限层父目录的 `native/<rid>/`；不存在该 RID 库时项目只输出托管代码并允许构建，实际自动回退 BCL。
- [AesGcmAwsLcTests.cs](../../../tests/TsubasaSharp.Crypto.Tests/AesGcmAwsLcTests.cs) 覆盖版本/自检、NIST、AAD/篡改、与 BCL 随机差分、单次/批量 Seal/Open、指针校验、环境禁用与期望后端；Crypto 当前 51 项。BCL 回退测试仍保留，但不再用旧 27 项快照代表当前总数。

## 4. 历史 Intel IPsec MB 决策（已被 v19 取代）

- v12 及以前，Windows x64 使用随仓库的 Intel IPsec MB 3.1.0-dev 做 Seal，其它平台/失败回退 BCL。M0 历史 CoreCLR 正式热循环 5.459 vs Go 4.776 GB/s（1.1431×）、历史 NativeAOT CI 单次 5.441 vs CoreCLR 5.602 GB/s（0.9711×，`gfni512` + Intel IPsec MB）以及 alloc/soak 均在该历史路径产生，见 [M0 报告](../m0-report.md) §4–§5 与 [final/summary.json](../benchmarks/final/summary.json)。
- v19 切换 AWS-LC 后**没有重跑 hotloop/AOT 性能与 alloc/soak**；上述数字只作历史 Intel 基线，不是 AWS-LC 或其他当前平台的性能、分配或门槛结论。自动包长实验 `436c626` 有害已由 `bc4b0f6` 完整回滚，见 [优化记录 0005](../optimize/0005-rejected-auto-sizing.md)。

## 5. 复现与后续

```powershell
# v19 本地全量（Windows x64 当前 638 项；v19 全量 CI run `51678599292`（`eef41c1`）success）
dotnet build TsubasaSharp.slnx -c Release --nologo
dotnet test TsubasaSharp.slnx -c Release --no-build --nologo

# 指定后端（Windows x64：要求 AWS-LC，不能加载即失败；其它 RID 使用对应原生库）
$env:TSUBASA_AEAD_REQUIRE_NATIVE = '1'; $env:TSUBASA_AEAD_EXPECT_BACKEND = 'awslc'
dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release --no-build
Remove-Item Env:TSUBASA_AEAD_REQUIRE_NATIVE, Env:TSUBASA_AEAD_EXPECT_BACKEND
$env:TSUBASA_AEAD_BACKEND = 'bcl'; $env:TSUBASA_AEAD_EXPECT_BACKEND = 'bcl'
dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release --no-build
Remove-Item Env:TSUBASA_AEAD_REQUIRE_NATIVE, Env:TSUBASA_AEAD_EXPECT_BACKEND, Env:TSUBASA_AEAD_BACKEND
```

- 原生构建工作流 `.github/workflows/m0-awslc-native.yml`；运行时矩阵 `.github/workflows/m0-aead-runtime.yml`；脚本与固定源码说明见 `scripts/native/` 与 [native/PROVENANCE.md](../../../native/PROVENANCE.md)。
- **仍缺**：Windows ARM64 原生汇编/链接、Android 真实打包加载、iOS 工程/系统加密集成、AWS-LC 的 hotloop/AOT/长稳性能与移动端端到端验证。实现与边界以 [原生 AEAD 矩阵 ADR](native-aead-matrix.md) 为准；门槛未降低。
