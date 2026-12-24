# M4 look interop 工具（LookTool，非生产）

`scripts/interop/m4-look/LookTool` 是 `TsubasaSharp.Look` 的独立命令行验证工具：本地回环 UDP mock 闭环、look-site 单次/短时采样、校准 JSON 校验、离线形状比较、离线构造回放。它只调用库的 **public API**，**不是产品运行时**，未接入 `Cli` / relay / server / doctor；不完成真实 QUIC/TLS 握手，不做抓包验收，不声明 G6/G7/G11 通过。规范见 [m4-look-slice-zh.md](../../../docs/dev/specs/m4-look-slice-zh.md)，实测证据见 [证据 README](../../../docs/dev/evidence/m4-look-first-flight/README.md)。

## 构建

在仓库根目录 `<repo>`（Windows）执行：

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
& '%USERPROFILE%/.dotnet/dotnet.exe' build scripts/interop/m4-look/LookTool/LookTool.csproj -c Release --nologo
```

产物：`scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll`（同时构建项目引用 `src/TsubasaSharp.Look/TsubasaSharp.Look.csproj`）。以下用：

```powershell
$dotnet = '%USERPROFILE%/.dotnet/dotnet.exe'
$tool = 'scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll'
& $dotnet $tool --help
```

## 命令

### `mock-e2e --out-dir <dir>`

启动一个回环 UDP mock 站点（`127.0.0.1:0`，临时端口），用真实 `UdpLookSiteProbe` 发默认客户端首飞（2×1250B，2500B）到该 socket；mock 在真实 UDP 回环上按 `LookServerFlightBuilder` 生成并回发 6 个 datagram（合成形状 `[40,1250,1250,1250,1250,1118]`，共 6158B；3x 账本预算 7500B、余额 1342B）。probe 采样/解析后，工具自检形状、ServerHello 1178B/group 0x11ec/key share 1120B/suite 0x1301，并写：

- `<dir>/mock-probe-calibration.json`：schemaVersion 1 校准（`source` 为 `udp-probe`，实际来自 loopback）；
- `<dir>/mock-byte-evidence.json`：客户端 2 个和服务器 6 个 datagram 的 hex、sha256、类别、时序、ACK/CRYPTO 元数据、ledger、比较结果；`kind = m4-look-local-udp-mock-evidence`，provenance 明确 loopback mock；
- `<dir>/mock-first-flight.hexdump.txt`：16 字节一行 hex + ASCII 的字节 dump。

端口、观测时间是每次运行生成的新值，重跑后数字以新文件为准。该命令的服务器字节是合成/本地生成的，**不是公开抓包**。

```powershell
& $dotnet $tool mock-e2e --out-dir docs/dev/evidence/m4-look-first-flight
```

### `probe --site <host[:port]> [--sni <host>] [--samples N] [--max-attempts N] [--read-wait-ms N] [--flight-gap-ms N] [--timeout-ms N] --out <file>`

向指定的 look-site 发真实 UDP QUIC 首飞并记录回复首飞形状，成功时把校准 JSON 写到 `--out`。**会向目标主机发送真实网络流量**，只对你有权限探测的主机运行。

| 选项 | 默认（本 CLI） | 说明 |
|---|---:|---|
| `--site` | 必填 | DNS 主机名，可带 `:port`（默认 443）；不接受 IP 字面量/IPv6/URL |
| `--sni` | 同 site host | 必须与 site host 相同（大小写不敏感）；不能是 IP |
| `--samples` | 1 | 需要收集的有效样本数（1..4）；库默认 4，本 CLI 默认收紧为 1 |
| `--max-attempts` | 1 | 最多尝试次数（必须 ≥ samples）；库默认 8，本 CLI 默认 1 |
| `--read-wait-ms` | 700 | 每次 Receive 的等待上限（>0）；这是每个后续读取的等待，不是整次探测总超时 |
| `--flight-gap-ms` | 100 | 相邻回复 datagram 间隔超过它即截断首飞（需为正值；库会校验） |
| `--timeout-ms` | 15000 | 整次 probe 调用的取消超时（CancellationTokenSource） |
| `--out` | 必填 | 输出校准 JSON 的路径；父目录不存在会自动创建 |

成功时打印 `probe: ok site=... samples=... source=udp-probe observedAt=...`、样本长度序列，并退出 0。若探测运行期失败（`LookProbeException`、`LookCalibrationException` 或超时），会向同一 `--out` 写错误 JSON（`schemaVersion: 1`、`kind: m4-look-probe-error`、`site`、`sni`、`observedAtUtc`、`timeoutMs` 和 `error{kind, code?, probeError?, message}`），stderr 输出原因，并退出 2；不会生成校准备份，也不会静默回退到短形状。参数解析/站点配置错误由顶层处理，通常退出 1 或 2。

采样逻辑：每个 attempt 新 socket、发送默认两个 1250B Initial、读至超时或 24 个 datagram、按 100ms 间隔截到首飞前缀；拒绝 Retry、server SCID < 8B、无完整 ServerHello、HRR、非 X25519MLKEM768 + 1120B share、不支持套件、crypto 长度与 ServerHello 不等。只在至少一个有效样本时返回（可能少于请求的 samples，如果 MaxAttempts 用完）；不校验站点后续握手，也不做服务端 3x 发送。

```powershell
& $dotnet $tool probe --site cloudflare.com --samples 1 --max-attempts 1 --read-wait-ms 700 --flight-gap-ms 100 --timeout-ms 15000 --out docs/dev/evidence/m4-look-first-flight/public-probe-cloudflare.com.json
```

### `validate --file <calibration.json>`

`LookShapeJson.Parse` + `LookShapeCatalog.FromCalibration(cal, 4)`。打印 `valid: source=... samples=... rejected=... explicitTestFallback=...`、每个拒绝原因、每个有效样本的 datagram/packet/字节数与长度序列。至少有一个有效样本时退出 0；格式错误或全样本无效时抛异常，stderr 输出 `format-error:` / `calibration-error:` 并退出 1。

### `compare --expected <a.json> --actual <b.json> [--client-bytes N]`

分别读取两个校准并取各自**第一个有效样本**做 `LookShapeComparer.Compare`；打印 `Describe` 单行（Q、firstMismatch、within3x）、三个匹配布尔、站点/我方字节及预算字段。`--client-bytes` 可选、非负；给出时 `ThreeTimesBudget = 3N`。退出码 0 仅当 `byteLengthsMatch && packetClassesMatch`，否则 1（`within3x` 只是打印的诊断字段，不决定退出码）。Q 只是诊断，不是预算。

```powershell
& $dotnet $tool compare --expected docs/dev/evidence/m4-look-first-flight/mock-probe-calibration.json --actual docs/dev/evidence/m4-look-first-flight/mock-probe-calibration.json --client-bytes 2500
```

### `replay --input <calibration.json> --out-dir <dir> [--sample-index 0] [--client-bytes 2500]`

离线验证工具：不发包。读取输入校准（`LoadJson`，最多 4 个有效样本），按 `--sample-index`（默认 0，越界报错）取期望 shape；用工具内**合成**材料构造服务器首飞：1178B `ToolTls.ServerHello`（suite 0x1301/group 0x11ec/1120B share/空 session id）、64B 合成 ReplyBody、固定 client DCID `11..88`、空 client SCID、server SCID `a1..a8`、固定 HP key `10..1f`、ACK PN=1、`PatternRandom(0x42)`；`AmplificationLedger.AccountReceived(--client-bytes)`（默认 2500）；`LookServerFlightBuilder.Build` 生成实际字节；`LookServerFlightInspector` 解析；`LookShapeComparer.Compare`。在 `<dir>/replay-<输入文件名净化>.json` 写 `kind = m4-look-shape-replay-evidence` 的 JSON（包含 `ledger`、`build`、`comparison`、`firstMismatch`、`serverHello`、`expectedShape`、`actualShape`、`notes`），打印 summary 和输出路径。只要处理成功就退出 0——即使账本截断使 `isComplete=false` 或比较不匹配；这通常是 3x 约束的正确结果。

典型结果（实测，`--client-bytes 2500`）：Cloudflare 的 6 包 6548B shape 完全复现（Q=0、Complete、剩 952B）；Google 的 7 包 7540B shape 在 7500B 预算下只发前 6 包 6290B（剩 1210B，`AmplificationBudgetExhausted`，`replySent=true`，Q=1）。回放生成的字节是本次本地新构造的，不是公开站点的原始抓包。

## 退出码汇总

| 退出码 | 含义 |
|---|---|
| 0 | 命令成功；replay 处理成功（包括账本截断）；compare 的字节长度和类别匹配 |
| 1 | 格式/校准无效、站点配置错误、I/O 或其它未处理错误；compare 不匹配 |
| 2 | 用法/参数错误（未知命令、缺必填项、非法整数）；probe 运行期失败或超时 |

## 已知边界

- 工具不是生产代码，不写产品 CLI 选项，不接 relay/doctor；没有 pcap 抓包/重放、没有 5-tuple 分类。
- 不完成 QUIC/TLS 握手；`probe` 只做首飞被动形状；`mock-e2e` 的 ServerHello/回复字节为合成；`replay` 也是合成材料；cover flight 的 ACK/Finished-like body 只是随机形状（仅 header protection），不是合法 Finished/ACK 帧。
- ClientHello 是自生成的 Chrome-like 模板（真实 hybrid keyshare），不是精确浏览器指纹，无 ECH GREASE；没有完整 QUIC 重传定时器/校正调度器。
- 公开探测只代表单次观测；不要将本工具输出称为 G6/G7/G11 验收或隐藏流量分析。
