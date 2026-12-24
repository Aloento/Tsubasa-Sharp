# tsubasa v2 线协议中文规范草案

> 状态：M0 规范补充草案，供实现与测试对齐；不是已完成互操作验证的声明。
> 上游依据：只读快照 `C:/CaChe/tsubasa-ref`，HEAD `808c8d6b231d4e1fc29f75843717d72ce63227ff`（2026-12-24 核对）。
> 引用约定：`PROTOCOL.md` 的路径与行号相对上游根目录；`crypto/...`、`internal/...` 等也是上游路径。行号可能随上游更新移动，引用同时给出章节或函数名。

## 0. 范围、规范地位与证据等级

本文整理 tsubasa **协议版本 2** 的 UDP 会话线协议：口令到 PSK、握手、数据包、隧道帧/字段、外层 FEC 与报告、可选 PQ 升级、混淆与 QUIC look、端口/多路径及封包尺寸。`PROTOCOL.md` 开头名称为 *The tsubasa wire protocol, version 2*（L1）。

证据等级在文中用以下标签区分，不能把“参考实现如此”写成“规范要求”，也不能把“我方已实现”写成“已互操作”：

| 标签 | 含义 |
|---|---|
| **【规范】** | 上游 `PROTOCOL.md` 明文规定。 |
| **【实现】** | 上游 Go 参考实现的确定性行为，用于对齐参考端点；未必是协议承诺。 |
| **【待验证/未决】** | 规范未写明或我方尚未证实，C# 实现不能悄悄选一个值当作既定事实。 |
| **【我方现状】** | 本仓库当前已有代码/测试或缺口；本子任务只写文档，未运行测试、未改产品代码。 |

`PROTOCOL.md` §1（L23–42）按层说明：最外层是承载（carrier）与可选的流量外观；其内是 v2 自己定义、使用 AES-256-GCM 与计数器的会话；会话数据报里是隧道帧及附带字段。上层应用形态（包括 streams）**不是本文线格式的一部分**。特别地，`PROTOCOL.md` L126 明说：“This document does not specify the stream layer yet.” 因此流层的 `pn`、`TALLY`、流帧等不能与下文的隧道计数器、隧道报告混为一谈；见 [streams-zh.md](streams-zh.md)。

## 1. 原语、字节序与通用约定

- **【规范】** 整数按网络字节序大端；握手/字段中明确写作 `u16/u32/u64` 的整数固定宽度。唯一醒目的例外是 capability 位集合：字节 `k` 持有 bit `8k..8k+7`，所以前 8 字节等同一个**小端** `u64`（§3.3 L115；§3.5 L159）。`||` 表示字节串拼接。
- **【规范】** HKDF 为 HKDF-SHA256（RFC 5869）：`Extract(salt, ikm)`、`Expand(prk, info, 32)`，方向密钥长度 32 字节（§2 L56–58）。AEAD 为 AES-256-GCM，nonce 12 字节、tag 16 字节（同处；实现常量见 `crypto/crypto.go:57-83`）。
- **【规范】** 文档中 `Expand(psk, info)` 表示以同一 `psk` 为 PRK 的方向密钥展开；`Extract` 的 salt/ikm 参数在文中显式列出。不要把“口令派生”“握手密钥”“会话数据密钥”“PQ 二阶密钥”混作同一把钥匙。
- **【规范】** 线协议版本号目前是 `2`。`versions` 字段是范围/选择值，不是 capabilities 位；未知握手字段与未知 capability **位**可跳过，但未知隧道帧类型与未知流层帧类型的处理不同，分别见 §5 和流层草案。

## 2. 版本与能力协商

### 2.1 versions 字段

【规范】握手字段 type=1 的值为：initiator 发 `min u8 | max u8`（它所说的最低、最高版本，各一字节）；普通 response 发选中的单版本 `u8`；无共同版本的 refusal response 再发 `min u8 | max u8`（§3.3 L112–118；§3.4 L131–137）。响应方选择双方都说的**最高**版本。

当前实现声明版本 2：`crypto/crypto.go` 的 `Version` 常量及注释（L85–95）；我方 `src/TsubasaSharp.Crypto/ProtocolV2.cs:5-7` 为 `Version=2, MinVersion=2`。

### 2.2 capabilities 字段与位义

【规范】字段 type=2，字节 `k` 表示 bit `8k..8k+7`，前八字节是 little-endian `u64`，第九字节以后保留（§3.3 L115）。**只有双方都声明的 capability 才在该会话中生效**（L117–118），也就是 `shared = initiator_bits & responder_bits`。对未协商位的语义必须忽略。

| bit | 名称 | v2 含义 | 依赖/备注 |
|---:|---|---|---|
| 0 | post-quantum exchange | 普通握手后、业务数据前必须先执行 §6 的 ML-KEM-768 交换；若采用 §8 QUIC look，则混合握手内联完成它，不另发 KEM 帧。 | 普通会话：双方都声明；QUIC look：会话视为含此位。 |
| 1, 2 | 已废弃 | 给 v1 早期 streams 用；不得再发，也不得复用。 | 非通用扩展位。 |
| 3 | streams | 会话承载可靠的 stream 层数据包；服务端只在确实接收 streams 时声明。 | 流层规范未在 `PROTOCOL.md` 给出（L126）。 |
| 4 | datagrams on streams | 一个 stream 可把数据报送往服务端保持的 UDP 地址/端口。 | 必须同时有 bit 3。 |
| 5 | carried sessions | 携带他人会话：转发外层 STREAM payload 时原样、不用流层修复或重排；token 是通道名。 | 只在双方都声明时用于 carry。 |
| 6 | hops | 本端是 relay 且后面有 hop，能应要求报告后续各 hop 质量。 | 只有 responder 可声明；initiator 只向声明此位的 responder 询问（§5.7）。 |

来源：§3.3 能力表 L120–129；废弃 frame 列表 L249–251。外层 STREAM 帧见 §5.1；其与 bit3/bit5 的关系见 L247、L128。

【我方现状】`ProtocolV2.cs:9-17` 定义 `CapPq/CapStream/CapDatagram/CapCarry/CapHops`；`BaselineCapabilities` 暂取 `Pq|Stream|Datagram`，没有把 Carry/Hops 放进基线。协商、拒绝未知位与实际链路行为尚未有产品代码。

## 3. 口令到 PSK

【规范】口令不以明文上线。双方预先共享口令，本地派生同一把 32 字节 PSK（§2 L44–58）：

```
psk = Argon2id(password, salt = ASCII("tsubasa-psk-v1") || 00 00,
               time = 3, memory = 64 MiB (64<<10 KiB),
               parallelism = 4, output length = 32)
```

- salt 固定为 16 字节：`74 73 75 62 61 73 61 2d 70 73 6b 2d 76 31 00 00`（`tsubasa-psk-v1\0\0`）；参数是 RFC 9106 第二组推荐参数（§2 L46–51）。
- 一个 server 可持有多份口令；派生对所有后续内容按口令隔离：会话密钥、chain、后续升级都由该口令派生（§2 L52–54 的 per-password 语义）。认证失败必须不回包。
- 【实现】Go `DerivePSK` 使用 `argon2.IDKey([]byte(password), []byte("tsubasa-psk-v1\x00\x00"), 3, 64<<10, 4, 32)`（`crypto/crypto.go:197-243`）；握手/数据/混淆的派生再各自用 HKDF。
- 【我方现状】`src/TsubasaSharp.Crypto/PasswordKeyDerivation.cs` 和 `tests/TsubasaSharp.Crypto.Tests/Argon2KatTests.cs` 已覆盖 Argon2id 参数/向量（本轮未重跑）。Argon2id 的 `memory=64 MiB` 是每个口令派生成本，缓存派生结果而非每次握手重算。

## 4. 普通握手（§3，UDP 上两个数据报）

本节是未使用 QUIC look 的普通路径。两个握手包都直接作为 UDP payload（若启用 §7 混淆，则外层还要套 obfs）；初版/AEAD 布局如下。

### 4.1 Handshake-init：发起方 → 响应方

```
偏移  长度   字段
0     4      0x00000000                    ; 会话被建立前的握手标志；数据包的 sid 永不为 0
4     32     ephC                          ; 新鲜的 X25519 公钥
36    12     nonce                         ; 随机 GCM nonce
48    ...    sealed                        ; AEAD 密文 || 16 字节 tag，直到 UDP 长度末尾
```

- 【规范】`sealed = AEAD(key = Expand(psk, "tsubasa-handshake-v1|" || ephC), nonce, plaintext, AD = ephC)`；明文 `timestamp u64 | fields | zero padding`，至少 64 字节；`timestamp` 为 Unix 秒（§3.1 L69–84）。
- 【规范】接收方拒绝与本地时钟相差**超过 120 秒**的 timestamp，拒绝在最近 240 秒内已经接受过的同一 `ephC`，从而阻止重放旧 init；只有认证成功的 init 才有响应，否则静默丢弃（§3.1 L82–84；§3.2 L99–100）。
- 【实现】`crypto/crypto.go:613-685,821-892` 构造该布局，GCM 头/AAD 与标签布局一致。接收器读取到数据报末尾作为 `sealed` 长度。

### 4.2 Handshake-response：响应方 → 发起方

```
偏移  长度   字段
0     32     ephS                          ; 响应方新鲜的 X25519 公钥
32    12     nonce                         ; 随机 GCM nonce
44    ...    sealed                        ; 直到 UDP 长度末尾
```

- 【规范】`sealed = AEAD(key = Expand(psk, "tsubasa-handshake-v1|" || ephC || ephS), nonce, plaintext, AD = ephS)`；明文至少 68 字节：`timestamp u64 | session id u32 | fields | zero padding`（§3.2 L86–97）。
- 【规范】正常响应的 sid 随机且非零；没有共同版本时 sid=0 的 refusal 见 §4.5。认证失败或请求不合法不回包。
- 【实现/我方待验证】initiator 还要检查 response 的 timestamp/版本字段/会话状态；`PROTOCOL.md` L102–104 说 sealed 延伸至整个数据报，旧版只发 128 字节，接收方能读二者的 128 字节及以上包。**不要把 280 当作接收拒绝阈值**：280 是参考发送方的上限。未明文规定的超大 UDP 包资源上限需要我方自定并单列测试。

### 4.3 握手封包尺寸限制

- 【规范】握手两包各为 128..280 字节，且**每个包重新抽长度**，不是固定 128（§3 L62–67）。最小总长：init `48 + (64 + 16) = 128`；response `44 + (68 + 16) = 128`。参考发送抽 [128,280]；加 §7 混淆 +17 后最大 297，低于常见 312 的 drop window（`crypto/crypto.go:63-68` 注释）。
- 【规范】`PROTOCOL.md` L102–104 允许接收端接受任何 `>=128` 字节的普通握手 datagram（旧版还会精确发 128）；发送端仍应随机抽 128..280。C# 若把接收缓冲截到 280 或误把 280 当拒绝阈值，会偏离该兼容要求（**待验证/风险**）。
- 【规范】每个重试必须是**新的** `ephC`/新握手，不能重用旧公钥；发起方可同时有多个 outstanding，哪一个先有效答复就完成哪一个。参考以 250 ms 发第二个，随后间隔加倍，总时窗 5 s（§3.6 L162–168）。

### 4.4 握手字段 TLV

【规范】固定头之后，明文里每字段都是 `type u8 | length u8 | value[length]`，到 `type=0` 结束；零值 type 实际由后面的零 padding 提供。未知 type 的字段按其 length 跳过（§3.3 L106–118）。字段至少包含 versions 与 capabilities；没有声明的 capability 视为未声明。

| type | 名称 | value |
|---:|---|---|
| 1 | versions | init：`min u8 \| max u8`；普通 response：`chosen u8`；refusal response：`min u8 \| max u8`。 |
| 2 | capabilities | 位图字节串；前八字节按**小端 u64** 解释（§3.3 L115）。 |

实现提醒：capabilities 的值长度可以大于 8；双方只按已知前 64 位协商，尾部保留位不得使报文无效。由于字段以零 padding 结束，接收方应在明文内解析到 type=0 即停，不能把 GCM 解密后的全部零尾当成额外字段。

### 4.5 无共同版本（refusal）

【规范】init 通过认证但双方没有共同版本时，响应方发送**认证过的** response：`sid=0`、`ephS`=32 个随机字节（不用于建立会话），versions 字段值是响应方支持的 `min u8 | max u8`。不创建 session，只用于让 initiator 日志说明拒绝原因（§3.4 L131–137）。它不是静默丢弃；与 AEAD 失败的静默路径不同。

### 4.6 会话初始密钥（phase 0）

【规范】普通握手完成后（§3.5 L139–160）：

```
dh         = X25519(own ephemeral private, peer ephemeral public)
prk        = HKDF-Extract(salt = psk, ikm = dh)
transcript = ephC || ephS || version        ; version 为 1 字节，当前为 0x02
key_c2s    = HKDF-Expand(prk, "tsubasa key c2s v0|" || transcript, 32)
key_s2c    = HKDF-Expand(prk, "tsubasa key s2c v0|" || transcript, 32)
```

initiator 用 `key_c2s` 封装发送、用 `key_s2c` 打开接收；responder 相反。若双方都声明 bit0，再保存：`chain = HKDF-Expand(prk, "tsubasa chain v1|" || transcript || capabilities, 32)`；其中 capabilities 为八字节小端、实际协商生效的位集合（L152–160）。只有 `shared & 0x1 != 0` 才派生该 chain。

【实现细节/待验证】X25519 的输入校验（如低阶点/全零共享秘密）未在 `PROTOCOL.md` §3.5 明文列出；我方应遵循所用 X25519 库对无效共享秘密的拒绝语义，并单独测试，不能把它伪称规范原文。

## 5. 会话数据报、计数器与多路径（§4）

### 5.1 数据报格式与开销

```
偏移  长度   字段
0     4      sid u32                       ; 响应方分配的会话 ID；握手包用 0 区分
4     8      counter u64                   ; 见 5.2 的位布局
12    ...    ciphertext || tag             ; AES-256-GCM 加密的隧道帧/字段
```

- 【规范】nonce = 4 个零字节后接 `counter` 的 8 字节大端，即 12 字节 `00000000 || counter`；AEAD 的 AAD 是数据报前 12 字节（sid+counter），密文置于其后。固定开销 **28 字节**：sid 4 + counter 8 + tag 16，另加被加密的帧/padding/fields 长度（§4 L170–177；`crypto/crypto.go:57-62`）。
- 【实现】外层再叠混淆时开销另计（§7 +17）；QUIC look 数据报的 masking/CID 另计（§8.4，客户端 +9、服务端 +1）。这些都不是会话 AEAD 的 28 字节。
- 【规范】接收方在碰 replay window **之前**必须先验证 AEAD；每 `(key phase, path)` 维护独立 replay window，每个 number 只接受一次。窗口必须宽，参考值 8128；比窗口更老的 number 拒绝（§4 L190–194）。不得先记已收到、后验 tag。

### 5.2 counter 的位布局与 key phase

```
bit 63       key phase: 0 = 握手后的第一套密钥；1 = §6 或 §8.1 的升级后密钥
bits 62..56  path: 路径编号 0..15
bits 55..0   number: 在该 path、该 phase 下从 0 开始逐包递增（56 位）
```

来源：§4 L179–188。数据包密钥 phase 0 在普通握手成功后使用；进入 PQ 新密钥/混合握手时改为 phase 1，number 从 0 重新开始（§6 L503–509；§8.1 L614–616）。number 是 tunnel 层计数，不等于流层 `pn`；流层 `pn` 在独立的 STREAM payload 里。

### 5.3 路径 0..15（§4.1 L196–216）

- path 0 是握手所在的那个本地/远端地址对。会话可有多个路径（典型是客户端多个 socket 到一个或多个服务端口，或 roaming）。
- 【规范】发起方从**新源地址**发送某 path 的合法认证数据包来开路径；响应方（或任何接收方）从首个在该 path 成功认证的包学习地址，之后可把该 path 回给该地址。数据包里的 path 位是该包在该地址对间被发送的标号。
- 【规范】同一路径上的地址漫游/换 socket，用“在该 path 已收到计数器最新的认证报文”学习新地址；被后发先至的旧包不能把地址改回去。对旧地址测得的路径统计属于旧地址对，必须丢弃。没有单独关路径帧；停止在不再投递的路径上发送即是关闭。
- 报告按路径分别计数；数据包 AEAD 的 AAD 含 path 位，所以 path 位不能在不破坏认证/重放状态情况下篡改。src/counter 之外没有额外的 path-open 握手字段（普通路径）。

## 6. 隧道帧与字段（§5）

数据包解密后的明文由**一个**隧道帧开始，随后可跟字段。帧的类型字节：低 6 位是 type，bit7 (`0x80`) 表示明文尾部有 fields，bit6 (`0x40`) 请求对端立即报告（§5 L218–233）。

```
plaintext = frameBytes || zeroPadding || [ fieldsBytes || totalFieldsLength u16 ]
            若 type bit7=1 才有尾部的 fields：字段总长 u16 是明文最后 2 字节。
```

因此仅 type=0 的“无帧、只带字段”包也可存在；padding 位于帧和 fields 之间，长度由发送方选择，全在 AEAD 内。接收方忽略未知 type 的整个帧；若 type bit7 置位，仍必须处理帧后面的字段（§5 L249–250）。字段区由明文末尾的 u16 总长定位，不需要理解未知帧体；不要因未知类型就丢掉同一明文的合法 fields。`PROTOCOL.md` L249–251 明确列出 `0x06,0x09,0x0A,0x0B,0x10` 是 v1 的废弃 type，不得使用。

### 6.1 帧类型表

| type | 名称 | 紧随 type 的布局 |
|---:|---|---|
| 0x00 | none | 无帧内容：用于带字段的包（§5.2）。 |
| 0x01 | DATA | `length u16 \| seq u32 \| data[length]`。 |
| 0x02 | FRAG | `message u16 \| seq u32 \| offset u16 \| total u16 \| length u16 \| data[length]`。 |
| 0x03 | KEEPALIVE | 普通为空；仅在 §5.8 的 in-place proof 内为 `1 u8 \| session u32`。 |
| 0x04 | PROBEREQ | `round u32 \| n u8 \| n × (size u16 \| count u8)`。 |
| 0x05 | PROBE | `round u32 \| size u16`。 |
| 0x07 | FECDATA | `generation u32 \| index u16 \| inner frame`。 |
| 0x08 | FECREPAIR | `generation u32 \| k u16 \| e u16 \| seed u32 \| coded[e]`。 |
| 0x0D | NACK | `n u8 \| n × (generation u32 \| have u16 \| try u8)`。 |
| 0x0E | KEM | `kind u8 \| n u8 \| index u8 \| seed u32 \| length u8 \| data[length]`。 |
| 0x0F | STREAM | `length u16 \| token u32 \| packet[length]`，见 §7 与 streams 草案。 |

来源：§5 表 L235–247。字段长度固定宽度均为大端；`length` 为 16 位，因此单个未分片 frame 的 payload 上限受 65535 及实际 path MTU 共同约束。

### 6.2 字段 TLV 与声明序号

【规范】字段是 `tag u8 | length u8 | value[length]`；未知 tag 按长度跳过。字段不参与外层 FEC 修复：重建出的帧不含字段（§5.2 L266–272；§5.5 L392–393）。

| tag | 名称 | value |
|---:|---|---|
| 0x01 | report | `path u8 \| counter u64 \| packets u64 \| bytes u64 \| received-at u64 \| held u32`（§5.3）。 |
| 0x02 | seen | `n × (tag u8 \| version u16)`，确认已收到对端的哪些声明。 |
| 0x03 | hops wanted | 空，请求 relay 报告 hops。 |
| 0x04 | hops | `n × (hop u8 \| round trip u16 \| loss u16 \| rate u32 \| low u16 \| high u16)`。 |
| 0x10 | repairs | `version u16 \| repairs u16 \| loss u16 \| flags u8`。 |
| 0x11 | sizes | `version u16 \| low u16 \| high u16 \| largest u16`。 |
| 0x12 | carry | `version u16 \| paths u8`；client 的声明。 |
| 0x13 | ports | `version u16 \| n × port u16`，其中 `1 <= n <= 64`；server 的声明。 |
| 0x14 | addresses | `version u16 \| n × (address[4] \| bits u8)`；client 的 IPv4 地址。 |
| 0x15 | addresses IPv6 | `version u16 \| n × (address[16] \| bits u8)`；client 的 IPv6。 |
| 0x16 | in place of | `version u16 \| packet`；client 的旧会话 proof 包。 |
| 0x17 | reports wanted | `version u16 \| interval u32`，interval 单位微秒。 |

来源：§5.2 表 L266–287。

【规范】tag `>=0x10` 是**声明**（declaration）：每个有 `version u16`，值每变一次发送方从 1 递增；比较按有符号 16 位序列号，差值 >0 才算新版本（L289–301）。声明仅在变化时主动发；在收到对端 `seen` 之前应把它附在每个尚有空间的包后；没空间单独发并按增长间隔重试。接收方接受比当前新的版本并立即在自有包中 `seen`；旧版本忽略；`seen` 里已有版本则之后随便车再次命名或空闲时立即发。复制/乱序到达不影响结果。

【规范】若附字段会让包超过路径承载上限或落入丢包长度区间，发送方放弃把该字段放入该包，保持原定包长，稍后发或单独发（§5.2 L303–305）。因此读包时字段存在依赖 type bit7 与末尾 u16 总长，而不是假定每包有字段。

### 6.3 外层报告（§5.3 L307–347）

- report 值：`counter` = 在该路径收到过的最高完整计数器（8 字节原值）；`packets`、`bytes` = 该路径累计收到的数据包数与包字节数（**不含 obfs 包装**；是 §4 数据包口径）；`received-at` = 收到该最高计数器包的本地时钟微秒（零点自选）；`held` = 从该包到达到发本报告经过的微秒。
- 只有对端声明过想接收报告时才发。接收方按 `reports wanted.interval` 为每条路径计时：有包到达且距上次报告超过 interval 就欠报告，随该路径上的下一个包附带，或 interval 内在空闲时单独发；interval=0 表示禁报。发送方超过 interval + 一个 RTT 才把报告算迟。
- 无帧字段包（type=0）不算“有包到达”、也不触发新欠报告；**KEEPALIVE** 算到达包，所以可用来测闲置路径。bit6 请求立即报告：接收方即刻回报告，报告显示路径还能双向通行、收到多少包。报告本身不是可靠 ACK：被丢后后续报告是全量值；不同 kind 的报告合并方式按实现，但协议语义以最新快照/latest received-at 为准。
- 报告使发送方估算 RTT（用 received-at - 本地发送时刻 - held 去未知常偏移）、单向延迟、接收速率、路径收包率；多路径发送选择据此进行（L342–347）。

### 6.4 路径尺寸建模（§5.4 L349–360）

【规范】`PROBEREQ(round,u8 n, n*(size u16,count u8))` 要求对端按每个 `(size,count)` 发送把 UDP payload padding 到指定 size 的 `PROBE` 帧；`round` 关联请求。收到哪些 size 即哪些能通过路径。发现丢包窗口后用 `sizes` 声明：不要发送 UDP payload 在 `[low, high]` 的包，不要发大于 `largest`；0 表示无此约束（逐个字段的 0 含义按“无范围/无上限”）。发送方必须 padding 到范围以上或拆内容到范围以下；若无法则按 §5.2 不在字段上越界。

### 6.5 外层 FEC、repair 与 NACK（§5.5 L362–411）

这是**隧道外层**的可选 FEC，双方可独立开关每个发送方向；与 streams 的 stripe FEC 完全不是同一套编号或系数。

1. 发送方把应用 DATA/FRAG 帧分代（`generation u32`），每个源帧放进 `FECDATA(generation, index, inner frame)`，`index` 从 0 递增；这一代的源数 `k` 即源帧数。
2. 【规范】每个源先填充成长 `e = 2 + 最长源帧字节数` 的符号：`length u16 || sourceFrame || zeros`。`FECREPAIR(generation,k,e,seed,coded[e])` 的 `coded` 是对所有 k 个源符号逐字节在 GF(256)（多项式 `x^8+x^4+x^3+x^2+1`，`0x11D`）线性组合：`coded = Σ c[i]·symbol[i]`。
3. 【规范】外层系数生成：`s=(seed<<1)|1` 的 64 位整数，对 i 从 0..k−1 反复 `s ^= s<<13; s ^= s>>7; s ^= s<<17`（64 位回绕），`c[i]=low8(s)`，若为 0 改 1（L383–388）。持有任意 k 个独立 sources/repairs 即可解缺源。这是隧道 FEC 的系数流；不要拿它算 streams REPAIR 的 `fillCoeffsMixed`。
4. `FECDATA` 里的 inner frame 参与 FEC，外层跟在后面的 fields **不**是符号的一部分，重建帧没有 fields（L366–393）。
5. `repairs` 声明要求对端按 `repairs`（每代额外 repair 数）、`loss`（观测丢包率/65535）和 flags 工作：bit0=本端会回应 NACK；bit3=长期没有对端损失，允许在一次关闭代的时间窗内把 >=16 个包做成最多 128 源一代；bit1=对更有信誉的路径也如此，并要求更小的批量发成无 FEC 的 DATA；bit2=尚未统计到对端包时设置，发送方仍按其既有 repair 策略或 `repairs` 的较大者。来源 L395–405；具体发送节奏实现见上游。
6. `NACK(n, n*(generation,have,try))`：接收方 symbol 数不足时按代请求更多 repair；`have` 为已持有符号数，`try` 是对该代的请求次数，用于把路径上重复的 NACK 去重。发送方用**本代尚未用过的 seed** 回新 repair（L407–411）。NACK 是额外的请求机制；FEC 本身按生成是独立方向的。

【我方现状】`FecStripeEncoder` 实现的是上表第 2–3 条这种“长度前缀 + xorshift 系数”的外层/基础编码（`src/TsubasaSharp.Crypto/Fec/FecStripeEncoder.cs:8-20,168-182`，注释明确指出 seeded/'mixed' upgrade 非 M0 baseline）；它**不是** streams 的条纹编码器，不能直接用于 stream REPAIR。

### 6.6 其余隧道字段/能力行为

- **KEEPALIVE（§5.6 L413–419）**：某条路径一段时间没发包就发 KEEPALIVE 并置 bit6 请求报告；这是协议中唯一由本地时钟触发的包，间隔由发送方自定。KEEPALIVE 算到达，触发报告义务；纯 type0 字段包不算。
- **Hops（§5.7 L421–431）**：只有声明 bit6 的 relay 才可回答 `hops wanted`。`hops` 里的 hop 0 是它自己往前的下一跳，随后逐跳递增；每次全量列出。`round trip` 毫秒、`loss` 为 1/65535 分数、`rate` 千比特/秒、`low/high` 是该 hop 的丢包长度范围。relay 被问时才向更后面继续问。
- **Session in place of（§5.8 L433–449）**：client 换到同一服务器的新 session 时可声明 `in place of`（版本+旧会话的一个数据包）。该旧包必须可用旧会话密钥打开、内含 `KEEPALIVE(1|新 session id u32)`，并且新 session 的 sid 匹配。服务器验证同一个 client 持有两把会后，可让新 session 继承旧 session 对外表现（例如上游 socket 的源端口）和两向 FEC 请求量。这是证明字段，不是把旧 sid 当新 sid。
- **Ports/carry（§5.9 L451–472）**：服务器可把多个 UDP 端口当一个监听面，任意端口收握手和会话包，并从收到包的端口回；client 用 `carry(paths u8, 0=无限制)` 声明并接收 `ports`（含建会话的端口，n=1..64）。client 可把后续 path 开到其中任一端口并给路径换 socket；两向路径可不同，各自按本端发送质量选；服务端受 carry 路径上限约束，只有显著更优才替换路径。
- **Addresses（§5.10 L474–484）**：携带多个客户端的 client 声明其内层 IPv4/IPv6 前缀（地址+bits）；每次全量，省略即放弃。服务端按最近声明把匹配目的地址的流量送来，声明的地址可直接被触达；前缀只支持单个地址的完整长度（IPv4 32 / IPv6 128），更长网络留给后续版本，服务器不支持的省略。

## 7. 外层 STREAM 帧与流层关系

【规范】隧道 frame type `0x0F` 的 payload 格式：`length u16 | token u32 | packet[length]`（§5 表 L247）。`token` 是客户端的 stream connection 标识，可跨 session 存活；`packet` 是 streams 层自己封装的包，流层自行确认/修复。`PROTOCOL.md` 不定义 packet 内部格式（L126）。

- 【规范】只有协商 bit3 streams 才用此层；bit5 carried sessions 的转发者只把 `packet[length]` 原样转交，不进行流层修复或排序（L128）；真正的流层端点才消费 `packet`。
- 【实现】外层 frame 可被 padding 到路径尺寸的 `padTo`；padding 在 `length` 指定的 packet 之外，不属流层数据。对应 `internal/frame/frame.go:200-236,456-475`；流层 packet 的大小、FEC 定位等以 [streams-zh.md](streams-zh.md) 为准。

## 8. 可选后量子升级（§6）

### 8.1 两阶段 ML-KEM-768 交换（普通握手后）

只有双方都声明 bit0 且使用普通握手时，在握手成功之后、任何非 KEM 数据之前执行（§6 L486–509）：

1. initiator 生成 ML-KEM-768 (FIPS 203) 密钥对，发送 encapsulation key `ek`（1184 字节）；
2. responder 对 `ek` 封装，得 32 字节 shared secret 和 1088 字节 ciphertext `ct` 回给 initiator；
3. 双方计算（§6 L494–501）：

```
prk2    = HKDF-Extract(salt = chain, ikm = shared secret)   ; 32 字节 shared，chain 为 §4.6
h       = SHA-256( ek || ct )                              ; 无额外域标签
key_c2s = HKDF-Expand(prk2, "tsubasa key c2s pq v1|" || h, 32)
key_s2c = HKDF-Expand(prk2, "tsubasa key s2c pq v1|" || h, 32)
```

随后使用第二套密钥，数据包 key phase=1、number 从 0 重新开始（L503–504）。新 key 就绪前，只能在 phase 0 发 KEM 帧；拿到新 key 后旧 phase 只允许 KEM 帧，新 phase 不允许 KEM 帧，**整个会话生命周期**都如此检查（L506–509）。

### 8.2 KEM 帧分片与可靠交付

【规范】`ek` 与 `ct` 都超过握手数据报上限，因此各按 **89 字节**切块，最后一块补零：ek 14 块、ct 13 块。每块作为 KEM frame 装入一个数据报，整个 packet 长度每次抽在 128..280；这些块是一代的源，按 §5.5 同样做 FEC（`e=91`），所以收到任意 14 个（ek）或 13 个（ct）合适 symbols 可重建（§6 L511–518）。KEM frame value：`kind u8 | n u8 | index u8 | seed u32 | length u8 | data[length]`（§5 表 L246）。

| kind | 发送方 | 含义 |
|---:|---|---|
| 1 | initiator | 其 `n` 个 encapsulation key 源中的第 `index` 个。 |
| 2 | initiator | 对 `n` 个 key 源的 repair，系数由 `seed` 决定。 |
| 3 | responder | 其 `n` 个 ciphertext 源中的第 `index` 个。 |
| 4 | responder | 对 `n` 个 ciphertext 源的 repair。 |
| 5 | initiator | initiator 目前持有 ciphertext 的 `n` 个 symbols；`index` 计它对 ciphertext 的第几次请求。 |

【规范】initiator 驱动交换：先发 key 的源和若干 repair（或最多再多四个），响应方一旦能重建 key，就发 ct 的源与 repair（或最多再多四个）；initiator 尚无完整 ct 时，不时发 kind 5，若一个 ct 符号也没有则再补 key 符号；responder 对每个首次见的 kind-5 `index` 回足够 ct 符号。initiator 一旦得到完整 ct 就立刻发新 key 数据包；responder 收到首个这样的包后可忘 ct 缓存（§6 L520–537）。

【规范/安全动机】普通第一套密钥已经有 PSK 混入；PQ 升级额外防守“先录流量、后破 X25519、并在当时或之后掌握共享口令”的对手。它本身不做额外身份认证，认证仍来自 PSK（§6 “What this exchange is for” L539–546）。

### 8.3 我方现状与验证状态

【我方现状】以 2026-12-24 lead 修复后的 `SessionKeySchedule.cs:72-125` 为准：`DeriveUpgraded(chainKey, mlKemSharedSecret, ek, ct)` 把原始 `ek||ct` 作为 transcript；`DeriveHybridUpgraded(...)` 先把 `tsubasa-hybrid-v1|` 拼到 `ek||ct` 前，再调用共同辅助函数。`DeriveUpgradedFromTranscript(chain, shared, transcript)` 计算 `h=SHA-256(transcript)`、`HKDF-Extract(IKM=shared, salt=chain)`，并以 `tsubasa key {c2s|s2c} pq v1| || h` 派生两方向。

- `DeriveUpgraded` 匹配普通握手后 §6 两阶段 ML-KEM 升级的 `h=SHA-256(ek||ct)`（`PROTOCOL.md` L494–501；上游 `link/pq.go:339,372` 传递原始 `key||ct`，`crypto/crypto.go:508-524` 仅对调用者给的 transcript 哈希）。
- `DeriveHybridUpgraded` 匹配 **§8.1 QUIC look 一次往返混合握手** 的 `h=SHA-256("tsubasa-hybrid-v1|" || ek || ct)`（`PROTOCOL.md` L606–612；`crypto/hybrid.go:83-104` 明确在 transcript 前拼 `hybridLabel`）。
- **验证与边界**：`X25519AndHkdfTests.cs:79-94` 分别断言普通升级向量、hybrid 升级向量和显式 transcript 路径；lead 回传两套 KAT 均通过（本子任务只读核对源码，未另行运行 `dotnet test`）。API 已将无标签/带标签两种模式分开；QUIC look 的链派生与无 phase-0 数据包规则仍须单独互测，不能由这两条 KAT 推论。

## 9. 混淆（§7）与 QUIC look（§8）

二者都是可选外观层，**不能用加密/认证替代品**理解；两端必须配置一致；启用后会话 AEAD 仍是认证主体。『look』只模仿外观，不是 QUIC 的密钥调度。

### 9.1 Obfuscation（§7 L548–567）

若启用，每个 UDP 数据报（握手或数据）都包成：

```
prefix[5] | nonce[12] | body
body = AES-256-CTR(key = SHA-256("tsubasa-obfs-v1" || 0x00 || psk),
                  counter block = nonce || 0x00000000, data = 原 UDP payload)
```

- 每条 datagram 随机 12 字节 nonce；密钥由 PSK 派生，**加 1 字节 0x00 域分隔**。固定增加 17 字节（5 prefix + 12 nonce），body 与原长度相同。
- 接收端丢弃 prefix 不看其内容；发送端可把 prefix 填随机 5 字节，或填 TLS application-data record 头外观 `17 03 03 | length u16`（length=nonce+body 长度）。发送方可随时切换。
- 此层隐藏 sid/counter 并让每个包外观均匀，不认证也不保密内容（AEAD 做这两件事）。注意它影响尺寸预算：§5.5/crypto 注释中 280+17=297 低于常见 drop window 312。

### 9.2 QUIC look 的混合握手（§8.1–8.3）

QUIC look 与 §7 混淆互斥、可替代它，走 UDP 且两端配置一致；会话开头模仿浏览器的 QUIC 握手到配置的真实站点，之后每个包模仿 QUIC short header（§8 L569–578）。

【规范】一次往返内把 §4 的握手与 §6 的 KEM 合在一起（§8.1 L580–616）：

```
init  = ephC[32] | ek[1184] | nonce[12] | sealed   ; initiator -> responder
resp  = ephS[32] | ct[1088] | nonce[12] | sealed   ; responder -> initiator
```

- initiator sealed 的 key = `Expand(psk, "tsubasa-handshake-v1|" || "tsubasa-hybrid-v1|init|" || ephC)`，AAD=`ephC||ek`，明文为 §3.1 的 timestamp|fields|padding；响应 sealed 的 key 为同类 `... || "...|reply|" || ephC || ephS`，AAD=`ephS||ct`，明文为 §3.2。失效时按 §3.1 时间戳/ephC 重放规则；同一个 ephC 无论走哪种握手只能被接受一次（L593–601）。无共同版本 refusal 时 ephS 与 ct 都是随机（L598–599）。
- 两方向的 sealed 都延伸至各自 carrier 给出的长度，内部零填充（L603–604）。
- 混合模式会话密钥仍用 §4.6 的普通 key+chain（**视为已含 CapPQ**，不管双方宣告位如何）；再执行 §6 同款二阶派生，但 h=`SHA-256("tsubasa-hybrid-v1|" || ek || ct)`（§8.1 L606–612）。会话从第一包就用第二套密钥且 key phase=1；第一套密钥永不发数据且接收必须拒绝；不发 KEM frame（L614–616）。

【规范】carrier（§8.2 L618–665）：initiator 在 QUIC v1 Initial 包内发 TLS 1.3 ClientHello，按 RFC 9001 §5 用自抽 DCID 派生的 Initial 密钥保护；参考填一个真实浏览器抓到的 ClientHello，发两个 **1250** 字节 datagram，DCID 8 字节、无 SCID。group `0x11ec` (X25519MLKEM768) 的 key share 为 `ek||ephC`；普通 X25519 的 key share 再放一次 `ephC`。`encrypted_client_hello` 扩展用 outer 形式：type0,KDF1,AEAD1,configuration id,32 字节 encapsulated key,payload=`nonce||sealed`，总长从 144/176/208/240 中取（浏览器占位长度）；SNI 是站点的。

 responder 从 Initial 的 CRYPTO 帧重排 ClientHello（可乱序/重复），若两个 key share 都在、长度合法且 init 认证通过，则回两个 datagram：1) 相同 DCID 的 server Initial，QUIC Initial 密钥保护，应答并携带 TLS 1.3 ServerHello（含 client session id、选中的 cipher suite、group 0x11ec 的 key share `ct||ephS`），源连接 ID 为 responder 抽的 8 字节；2) 一个填满 datagram 的 QUIC Handshake packet（long header type2），payload=`nonce||sealed`；其头保护 mask 是某个 QUIC 所需 sample 经 AES-128 加密、使用 `Expand(psk, "tsubasa handshake hp|" || ephC || ephS)` 的 16 字节 key，packet number=0（L645–653）。initiator 任一顺序读两包，按 RFC 8446 §4.1.3/4.2 校验并完成；忽略非 genuine answer，不能被伪造的 ServerHello 抢先终止。

【规范】损失恢复（§8.3 L667–676）：four datagrams，全必须到；无回答的 initiator 用相同 ClientHello、新 Initial packet number 重发，参考 300 ms 起倍增、总 5 秒；responder 重发相同 answer，不重复接受；任一端可从另一 transmission 补齐。responder 在地址验证前发给该地址的字节不超过对端发来的 3 倍。

### 9.3 QUIC look 数据包（§8.4 L678–707）

```
client -> server: first[1] | connection id[8] | masked[12] | sealed
server -> client: first[1] |                   masked[12] | sealed
```

- `first`：最高两位 `01`（QUIC short header 风格），其余 6 bit 随机。
- `masked`：`(sid u32 || counter u64)[12]` 与 `AES-128(key=Expand(psk,"tsubasa quic data hp v1")[:16], block=sealed 前 16 字节)` 的前 12 字节异或得到（即 key 是 HKDF Expand 输出的前16字节；使用标准 AES-128 块加密）。
- `connection id`（只有 client→server 带）是 `AES-128(key=Expand(psk,"tsubasa quic data cid v1")[:16], block=sid||path||11 个零字节)` 输出前 8 字节；它只由 sid 和 path 位决定，对一路径稳定、不同路径不同。服务器拒绝 CID 不匹配 (`sid,path`) 的包。
- 用 `sealed` 本身是 §4 会话 AEAD 的输出。相对 §4 裸数据包：client 侧 +9 字节（first1+CID8），server 侧 +1 字节（first1）；§7 obfs 则两侧 +17。QUIC look 同样“只隐藏头、不认证”，安全由会话 AES-GCM 提供。
- **【规范】** 在 QUIC look 的线上不接受 §3 普通 Handshake-init（L707）。不要将普通握手解析器/数据包解保护混用于此模式。

### 9.4 非本协议 QUIC 流量（§8.5 L709–724）

responder 配一个真正支持 HTTP/3 的站点；对不是有效 tsubasa hybrid handshake 的 QUIC 包（无本协议 key share、payload 长度不符、init 认证失败等），用每发送方独立 socket 按 datagram 转发给该站，再原样带回它的回答。发送方完成的是与站点的真实 QUIC 握手并看到站点证书。它按 RFC 9000 §8.1 对未验证地址限制回包 <= 对方发来 3 倍；responder 不持有站点密钥，当发送方向站点新选的、至少 8 字节且之前未用过的 CID 发包时，可把该地址视为已验证（站点只向那个地址发过那个 CID）。

### 9.5 其他 carrier：TCP 形状（§9 L726–732）

v2 还描述 TCP-shaped datagram 的承载：带真实 TCP 头/序列号的外观，但**没有** TCP 重传与流控；因此不是“走可靠 TCP”，也不能假设丢包会自动重发。我方若实现 transport 的 TCP fallback，注意上游另有一个用可靠 TCP/TLS 字节流承载完整 tunnel session 的旧回退路径（`relay/stream.go`、`tsconn` 的 2 字节 framing）；那是一条独立部署路径，不属于本文 UDP v2 数据包布局，且不要与 streams capability 混淆。

## 10. 部署值、尺寸与限制

- **【规范/实现】** 握手发送长度 128..280，每个重新抽；首包最小验证长度 128，接收兼容更大。数据包长度没有单一协议常量，发送方按路径探测结果 padding/split；默认部署的 outer UDP payload 上限：命令 `-mtu` 默认 **1452**（`cmd/tsubasa-client/main.go:44`、`cmd/tsubasa-server/main.go:41` 等）。启用 obfs 再 +17，会相应缩小内部可用空间。
- **【实现】** 外层 STREAM 的 `MaxStreamPayload = top - (28 + outer_overhead) - 7`，并可因 `sizes` 丢包窗/欠 tunnel report 再减；具体数字与算法见 [streams-zh.md](streams-zh.md) §2。外层 QUIC look 的 client/server 不对称额外头长必须分别计入，不能用 obfs 的 17 替代。
- **【规范】** §10（L734–744）明确不承诺：不隐藏流量存在与大小、握手设计未经外部审查、口令可离线猜测（因此 Argon2id 仍必要）。此外任何“可靠 stream 交付”只会在 streams 层，外层 tunnel 的数据包计数/报告不替上层保证可靠。

## 11. 我方当前覆盖与最小验证清单

以下来自本轮对仓库源码的静态清点，**未在此子任务运行 `dotnet test`**：

| 范围 | 现有实现/测试 | 尚缺/需验证 |
|---|---|---|
| 常量 | `ProtocolV2.cs:1-26`（版本、五种已知 capabilities、PSK/密钥/nonce/tag 长度、overhead 28、handshake 128..280、ML-KEM768 的 1184/1088/32） | 与上游生成的常量断言/接口接线。 |
| PSK | `PasswordKeyDerivation.cs`；`Argon2KatTests.cs`（独立 Argon2id 向量、确定性/口令分离） | 与 Go 的端到端 PSK 向量如已有可复核。 |
| X25519/HKDF | `X25519Agreement.cs`、`SessionKeySchedule.cs`；`X25519AndHkdfTests.cs:79-94`（RFC7748/RFC5869 向量、普通升级与 hybrid 升级各一套向量；API 已分开，lead 回传 KAT 通过） | 三层密钥的端到端握手接线；QUIC look 的链/phase 例外仍待互测（见 §8.3）。 |
| AES-256-GCM | `Aes256GcmKey.cs`、SIMD；`AesGcmKatTests.cs`、`AesGcmDifferentialTests.cs`（NIST KAT、差分/篡改） | 数据包 AAD = sid \|\| counter、nonce、两 phase 方向；replay window 尚未见。 |
| 隧道基础 FEC | `Fec/FecStripeEncoder.cs`、`GaloisField256.cs`；`FecEncoderTests.cs`（Go 参考符号匹配、混合长度、零 repair 等） | 不等于 streams FEC；FEC 帧编解码、NACK/repairs 声明、重组未实现。 |
| 握手/数据报/字段/多路径/PQ KEM/混淆/QUIC look | 本轮未见产品代码 | 全部待实现与互操作测试；先做纯编码/解析向量，再接入 UDP。 |

建议的最小互操作测试（按依赖顺序）：

1. PSK/握手密钥/两种 PQ h 的 KAT（同输入同输出；含无 PQ、有 PQ、hybrid look image）；
2. 普通握手：128 字节最小包、随机 128..280、时间偏差 ±120s 边界、重复 ephC 240s 拒绝、错误 tag 静默、无共同版本 refusal 的 sid=0/随机 ephS/versions range、initiator 回退 250ms 倍增到 5s；
3. 数据包：AAD、nonce、path/phase 位、replay window 边界、错误 phase 拒绝；
4. 隧道帧字段全表往返、长度/截断错误、未知 type 跳过与字段保留、bit6 立即报告、声明 seen 单调性；
5. §6 KEM 14/13 分片、任意丢弃下按 91-byte symbols 重建、kind5 去重、phase 切换后各方向限制；§8 hybrid QUIC look 的 ClientHello/Initial/Handshake/短头掩码至少做逐字节载体向量；
6. obfs AES-CTR 包装、prefix 两种形式、overhead 17；尺寸建模与 MTU 边界（1452 等）。

## 12. 未决问题（不能默认为已明确）

1. 普通握手接收端收到 >280 字节的合法认证包时的资源上限；上游只明确发送 128..280、接收从 128 起，C# 需自定 DoS 上限并注明非协议值。
2. X25519 低阶/全零共享秘密是否由库统一拒绝、`crypto/crypto.go` 的错误分支如何处理；规范未写。
3. 未知隧道帧 type 的跳过边界（仅 `PROTOCOL.md` L249 的一句话，参考实现对字段如何保留需再核对）；不建议猜测未知帧长度字段布局。
4. 字段合并/去重、声明时钟/重数以及多个 peer report 交错时的唯一最新值规则，正文有语义但无全部细节；实现需与 Go 参考互测。
5. 普通升级与 hybrid 的 C# h 上下文已分开（`DeriveUpgraded` / `DeriveHybridUpgraded`），lead 回传两套 KAT 通过；但 QUIC look 的链派生与无 phase-0 数据包规则仍待互测。
6. 本文只覆盖线协议；streams 的线格式/生命周期/拥塞与 pacing 见同目录 `streams-zh.md`，不要与 tunnel 的 report/NACK/FEC 混用。
