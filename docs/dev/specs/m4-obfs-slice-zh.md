# M4 首切片：上游兼容 obfs 库（TsubasaSharp.Obfs）规范与证据

本切片交付 `TsubasaSharp.Obfs` 外层混淆库、测试与上游 KAT。上游参考固定为 commit `808c8d6b231d4e1fc29f75843717d72ce63227ff`（`C:/CaChe/tsubasa-ref`，只读）。KAT 由 gitignored 的临时副本 `benchmarks/tmp/tsubasa-oracle-m4` 生成，用后已删除；仓库中未提交任何上游源码。

**范围**：只涉及 `src/TsubasaSharp.Obfs/**`、`tests/TsubasaSharp.Obfs.Tests/**`、本文件、`benchmarks/oracle-upstream/m4/obfs_kat_generator_test.go` 及生成的 `tests/TsubasaSharp.Obfs.Tests/Vectors/obfs-upstream-kat.json`。未编辑 CLI、`TsubasaSharp.slnx`、`Directory.*.props`、`docs/PLAN.md`、`README.md`、reports 或 `PROJECT-CARDS.md`；未 commit/push。CLI 的 `--obfs` 接线由 lead 另做，本切片**不**声称 G6/G11 或端到端 CLI 互操作已完成。

## 1. 上游依据（已读代码，不依赖二手摘要）

- `PROTOCOL.md:548-567`（§7 Obfuscation，【规范】）给出布局、密钥派生、计数器块、随机 nonce、两种 prefix 以及“不认证、AEAD 才认证”的定性。仓库内 [v2-wire-zh.md](v2-wire-zh.md) §9.1 的摘要与以下代码一致。
- `internal/obfs/obfs.go:58-60`：`prefixLen = 5`，`nonceLen = 12`，`overhead = prefixLen + nonceLen`（= 17）。
- `internal/obfs/obfs.go:94-95`：`key := sha256.Sum256(append([]byte("tsubasa-obfs-v1\x00"), psk...))`。域分隔串为字面量 16 字节（`tsubasa-obfs-v1` + 一个 NUL），后接任意长度（含 0 字节）的 PSK，无长度/格式校验。
- `internal/obfs/obfs.go:131-146`（`wrap`）：`nonce := out[5:17]`、`body := out[17:]`；TLS 模式写 `out[0..2] = 0x17, 0x03, 0x03`，`rlen := nonceLen + len(pkt)`，`out[3], out[4] = byte(rlen>>8), byte(rlen)`；否则 `mustRand(out[:17])`（5 字节随机 prefix + 12 字节随机 nonce 一次抽取）；最后 `o.xor(nonce, body, pkt)`。
- `internal/obfs/obfs.go:194-201`（`UnwrapTo`）：**只**检查 `len(pkt) < overhead`，返回错误字符串 `"obfs: datagram shorter than header"`；否则固定去掉 17 字节并用 `pkt[5:17]` 的 nonce 解密 `pkt[17:]`。prefix 完全不看，不校验 TLS 长度，无上限检查。
- `internal/obfs/obfs.go:209-216`（`PeekSID`）：不足 `overhead+4` 返回 ok=false；否则解密前 4 字节并按大端 u32 返回，用于多密钥服务器选钥匙。
- `internal/vaes/vaes.go:156-166` 与 `:21`：`most = 126*16 = 2016` 字节。超过 `most` 或 CPU 无 VAES 时把 12 字节 nonce 拷进 16 字节零 IV（即 `nonce || 00000000`），调用 Go 标准库 `cipher.NewCTR(c.block, iv[:])`（整 16 字节大端计数器递增）。≤2016 字节走 VAES 汇编（计数在最后一个字节，范围内不进位），语义与标准 CTR 一致。
- 丢弃行为：`relay/look.go:80-96`（`shapedWire.Read` 中 `inner, derr := w.s.Unwrap(buf[:n]); if derr != nil { continue }`）与 `relay/relay.go:808-812,857`（服务器 `unwrap` 把 `err != nil` 变为 `ok=false`）表明：`Unwrap` 报错的短数据报被静默跳过（丢弃），不会使接收循环崩溃。
- 模式映射：`relay/obfswire.go:86-92` 中 `ObfsPrefix == "tls"` → `obfs.ModeTLS`，其余（默认 `""` 或 `"none"`）→ `obfs.ModePlain`。对应本库：`Random` ↔ `ModePlain`，`TlsRecord` ↔ `ModeTLS`。
- 本库的本地边界：上游 `Wrap` 不做长度校验，TLS 的 `rlen` 超过 u16 时只写低 16 位；本库默认 `MaxDatagramSize=65535`，拒绝 `payload > MaxDatagramSize - 17`（默认 65518）以保证 u16 长度字段不溢出。这只影响超长缓冲区，合法 UDP 负载（≤65507/65527）不受影响，边界内与上游字节级一致。

## 2. 线格式与密码学

```
偏移 0..4    prefix[5]   ; 装饰；接收方忽略其内容（不校验 TLS 长度）
偏移 5..16   nonce[12]   ; 每个数据报新鲜随机
偏移 17..    body = 原 UDP payload XOR AES-256-CTR 密钥流（nonce 决定）
```

- **密钥**：`key = SHA-256(ASCII("tsubasa-obfs-v1") || 0x00 || psk)`，32 字节。PSK 长度任意，空 PSK 也接受（与上游一致）。该密钥与数据面 HKDF 密钥分开。
- **AES-256-CTR**：16 字节计数器块 `i = nonce[12] || u32be(i)`，从 `i=0` 起；整 16 字节块按大端递增（对最大 65518 字节负载只在低 32 位递增、最多 4095 块）。密钥流截断到负载长度，body 长度 = 原 payload 长度。
- **固定开销**：每条 +17 字节；无 padding。空 payload 合法，封装后为 17 字节数据报。
- **Nonce**：每次 `Wrap` 用 OS CSPRNG 取 12 字节（`RandomNumberGenerator.Fill`）；Random 风格一次抽 17 字节（prefix+nonce），TLS 风格抽 12 字节 nonce。无状态，不重用计数器；96 位 nonce 的碰撞视界约 2⁴⁸ 包（上游 `obfs.go:59` 注释）。
- **Prefix 风格**（`ObfsPrefixStyle`）：

| 风格 | 线上 5 字节 | 上游 | CLI 值（lead 接线时） |
|---|---|---|---|
| `Random` | 5 个随机字节（与 12 字节 nonce 一起随机） | `ModePlain` | `""` / `"none"` |
| `TlsRecord` | `17 03 03 || u16be(12 + payloadLen)` | `ModeTLS` | `"tls"` |

  `TlsRecord` 的长度计 nonce+body，等于“封装后总长 − 5”。例：payload 200 字节 → `17 03 03 00 D4`；最大 payload 65518 → 总长 65535、prefix `17 03 03 FF FA`。接收端完全不看 prefix/length：即使 TLS 长度字段被人为改错、或 Random 风格下 prefix 恰好是 `17 03 03 ...`，照样解密（有测试）。发送端可随时切换风格（上游 `SetMode` / 本库 `PrefixStyle` setter），接收端无需知道。
- **安全边界**：obfs 只隐藏 sid/counter 并使外观均匀；**不认证**，也不提供真正的机密性（密钥仅由 PSK 派生，持有 PSK 者可解密）。AES-CTR 可延展：篡改一个密文位会使对应明文位翻转且不报错；认证由内层会话 AEAD（AES-256-GCM）负责。本层无重放保护、无 padding；TLS 外观不是 TLS 握手。
- **密钥派生向量**（hex，测试与 KAT 均含）：
  - psk = ASCII `a sufficiently long pre-shared key for obfs` → `e85d18618369787ea9857fa380be0892080b551cd35f6d9c99715275842ad63a`
  - psk = 空 → `7ad2da9d886020dce6e90c65fb9a06c35798c9c60ffa3d3c02ec3f4ca1596940`
  - psk = 字节 `00..1f` → `2cf090f39087d6cab9861e96112f534c53fee5c7c461b3c37a40662bdad27316`

## 3. API（`namespace TsubasaSharp.Obfs`，net11.0，`TsubasaSharp.Obfs.csproj`）

```csharp
public enum ObfsPrefixStyle { Random = 0, TlsRecord = 1 }

public sealed class ObfsCodec : IDisposable
{
    public const int PrefixLength = 5;
    public const int NonceLength = 12;
    public const int Overhead = 17;
    public const int DefaultMaxDatagramSize = 65535;

    public ObfsCodec(ReadOnlySpan<byte> psk,
                     ObfsPrefixStyle prefixStyle = ObfsPrefixStyle.Random,
                     int maxDatagramSize = DefaultMaxDatagramSize);

    public int MaxDatagramSize { get; }          // 17..65535
    public int MaxPayloadSize { get; }           // MaxDatagramSize - 17
    public ObfsPrefixStyle PrefixStyle { get; set; }  // 运行时可切换，线程安全

    public byte[] Wrap(ReadOnlySpan<byte> datagram);
    public bool TryUnwrap(ReadOnlySpan<byte> datagram, out byte[] payload);
    public bool TryUnwrap(ReadOnlySpan<byte> datagram, Span<byte> destination, out int bytesWritten);
    public byte[] Unwrap(ReadOnlySpan<byte> datagram);
    public bool TryPeekSessionId(ReadOnlySpan<byte> datagram, out uint sessionId);
    public void Dispose();
}
```

- 构造函数：`prefixStyle` 未定义或 `maxDatagramSize` 不在 17..65535 → `ArgumentOutOfRangeException`；PSK 不限长度，空 PSK 合法。
- `Wrap`：每次 OS 随机 nonce，按当前 `PrefixStyle` 写 prefix；`datagram.Length > MaxPayloadSize` → `ArgumentException`；输出 `17 + payload.Length` 字节。
- `TryUnwrap(out byte[])`：仅当长度在 17..`MaxDatagramSize` 返回 true；长度不合法返回 false 且 `payload = []`（不抛异常）。不校验 prefix/TLS 长度；空负载返回 true + 空数组。
- `TryUnwrap(Span<byte> dest, out int bytesWritten)`：数据报长度非法或 `destination` 太小 → false、`bytesWritten = 0`、不写 `destination`；成功写入 `datagram.Length - 17` 字节。
- `Unwrap`：长度 <17 抛 `FormatException("obfs: datagram shorter than header")`（与上游错误文案一致），长度 >`MaxDatagramSize` 也抛 `FormatException`；其余同 `TryUnwrap`。
- `TryPeekSessionId`：数据报长度在 21..`MaxDatagramSize` 时解密前 4 字节并按大端 u32 返回；否则 false（对齐上游 `PeekSID`）。
- `Dispose`：幂等；之后调用 Wrap/TryUnwrap/Unwrap/TryPeekSessionId 抛 `ObjectDisposedException`。
- **并发**：方法可并发调用（AES 调用在锁内，临时缓冲用 `ArrayPool<byte>` 租用并在归还前清零，`PrefixStyle` 用 volatile 读写）。
- **实现依赖**：仅 BCL（`System.Security.Cryptography.Aes` 的 ECB 接口构造 CTR 密钥流、`SHA256`、`RandomNumberGenerator`、`ArrayPool`）；无 BouncyCastle、无 `ProjectReference`。项目开启 `IsAotCompatible` / `IsTrimmable` 及 AOT/trim 分析器，Release 构建 0 警告。
- **测试钩子**（`internal`，经 csproj `InternalsVisibleTo TsubasaSharp.Obfs.Tests`）：`DeriveKey(ReadOnlySpan<byte>)` 返回推导密钥；`WrapDeterministic(datagram, style, prefix5, nonce12)` 用固定 prefix/nonce 产生与 `Wrap` 相同格式的字节（TLS 风格忽略传入 prefix、按长度计算头）。仅用于 KAT/测试，不鼓励生产调用者注入 nonce。
- **CLI 接线提示（未在本切片实施）**：`-obfs-prefix none|tls` 分别映射 `Random`/`TlsRecord`（与上游 `obfsMode` 一致）；尺寸预算保留 `ObfsCodec.Overhead`（17）字节；收到 `TryUnwrap == false` 按上游行为丢弃该数据报；`Wrap` 超限时按 CLI 自身的最大包长约束处理。

## 4. 测试与 KAT 证据

新增文件：

- `src/TsubasaSharp.Obfs/TsubasaSharp.Obfs.csproj`、`ObfsPrefixStyle.cs`、`ObfsCodec.cs`
- `tests/TsubasaSharp.Obfs.Tests/TsubasaSharp.Obfs.Tests.csproj`、`ObfsCodecTests.cs`、`ObfsUpstreamKatTests.cs`
- `tests/TsubasaSharp.Obfs.Tests/Vectors/obfs-upstream-kat.json`（csproj 以 `Content` + `CopyToOutputDirectory=PreserveNewest` 复制到输出）
- `benchmarks/oracle-upstream/m4/obfs_kat_generator_test.go`

**单元测试**（`ObfsCodecTests`，15 个 `[Fact]` + 6 行 `[Theory]`）：

- 域分隔密钥派生对照独立 SHA-256 计算与硬编码向量（4 组 PSK）；
- 尺寸 0/1/16/128/1200/65500 × 两种风格往返、长度 = n+17、每次 Wrap 的 prefix/nonce 与 body 都新鲜；
- TLS 头精确字节（payload 200 → `17 03 03 00 D4`）与长度字段；最大 payload 65518 → 总长 65535、头 `17 03 03 FF FA`；超 1 字节 `Wrap` 抛 `ArgumentException`；
- 运行时切换 `PrefixStyle`、接收端风格不一致仍可解；Random 风格原样写出给定 prefix（包括形似 TLS 的字节）；
- 长度 0..16 的截断输入：`TryUnwrap` 返回 false 不抛、`Unwrap` 抛 `FormatException`；17 字节空负载合法；≥17 字节截断 body 按 CTR 流式解出对应明文前缀（上游同样行为）；
- 超过 65535 拒绝；自定义上限 64 的边界与超限；过小 `destination` 返回 false 且不写目标；
- 错误密钥/篡改密文/篡改 nonce 返回“错误明文”而非错误（AES-CTR 无认证）；翻转密文一位精确翻转对应明文位；改 prefix 不影响解密；
- `TryPeekSessionId` 与内层前 4 字节大端值一致、短/超限输入 false；
- 独立 AES-CTR 已知答案：测试自行用 SHA-256 + AES-ECB 构造计数器块（`nonce||u32be(i)`）计算期望字节并与 `WrapDeterministic` 对比；
- 512 次并发 Wrap/TryUnwrap（1200 字节）无异常且 nonce 全不重复；
- 构造参数校验、`Dispose` 幂等及之后抛 `ObjectDisposedException`、空 PSK/空负载；
- TLS 长度字段被改错或 prefix 改成任意字节仍能解（接收端不看 prefix）。

**上游 oracle KAT**（`ObfsUpstreamKatTests`，3 个 `[Fact]`；向量 `schema: 1`，`upstreamCommit: 808c8d6b231d4e1fc29f75843717d72ce63227ff`）：

- 生成器：`benchmarks/oracle-upstream/m4/obfs_kat_generator_test.go`。步骤：用 `git -C C:/CaChe/tsubasa-ref archive 808c8d6b...` 导出到 gitignored 的 `benchmarks/tmp/tsubasa-oracle-m4`（只读参考未被改动），把生成器复制到临时副本的 `internal/obfs/`。因本机 Go 为 1.27.1 而上游 go.mod 声明 1.27.3，**只在临时副本**把 go 指令改为 1.27.1 并设 `GOTOOLCHAIN=local`。生成后临时副本已删除。
- 运行：`M4_OBFS_KAT_OUT=<repo>/tests/TsubasaSharp.Obfs.Tests/Vectors/obfs-upstream-kat.json go test ./internal/obfs -run TestGenerateM4ObfsKAT -count=1 -v` → PASS；输出 `keyDerivation=4 fixedVectors=28 liveWrap=12`，JSON 195,078 字节。
- 向量构成：fixed 尺寸 `{0,1,12,16,17,64,100,128,1200,1452,2016,2017,4096,4097}` × `{random, tlsRecord}`，固定 nonce/prefix；live 尺寸 `{0,1,100,1200,2017,4096}` × 两风格，直接来自上游导出的 `Wrap`。尺寸覆盖 VAES `most=2016` 两侧、2017 以及 4097（257 块，含块号 256 的进位）。
- 固定向量用上游 `New`（密钥派生）与 `Obfuscator.xor`（AES-256-CTR）生成，prefix/TLS 头/拼接按上游 `wrap` 的逻辑、只是用给定 nonce/prefix 代替随机抽取（上游没有注入 nonce 的导出接口）；live 向量直接调用上游 `Wrap`。C# 测试对每个固定向量：`WrapDeterministic` 字节等于上游 `wrappedHex`、`TryUnwrap(上游数据报)` 还原原文、异风格接收端也能解；对每个 live 向量：`TryUnwrap` 还原原文，并从记录的 prefix/nonce 重现上游 `Wrap` 的完整字节。
- 交叉验证：同一生成器加 `-tags purego`（上游用 Go 标准库 CTR 而非 VAES 汇编）再跑一次，**28 个 fixed 向量与 4 组 keyDerivation 与默认构建逐字节相同**（脚本比较为 True）；liveWrap 因上游每次 `Wrap` 重新随机取 prefix/nonce 而不同，属预期。

**最终命令与结果**（Windows，PowerShell 7；`DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1`，dotnet 11.0.101，`Directory.Build.props` 已设 `TreatWarningsAsErrors=true`）：

```
dotnet build src/TsubasaSharp.Obfs/TsubasaSharp.Obfs.csproj -c Release
→ 成功；0 个警告，0 个错误

dotnet test tests/TsubasaSharp.Obfs.Tests/TsubasaSharp.Obfs.Tests.csproj -c Release
→ 已通过! - 失败: 0，通过: 24，已跳过: 0，总计: 24，持续时间: 58 ms - TsubasaSharp.Obfs.Tests.dll (net11.0)
```

**切片外集成证据（由 lead 报告，非本切片运行）**：lead 完成 CLI `--obfs`/`--obfs-prefix` 接线后报告：upstream interop PASS 34/34（四条 cross-prefix 正向方向 × 6 种尺寸 + 两套 plain-vs-obfs 负场景）；obfuscated SOCKS5 relay proxy harness PASS 12/12（TLS prefix）。这些验证不在本切片的改动范围内，也不由本切片自运行；本切片自身证据仍为上文库单测与 KAT。

## 5. 限制与未做

- 本切片本身不改 CLI、slnx、props；CLI `--obfs`/`-obfs-prefix` 接线由 lead 另行完成（其报告的集成结果见 §4 末尾，不是本切片运行）。
- 只实现 obfs（上游 §7 / `-obfs`）；**不含** QUIC look（`-look quic`）或 fake-TCP/TLS 流外观。
- 不认证、不加密内容语义上不提供机密性、不填充（固定 +17 字节）、不改包长分布、无重放保护；认证依赖内层会话 AEAD。
- 本地最大数据报 65535 是可配置上限（17..65535），比上游的“不检查上限/超大时截断 TLS 长度”更严格；在合法 UDP 负载范围内与上游逐字节一致。
- 上游 oracle 固定为该 commit 的 Go 实现；临时副本用 Go 1.27.1 并下调 go 指令（未修改只读参考）。本切片自身只运行库单测与字节级 KAT；真实的 C# 客户端↔上游 `-obfs` 服务端收发由 lead 在 CLI 接线后另行验证并报告（见 §4 末尾）。
- 未对 G6/G11 或任何里程碑完成状态作声明。
