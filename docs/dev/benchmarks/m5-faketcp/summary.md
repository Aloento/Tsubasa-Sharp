# M5 fake-TCP slice — 测试/实测摘要

日期：2026-12-24（本地 Europe/Paris；E1 UTC 16:53–16:58）。范围：M5 的首个 fake-TCP 切片，不是完整 M5；不声称 L4/G2/G7/G8 通过。

## 数字一览

| 项目 | 结果 | 证据 |
|---|---|---|
| Portable 测试（Release，xunit） | **62 passed / 0 failed / 0 skipped**，98 ms | `docs/dev/evidence/m5-faketcp-linux-raw/portable-tests.log` |
| — PacketCodecTests | 13 | 校验和/构建/解析/边界/畸形 |
| — EndpointTests | 27 | 握手/重传/乱序重复/窗口/RST/Reset/seq 回绕/并发 |
| — KatTests | 7 | 34+8+8 checksum、6 packet、8 scenario/69 step、2 window×3 阶段，全部字节相等 |
| — LinuxSupportTests | 15 | RST 规则、BPF 模拟、PeerTable、平台守卫、Linux ABI 常量 |
| KAT JSON | 52 KB，sha256 `3440d93f96a8e1396b2e884667c414d4b11b0f071392073051ffae4feaac05b6` | `tests/TsubasaSharp.FakeTcp.Tests/Vectors/m5-faketcp-kat.json` |
| 上游 oracle commit | 808c8d6b231d4e1fc29f75843717d72ce63227ff | generator + JSON metadata |
| E1 raw self-echo | **PASS：8/8 payload 全相等**（1,37,137,1200,1400,1460,8192,65495 字节），cleanup=ok | `self-echo-pass.log` |
| E1 upstream v2 握手 | **PASS**：attempts=1, version=2, negotiated=0x0；wire 抓到 SYN/SYN-ACK/ACK + 握手 init/response | `upstream-interop-attempt4-wire-watch.log` |
| E1 upstream Session 数据 | **PASS：4/4**（DATA 帧 8/17/300/1150 字节回声全相等，frame_error=None，exit 0）；修复 harness 漏 DATA 外层帧 | `upstream-interop-framed-attempt.log`；旧失败尝试 `upstream-interop-attempt4-wire-watch.log` 保留为历史 |
| E1 清理 | /tmp/tsubasa-m5-* 无残留；iptables/nft 恢复基线；无 M5 相关进程 | `cleanup-verification.txt` |
| upstream Linux server 二进制 | 11039778 B，ELF，sha256 `cffc0a8fa95903982b3328edbc089c9c64a71757ea666820bd5e074634a3144f` | artifacts/m5/upstream-linux/tsubasa-server（gitignored） |
| E1 上运行的 harness 发布包 | 单文件 42,933,518 B，sha256 `fa0156b73b2e7fe6ef526d1819b57f9582ed5a6e22bb359ae7bc24ef59d155e6` | benchmarks/tmp/m5/publish/linux-x64/M5FakeTcpHarness（gitignored） |

## 运行命令（portable）

```powershell
& '%USERPROFILE%\.dotnet\dotnet.exe' test tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj -c Release --nologo
```

E1 自环：

```bash
sudo -n /tmp/tsubasa-m5-harness/M5FakeTcpHarness self-echo --port 45123 --client-port 45124
```

（其余发布/互操作复现步骤见 `scripts/interop/m5-faketcp/README.md` 与 `docs/dev/specs/m5-faketcp-slice-zh.md`。）

## 关键事实

- E1：Ubuntu 24.04 / kernel 7.0.0-1013-oracle / x86_64，无 dotnet；raw socket 与 iptables/nft 均在真实内核上工作。
- 首次 E1 失败根因是 Linux 上 `IP_HDRINCL` 应为 3（变量误写成 Windows 的 2，实际设置了 IP_TTL），不是 BPF 或校验和；修复后自环通过，并新增 ABI 常量测试防回归。
- upstream 互通：旧 harness 未把数据包成 tunnel frame，握手后无转发；改用 `TunnelFrameCodec.BuildData` 封装与解析后，2026-12-24 17:04 UTC 复测 PASS（4/4 尺寸，cleanup ok）。新的 framed 发布包 42,934,026 B sha256 `EE66127A3279BF0F73548A3D00F4720BAA673ABB81E1317909A87B436F4C954B`；`run-e1-framed-interop.ps1` 可复现。仍非 L4/G2/G7/G8 通过。
- 本轮未测吞吐/延迟/长稳/丢包/多 peer/跨主机。开始时 HEAD=80215a8；Carrier 提交为 `c507b8d`，FakeTcp 库/测试/KAT/E1 证据与 framed harness 提交为 `88cfd13`（Carrier/FakeTcp 项目已加入 `TsubasaSharp.slnx`，测试 harness 不加入产品解决方案）。E1 自环与 framed 互通二进制都是在本地由对应工作树发布（framed 发布源码随后提交为 `88cfd13`，并已在 E1 复测），不是 CI 构建产物；最终全量 CI run `51631027395`、CLI AOT run `51631027362` 均不运行 E1 harness。

