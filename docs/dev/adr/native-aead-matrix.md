# ADR：全平台原生 AEAD 后端（AWS-LC + BCL 回退）

- 状态：已实施原生库、运行时选择、回退与 CI 矩阵；移动端运行时仍未验证
- 日期：2026-12-24
- 取代：Intel IPsec MB 作为历史阶段基线；相关代码、测试、脚本、DLL 与许可证已从仓库移除

## 1. 决定

1. AES-256-GCM 的首选原生实现为 **AWS-LC v5.19.0** `EVP_AEAD_aes_256_gcm`（tag 16），通过运行时动态加载的 `libtsubasa_awslc` 调用。它取代 Intel IPsec MB，不再保留 IPsec 构建/加载路径。
2. 每次尝试加载都先做版本、AES 硬件能力与 NIST/AAD/篡改自检；任一条件不满足时整个进程回退到 .NET BCL `System.Security.Cryptography.AesGcm`。禁用方式：`TSUBASA_AEAD_BACKEND=bcl`（或 `builtin`）。显式库路径：`TSUBASA_AEAD_LIBRARY_PATH`。
3. 测试环境变量：`TSUBASA_AEAD_REQUIRE_NATIVE=1` 把“原生不可用”由允许回退变为失败；`TSUBASA_AEAD_EXPECT_BACKEND=awslc|bcl` 断言实际选择。CI 原生矩阵在指定平台设置期望值。
4. 加载失败必须静默降级（诊断通过 `NativeBackendStatus` 暴露），不得让协议实现因缺少可选原生库而崩溃。

## 2. 固定版本与许可

- 项目：<https://github.com/aws/aws-lc>；tag `v5.19.0`，commit `99ba05918ab9a80159d7404f8aefc2c21fb668ed`。
- 源归档：`https://github.com/aws/aws-lc/archive/refs/tags/v5.19.0.tar.gz`，SHA-256 `c11806b5b53c781916d31e1e966ba68ee76d5c3ec30e0b11fab25702736a2929`。
- 许可：AWS-LC 新增部分 Apache-2.0 OR ISC；BoringSSL 派生部分 ISC；OpenSSL 派生部分 Apache-2.0。每个 `native/<rid>/` 均随库附带原样 `LICENSE.aws-lc`、`NOTICE.aws-lc`；完整第三方说明见 [third-party-notices](../third-party-notices.md)。
- 构建选项：`CMAKE_BUILD_TYPE=Release`、`BUILD_SHARED_LIBS=1`、`BUILD_TESTING=OFF`、`BUILD_LIBSSL=OFF`、`BUILD_TOOL=OFF`、`DISABLE_GO=ON`、`DISABLE_PERL=ON`，目标 `crypto`；产物重命名为 `libtsubasa_awslc.{dll,so,dylib}`。
- 构建工作流：`.github/workflows/m0-awslc-native.yml`。2026-12-24 的 run `51656560628`（提交 `a3b3f39`）构建了下列 Linux/macOS/Android/Windows x64 共享库；源构建脚本在 `scripts/native/`。
- 二进制来源清单与哈希见 `native/PROVENANCE.md`。这些文件是从固定源码与 CI 工作流产生的二进制，不是从包管理器取得。

## 3. 各 RID 支持矩阵与证据

| RID | 随仓库原生库 | 预期后端 | 实际验证 | 限制 |
|---|---|---|---|---|
| win-x64 | `native/win-x64/libtsubasa_awslc.dll` | AWS-LC | run `51664077736` job windows-x64：51/51 passed，`EXPECT=awslc`，`REQUIRE_NATIVE=1` | 使用本地 MinGW GCC 16.2.0 + NASM 3.02 构建；CI 的 MSVC x64 产物大小不同，不宣称逐字节可复现 |
| linux-x64 | `native/linux-x64/libtsubasa_awslc.so` | AWS-LC | run `51664077736` job linux-x64：51/51 passed，`EXPECT=awslc`；另为六链路性能测试 Linux NativeAOT 运行时实际加载 | 仅 glibc 类发行版；静态/musl 未验证 |
| linux-arm64 | `native/linux-arm64/libtsubasa_awslc.so` | AWS-LC | run `51664077736` job linux-arm64（`ubuntu-24.04-arm`）：51/51 passed，`EXPECT=awslc` | 交叉编译；未运行公网性能测试或 NativeAOT ARM64 产品测试 |
| osx-arm64 | `native/osx-arm64/libtsubasa_awslc.dylib` | AWS-LC | run `51664077736` job macos-arm64：`uname -m` 为 arm64，51/51 passed，`EXPECT=awslc` | 未在 macOS 上测 CLI 公网吞吐/延迟 |
| win-arm64 | 无 | BCL AesGcm（自动回退） | run `51664077736` job windows-arm64（`windows-11-arm`，OsArchitecture=ARM 64-bit Processor）：51/51 passed，`EXPECT=bcl` 断言 `AesGcmAwsLc.Available==false` 且选中内置后端 | AWS-LC win-arm64 构建未成功：MSVC/NASM 生成 x64 汇编对象，链接 `LNK1112`；本 RID 未证明 AWS-LC 加速 |
| android-arm64 | `native/android-arm64/libtsubasa_awslc.so` | AWS-LC（若打包并成功加载），否则 BCL | 仅 NDK 交叉编译产物；未在设备/模拟器加载验证 | .NET Android 工程的库打包与 NativeLibrary 搜索未实测；不宣称加速 |
| android-x64 | `native/android-x64/libtsubasa_awslc.so` | AWS-LC（若打包并成功加载），否则 BCL | 仅 NDK 交叉编译产物；未在模拟器加载验证 | 同上 |
| ios-arm64 | 无 | BCL AesGcm | 未构建、未运行；无 iOS 工程目标 | 兼容回退为设计预期，非实测通过；系统 CommonCrypto/CryptoKit 未接入 |

运行时矩阵工作流：`.github/workflows/m0-aead-runtime.yml`（仅手动触发，单 job 超时 10–12 分钟）。2026-12-24 run `51664077736`（提交 `e45d355`）五个 job 全部 success；每个 job 实际输出 `Passed! - Failed: 0, Passed: 51, Total: 51`。该工作流只跑 Crypto 测试（约 2–3 秒），不跑长 benchmark。

> 结论边界：这是 **库级** AES-256-GCM 运行时验证。它证明加密库在对应 RID/CPU 正确加载或回退，不等价于 CLI/服务 NativeAOT、Android APK、iOS App 的端到端验证。

## 4. P/Invoke 边界

`src/TsubasaSharp.Crypto/AesGcmAwsLc.cs` 动态解析以下导出（cdecl）：`EVP_aead_aes_256_gcm`、`EVP_AEAD_key_length`、`EVP_AEAD_nonce_length`、`EVP_AEAD_CTX_new`、`EVP_AEAD_CTX_free`、`EVP_AEAD_CTX_seal_scatter`、`EVP_AEAD_CTX_open_gather`、`EVP_has_aes_hardware`、`OpenSSL_version`。

- 每个 `Aes256GcmKey` 拥有独立 `EVP_AEAD_CTX`；密钥由原生上下文持有。构造先验证 key/nonce/tag 长度。
- `Seal`、`SealBatch`、`Open` 支持易失的非托管内存；`AesGcmBatchItem` 携带零拷贝指针。批次接口不复制明文/密文。
- 认证失败映射到 `AuthenticationTagMismatchException`；不存在把未认证明文返回给调用者的路径。
- 原生上下文释放调用 `EVP_AEAD_CTX_free`；密钥销毁沿用库语义；调用方须保证固定缓冲区生命周期覆盖调用。
- 允许搜索顺序：显式路径、应用目录、`runtimes/<rid>/native`、向上 8 层父目录的 `native/<rid>/`。`Aes256GcmKey` 持有 BCL 密钥作为回退与 `Open` 兼容实现；原生不可用不影响解密。
- 旧 Intel IPsec MB 的 `AesGcmIpsacMb.cs`、`AesGcmBatchItem` 之外的专属接口、`IpsacMbNativeTests`、`native/win-x64/libIPSec_MB.dll`、对应许可证与 `scripts/native/build-ipsec-mb.ps1` 已删除；历史设计不再属于当前受支持路径。

## 5. 测试与基准证据

- `tests/TsubasaSharp.Crypto.Tests/AesGcmAwsLcTests.cs`：版本/自检、NIST 向量、AAD/篡改、随机差分（与 BCL）、单次/批量 Seal/Open、指针校验、环境禁用、期望后端断言。
- 本地 `TSUBASA_AEAD_EXPECT_BACKEND=awslc`：Crypto 51/51 passed（Windows x64）；完整解 Release 当前 51 Crypto + 其它测试由后续报告汇总。
- 原生矩阵原始日志归档：`docs/dev/evidence/awslc-runtime-51664077736/`；库构建记录：`docs/dev/evidence/awslc-native-51656560628/`（如果链接不存在，以工作流 run 页与 `native/PROVENANCE.md` 为准，后续补档）。
- 六条公网链路性能对比与是否有收益的结论见 [公网链路报告](../benchmarks/public-links-v19-zh.md)（最终三轮实测：goodput 3/6 中位不低于上游；G1/G4 未通过）；不以库级矩阵结果推断性能门槛通过。

## 6. 回退与复发预防

- 回退到 BCL：设置 `TSUBASA_AEAD_BACKEND=bcl`；或在无库/CPU 不支持 AES 硬件/自检失败时自动回退。`NativeAvailable`、`ActiveBackend`、`NativeBackendStatus` 可用于诊断。
- 不允许某平台缺库导致构建失败：Crypto 项目仅在 `native/<rid>/` 存在时复制该 RID 资产；无库 RID 只发布托管代码。
- 发布 iOS/Android 产品包前需补充移动工程引用 Crypto 的真实打包与设备测试；当前仅是底层库和资产预备。
- Windows ARM64 若要原生 AWS-LC，需要解决 ARM64 汇编/链接（clang-cl + llvm-ml/armasm 或交叉 LLVM-MinGW），提交前用 `EXPECT=awslc` 的 windows-11-arm job 验证；不得仅凭存在 DLL 宣告通过。

## 7. 复现

1. 原生库：Actions → `AWS-LC native AEAD builds` → Run workflow；产物名 `awslc-<rid>`；也可运行 `scripts/native/build-awslc.sh`（见同目录 README）。
2. 运行时矩阵：Actions → `AWS-LC AEAD runtime matrix` → Run workflow；或本机 `TSUBASA_AEAD_REQUIRE_NATIVE=1 TSUBASA_AEAD_EXPECT_BACKEND=awslc dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release`。
3. 强制回退：设置 `TSUBASA_AEAD_BACKEND=bcl`，预期 `NativeAvailable==false` 且 51 个 Crypto 测试通过。
