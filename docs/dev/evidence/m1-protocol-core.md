# M1 协议核心交付与验证记录（v2 plain UDP 基线）

- 日期：2026-12-24（Europe/Paris）。本文记录切片交付前的工作状态；该切片随后以 `909ec68` 提交并推送。
- 范围：普通 v2 UDP 握手、capabilities=0 基线会话、DATA/FRAG/KEEPALIVE/none 帧、字段 TLV、每 `(phase, path)` 重放窗口、测试 CLI、KAT、双向 L1 本地互通。

> **后续更新（M2 第一片，2026-12-24）**：本文的“未实现/未验证 FEC、CLI NativeAOT”等限制是 `909ec68` 时点的记录。此后 M2 新增外层 FEC 解码器/帧/CLI `--fec` 与独立 CLI NativeAOT 冒烟（Windows/Linux x64，run `51485260649`，commit `456f2fc`）；测试总数增至 **93**（Crypto 38 + Protocol 55）；负向回归在 `456f2fc` 复跑仍 4/41 PASS（日志）。FEC 开启后的与上游互通、单丢包恢复、修复的回归及限制见 [M2 报告](../m2-report.md) 与 [FEC 证据](m2-fec-core.md)；仍未实现 PQ/streams/carry/hops/look、HARQ/NACK 运行时、重排、包长发现等。
- 规范依据：[v2-wire-zh.md §1–6](../specs/v2-wire-zh.md)；上游源码只作行为 oracle，未复制上游源码进入仓库。

## 交付文件

| 内容 | 位置 |
|---|---|
| Protocol 库（AOT/trim analyzer 开启，0 警告） | [TsubasaSharp.Protocol.csproj](../../../src/TsubasaSharp.Protocol/TsubasaSharp.Protocol.csproj)、[HandshakeInitiator.cs](../../../src/TsubasaSharp.Protocol/HandshakeInitiator.cs)、[HandshakeResponder.cs](../../../src/TsubasaSharp.Protocol/HandshakeResponder.cs)、[Session.cs](../../../src/TsubasaSharp.Protocol/Session.cs)、[TunnelFrameCodec.cs](../../../src/TsubasaSharp.Protocol/TunnelFrameCodec.cs)、[FragmentReassembler.cs](../../../src/TsubasaSharp.Protocol/FragmentReassembler.cs) |
| CLI | [TsubasaSharp.Cli.csproj](../../../src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj)、[Program.cs](../../../src/TsubasaSharp.Cli/Program.cs)、[ClientRuntime.cs](../../../src/TsubasaSharp.Cli/ClientRuntime.cs)、[ServerRuntime.cs](../../../src/TsubasaSharp.Cli/ServerRuntime.cs)、[TunnelDatagram.cs](../../../src/TsubasaSharp.Cli/TunnelDatagram.cs) |
| 单元测试（39 个通过） | [TsubasaSharp.Protocol.Tests.csproj](../../../tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj)、[KatTests.cs](../../../tests/TsubasaSharp.Protocol.Tests/KatTests.cs)、[HandshakeBehaviorTests.cs](../../../tests/TsubasaSharp.Protocol.Tests/HandshakeBehaviorTests.cs)、[SessionTests.cs](../../../tests/TsubasaSharp.Protocol.Tests/SessionTests.cs)、[FrameTests.cs](../../../tests/TsubasaSharp.Protocol.Tests/FrameTests.cs)、[FragmentAndFuzzTests.cs](../../../tests/TsubasaSharp.Protocol.Tests/FragmentAndFuzzTests.cs) |
| Go oracle KAT 向量 | [m1-handshake-kat.json](../../../tests/TsubasaSharp.Protocol.Tests/Vectors/m1-handshake-kat.json) |
| Go oracle 生成器（可重复） | [m1_kat_generator_test.go](../../../benchmarks/oracle-upstream/m1/m1_kat_generator_test.go) |
| 双向 L1 互通脚本 | [run-m1-interop.ps1](../../../scripts/interop/run-m1-interop.ps1)、[udp-echo.ps1](../../../scripts/interop/udp-echo.ps1) |
| 原始日志（已归档） | `m1-unit-tests.log`、`m1-unit-tests-release.log`、`m1-cli-build.log`、`m1-interop-run.log`、`m1-interop-*.log`（12 个对端日志） |
| 负向端到端回归脚本与代理（2026-12-24 补测） | [run-m1-negative.ps1](../../../scripts/interop/run-m1-negative.ps1)、[m1-fault-proxy.ps1](../../../scripts/interop/m1-fault-proxy.ps1)、[m1-fault-proxy.cs](../../../scripts/interop/m1-fault-proxy.cs) |
| 负向回归证据 | [m1-negative-evidence.md](m1-negative-evidence.md)、`m1-negative-run.log`、`m1-negative-*.log`（28 个进程日志） |

`TsubasaSharp.slnx` 由 lead 加入以下三项（本任务没有编辑该文件）：

```xml
<Project Path="src/TsubasaSharp.Protocol/TsubasaSharp.Protocol.csproj" />
<Project Path="src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj" />
<Project Path="tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj" />
```

## 公共 API 与 CLI

### Protocol API（`TsubasaSharp.Protocol`）

- 握手：`new HandshakeInitiator(psk, minVersion = 2, maxVersion = 2, capabilities = 0)`；`CreateInit()` 返回本尝试的 init 数据报；`Finish(response, nowSeconds?)` 返回 `HandshakeInitiatorResult`。`Succeeded` 为真时才能使用 `Session`；`IsRefusal` 为真表示收到认证过的 sid=0 拒绝，`PeerMinVersion/PeerMaxVersion` 给出对端范围。每次重试必须新建对象（新 ephC/nonce）。
- 响应方：`new HandshakeResponder(psk, minVersion = 2, maxVersion = 2, capabilities = 0)`；`Accept(init, nowSeconds?, plan?)` 返回 `HandshakeAcceptResult`。**只要 `Response != null` 就应发送它**（正常响应与认证拒绝都有）；只有 `Succeeded` 时 `Session != null`。`plan` 可固定服务端临时私钥、nonce、时间戳、长度、sid（用于 KAT），生产路径留空即可。
- 低级握手封包：`HandshakeCodec.BuildInit/BuildResponse/BuildRefusal/SealInitDatagram/SealResponseDatagram/TryParseInit/TryParseResponse`；`TryParse*` 对不可信报文不抛异常，用 `HandshakeError` 分类。发送端握手长度 128..280；接收端接受任意 `>=128` 字节（不把 280 当作拒绝阈值）。时间偏差窗口为含边界 ±120 秒；ephC 反重放保留 240 秒（`PruneSeen` 在超过 240 秒后清除）。
- 会话：`Session.CreateFromKeys(sessionId, initiator, version, localCapabilities, peerCapabilities, c2sKey, s2cKey)`；`Send(plaintext, path: 0)` 生成完整数据报，`Open(wire)` 返回 `SessionOpenResult`（`Ok` 时 `Plaintext` 非空；认证失败/重放/短包等返回状态码而不因不可信输入抛异常）。`InstallPhaseOneKeys(...)` 是 phase 1 的低级安装钩子；phase 0 仍可收。`NegotiatedCapabilities = local & peer`，`Has(mask)` 检查所有位。
- 数据报与重放：`DataCounter.Pack(phase, path, number)`/`Unpack`；`SessionPacketCodec.SealPacket(key, sid, rawCounter, plaintext)`；`ReplayWindow`（128×64 位，窗口 8128）。nonce 为 `00000000 || BE64(counter)`，AAD 为 sid+counter 的前 12 字节；AEAD 认证成功后才操作对应 `(phase, path)` 窗口。
- 帧/字段：`TunnelFrameCodec.BuildData/BuildFrag/BuildKeepalive/BuildKeepMoved/BuildNone/JoinFields`；`TrySplitPlaintext/TryParseFrame/ParsePlaintext`；`FieldCodec.EncodeField/EncodeFields/DecodeFields`；`FragmentReassembler(maxInFlight: 512, maxBufferedBytes: 8 MiB)` 的 `TryPush(frame, out message)`。未知帧类型返回 `IsKnownType=false`，但 `PlaintextSplit.FieldsBytes` 仍独立可解；未知字段 TLV 按长度跳过。

最小调用顺序：`HandshakeInitiator.CreateInit()` → 网络换包 → `Finish(response)` 取得 `Session`；数据面 `TunnelFrameCodec.BuildData(...)` → `Session.Send(...)` → `Session.Open(...)` → `TunnelFrameCodec.ParsePlaintext(...)`。响应方对称使用 `HandshakeResponder.Accept(...)`。

### CLI（`TsubasaSharp.Cli`）

```powershell
# 我方客户端：绑定本地 UDP，转发应用数据报到上游 Tsubasa 服务端
%USERPROFILE%/.dotnet/dotnet.exe artifacts/m1/cli/TsubasaSharp.Cli.dll client `
  --listen 127.0.0.1:15301 --server 127.0.0.1:15300 --password PW

# 我方服务端：解密后转发到上游 UDP，并把上游回包加密发回客户端
%USERPROFILE%/.dotnet/dotnet.exe artifacts/m1/cli/TsubasaSharp.Cli.dll server `
  --listen 127.0.0.1:15300 --upstream 127.0.0.1:15302 --password PW
```

- 可省略 `--password`，使用环境变量 `TSUBASA_PASSWORD`；`--help`/`client --help`/`server --help` 输出到 stdout 并以 0 退出；缺参/缺口令为使用错误（退出码 2，stderr）。
- 就绪/错误/握手重试信息都写 stderr（`ready listen=...`、`established ...`、`session ... established ...`）；Ctrl+C 安装取消处理器并取消收发循环。
- 基线固定声明 `capabilities=0`（不使用 PQ/streams/FEC/carry）。客户端对每个应用对端维护一个以新临时密钥开始的会话；握手失败/无响应时以 250 ms 起步、每次翻倍、封顶 5 s 重试，每次重试都新建 `HandshakeInitiator`。
- 数据报超过 1165 字节 DATA 载荷时分 FRAG；单包线上的目标预算 1200 字节（DATA 最大载荷 1165，FRAG 分片载荷 1159）。接收端按 FRAG 语义重组，默认最多 512 个部分消息/8 MiB，超限按最旧部分消息驱逐。
- 服务端按 sid 建一个字典会话，每个会话用独立 UDP socket 连接 `--upstream`；客户端按应用对端地址映射会话。

## 验证命令与结果

以下命令均在仓库根目录 `<repo>` 执行；最终复核日期 2026-12-24。

### 单元测试（Debug / Release）

```powershell
%USERPROFILE%/.dotnet/dotnet.exe test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj --nologo -v minimal
%USERPROFILE%/.dotnet/dotnet.exe test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj -c Release --nologo -v minimal
```

- Debug：退出码 0；`失败: 0，通过: 39，已跳过: 0，总计: 39`，耗时约 934 ms。原始输出：`m1-unit-tests.log`。
- Release：退出码 0；同样 `失败: 0，通过: 39，已跳过: 0，总计: 39`。原始输出：`m1-unit-tests-release.log`。
- 测试覆盖：会话密钥已有 Crypto KAT；Go oracle 的正常握手/拒绝握手/初始会话数据包逐字节 KAT；错误口令；最高共同版本与 caps 交集；±120/±121 秒时间戳；240 秒 ephC 反重放与认证失败不污染缓存；畸形字段/超长 caps/截断尾部/大于 280 接收；零临时公钥；篡改；每 phase/path 计数器与独立重放窗口、8127/8128 边界；DATA/FRAG/KEEPALIVE/none 与字段；FRAG 乱序/重叠/首字节优先/替换/容量驱逐；1200 次确定性随机输入模糊（解析器、握手 responder、`Session.Open`、重组器）不抛未处理异常。

### CLI 构建与冒烟

```powershell
%USERPROFILE%/.dotnet/dotnet.exe build src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj -c Release -o artifacts/m1/cli --nologo -v minimal
```

- 退出码 0；`0 个警告`、`0 个错误`。原始输出：`m1-cli-build.log`。
- `dotnet artifacts/m1/cli/TsubasaSharp.Cli.dll --help`、`client --help`、`server --help` 均退出 0；缺 `--password` 且未设置环境变量时退出 2。输出见 `m1-cli-help.txt`、`m1-cli-missing-password.log`。
- 设置 `TSUBASA_PASSWORD`、不传 `--password` 启动 `client` 后，stderr 输出 `deriving password key (Argon2id)...` 与 `ready listen=127.0.0.1:<port> server=127.0.0.1:9 capabilities=0x0`；见 `m1-cli-env-smoke.err.log`。

### KAT 向量生成（Go oracle）

生成器由上游 crypto/internal 包内部函数与导出握手类型共同校验，使用时复制到 `benchmarks/tmp/tsubasa-oracle/crypto/`（该目录与 `artifacts/` 均被 gitignore）；仓库只提交生成器和向量，不提交上游源码：

```powershell
Copy-Item benchmarks/oracle-upstream/m1/m1_kat_generator_test.go benchmarks/tmp/tsubasa-oracle/crypto/m1_kat_generator_test.go -Force
$env:M1_KAT_OUT = (Join-Path (Resolve-Path tests/TsubasaSharp.Protocol.Tests).Path 'Vectors/m1-handshake-kat.json')
Push-Location benchmarks/tmp/tsubasa-oracle
go test ./crypto -run TestGenerateM1KAT -count=1 -v
Pop-Location
```

当前向量参数：正常 init=180 字节、response=220 字节、sid=0x12345678、chosen version 2、initiator caps 0x19 / responder caps 0x58 / shared 0x18；拒绝场景 init=160 字节（offer 1..1）对 responder 2..3，response=160 字节。KAT 测试显式把向量中的时间戳传给握手状态机，不依赖当前系统时钟。

### L1 双向本地互通

```powershell
pwsh -NoProfile -File scripts/interop/run-m1-interop.ps1
```

完整脚本会构建 CLI Release、在 `artifacts/m1/upstream/` 构建缺失的上游 Go 二进制、为每个角色分配独立 loopback UDP 端口、启动 UDP echo fixture（`scripts/interop/udp-echo.ps1`），运行场景 A/B 后在 `finally` 强制清理子进程。最终运行退出码 0，总输出见 `m1-interop-run.log`。

- 场景 A（我方 client ↔ 上游 Go server → echo）：上游 server 参数 `-listen 127.0.0.1:<wire> -upstream 127.0.0.1:<echo> -window none -password <pw> -v`；我方 `client --listen 127.0.0.1:<client> --server 127.0.0.1:<wire> --password <pw>`。PASS：尺寸 `1, 64, 1100, 1300, 3000, 9000` 均 `attempts=1`。
- 场景 B（上游 Go client → 我方 server ↔ echo）：我方 `server --listen 127.0.0.1:<wire> --upstream 127.0.0.1:<echo> --password <pw>`；上游 client 参数含 `-window none -calibrate=false -pmtu=false -fec=false -reorder=false -keepalive 0 -paths 1 -obfs=false`。PASS：同样 6 个尺寸均 `attempts=1`。
- 我方日志各自显示 `established`/`session ... established`；上游 server/client 日志显示会话建立。每个进程的 stdout/stderr 另存为 `docs/dev/evidence/m1-interop-{a,b}-*.log`，工作副本在 `artifacts/m1/logs/`。
- 上游日志中的 PACKET MODE / no streams 警告是基线参数（关闭 streams、`-window none`）的预期提示，不代表互通失败；这不是上游默认配置下的性能或 streams 验证。

### 端到端负向回归（2026-12-24 补测）

```powershell
pwsh -NoProfile -File scripts/interop/run-m1-negative.ps1 *>&1 | Tee-Object -FilePath docs/dev/evidence/m1-negative-run.log
```

- 退出码 0；`M1_NEGATIVE_RESULT PASS scenarios=4 checks=41 elapsed_ms=19339`；`M1_NEGATIVE_CLEANUP_OK all tracked processes exited`。默认构建 CLI 后总耗时约 19.3 秒。
- A（我方 client -> 故障代理 -> 上游 Go server）：代理丢首个握手 init 和首个 response，client 日志记录 2 次重试后建立会话；把已消费的服务器 DATA 回放给 client，700 ms 内无第二次应用投递且会话仍可用。
- B（上游 Go client -> 故障代理 -> 我方 server）：同样丢首个 init 和首个 response，上游 client 用新 init 重试成功；对我方 server 回放一条真实的已消费回显请求 DATA，echo fixture 请求数和会话数不增加，后续回显仍成功。服务端因响应被丢而保留 1 个没有客户端密钥的孤儿会话（已知无空闲清理限制）。
- C/D：错误口令双向均无回显、无 `established`/`session ... established` 日志，进程存活并在有界窗口内只有握手重试/无会话。
- 断言与详细边界见 [m1-negative-evidence.md](m1-negative-evidence.md)；原始输出 `m1-negative-run.log` 及同目录 `m1-negative-*.log`。

## 已知限制与未验证项

- 这是 **M1 baseline v2 UDP**：`capabilities=0`。未实现/未验证 PQ（ML-KEM-768 两阶段升级）、streams、carry/hops、外层 FEC/NACK/reports/sizes/路径探测；`ProbeRequest/Probe/FecData/FecRepair/Nack/Kem/Stream` 等帧目前不解析，按未知帧类型忽略（字段仍可由 `PlaintextSplit` 访问）。
- CLI 只使用 path 0；库支持 path 0..15 的独立计数器/重放窗口，但 CLI 未做多路径、源地址漫游或迁移后的回包地址更新；服务端固定回复到握手时的源地址。
- 服务端会为每次认证成功的握手创建会话，不做空闲会话过期/清理（只按 sid 字典保存），也没有握手限速或全局 ephC 缓存容量上限；认证失败的 init 不会创建会话或响应。
- FRAG 重组是有界的单会话逻辑，但没有分片重传/选择确认，也不跨 UDP 丢包恢复；会话 DATA 的丢包、重排、拥塞、丢包下吞吐未通过端到端脚本验证（互通脚本只做 localhost echo；负向脚本只丢握手 init/response）。
- 握手重试只在客户端建立会话前进行；会话建立后若网络失败，当前对端任务结束，之后有新的应用数据报时才按新对端/新会话重建。没有会话级 rekey/关闭帧或持久化的反重放缓存。
- 互通脚本只覆盖 IPv4 loopback 与尺寸 `1,64,1100,1300,3000,9000`；未在脚本中覆盖上游默认 `-window auto`、streams、FEC/重排开启场景。2026-12-24 补测后，双向错误口令与重复 DATA 回放（我方客户端拒绝、我方服务端拒绝）已有端到端脚本覆盖；丢包仅验证握手 init/response 丢失后的新握手重试，不验证会话 DATA 的可靠恢复，见 [m1-negative-evidence.md](m1-negative-evidence.md)。
- Ctrl+C 处理器与取消令牌已实现；互通脚本用 `Stop-Process` 终止子进程，因此 Ctrl+C 的退出码与优雅关停未单独做端到端验证。CLI 无单元/集成测试项目，构造/帮助/环境变量只做了上述冒烟。
- 模糊测试是每次 1200 轮确定性随机输入的单元测试，不是长时间覆盖率引导的原生 fuzzer；没有专门测内存峰值/线程竞争压测。
- 未做 NativeAOT 发布验证；Protocol 项目启用了 AOT/trim analyzer 且 Debug/Release 构建均无警告。
- 未修改或提交 `TsubasaSharp.slnx`、`TsubasaSharp.Crypto`、工作流、`docs/PLAN.md` 或其他 agent 文件；工作树中其他变更属于其他任务。没有 git commit/push。
