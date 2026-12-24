# M5 fake-TCP harness（测试用，不是产品代码）

本目录是 M5 fake-TCP 切片的互操作/真实运行验证 harness，未加入 `TsubasaSharp.slnx`，不被产品工程引用。

- `M5FakeTcpHarness.csproj` + `Program.cs`：引用 `TsubasaSharp.FakeTcp`、`TsubasaSharp.Protocol`、`TsubasaSharp.UpstreamStreams`。
  - `self-echo`：一个进程内 `FakeTcpListener.Bind(port)` + `FakeTcpConnection.Dial(127.0.0.1:clientPort → 127.0.0.1:port)`，服务端接收后 `SendTo` 回显；客户端依次发送 1/37/137/1200/1400/1460/8192/65495 字节并校验相等。需要 Linux x64 + root（或 CAP_NET_RAW + CAP_NET_ADMIN）。
  - `upstream`：真实 fake-TCP 承载现有 v2 `HandshakeInitiator` + `Session.Send/Open`，连接 upstream `tsubasa-server -transport faketcp`；upstream 把解密后的 UDP payload 转给 UDP echo。当前状态：握手与 Session DATA 回显 PASS（8/17/300/1150 字节四尺寸，见 `docs/dev/evidence/m5-faketcp-linux-raw/upstream-interop-framed-attempt.log`）。不是完整 L4 互操作证明。
- `run-e1-framed-interop.ps1` + `remote-run-framed.sh`：发布 `publish-framed` harness、上传 E1、执行上述 framed 互通并于退出时清理 `/tmp/tsubasa-m5-framed` 的复现脚本。
  - `dump-syn`：仅打印 loopback 测试身份的客户端 SYN（调试用，不访问 socket）。
- `udp_echo.py`：E1 上用的小型 Python UDP echo（`python3 udp_echo.py 127.0.0.1 45129`）。
- `e1-upstream-attempt.sh`：本轮 E1 上实际执行的 upstream 尝试脚本副本（root，使用 /tmp/tsubasa-m5-* 路径）。它期望以下文件已上传到 E1：
  - `/tmp/tsubasa-m5-scripts/udp_echo.py`、`raw_watch.py`、`upstream_run.sh`
  - `/tmp/tsubasa-m5-harness/M5FakeTcpHarness`（linux-x64 单文件发布）
  - `/tmp/tsubasa-m5-upstream/tsubasa-server`（从 upstream 808c8d6 临时副本构建的 ELF）
  - 端口 45125（fake-TCP server）/45126（C# client）/45129（UDP echo）；密码 `m5-faketcp-loopback-2026` 仅用于此临时 loopback 实验。

## 在 Windows 构建机上发布（PowerShell）

```powershell
& '%USERPROFILE%\.dotnet\dotnet.exe' publish scripts/interop/m5-faketcp/M5FakeTcpHarness.csproj `
  -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -o benchmarks/tmp/m5/publish/linux-x64
```

产物约 43 MB（`M5FakeTcpHarness`，旁边还有 .pdb 与许可文件）。发布时的 NETSDK1236 警告（native/win-x64/libIPSec_MB.dll 被排除）不是错误。

## E1 自环

```bash
scp -i "<ssh-key-path>" -o BatchMode=yes -o IdentitiesOnly=yes \\
  benchmarks/tmp/m5/publish/linux-x64/M5FakeTcpHarness <ssh-target>/tmp/tsubasa-m5-harness/
ssh -i "<ssh-key-path>" -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes \\
  <ssh-target> 'chmod +x /tmp/tsubasa-m5-harness/M5FakeTcpHarness && sudo -n /tmp/tsubasa-m5-harness/M5FakeTcpHarness self-echo --port 45123 --client-port 45124'
```

本轮实际通过日志见 `docs/dev/evidence/m5-faketcp-linux-raw/self-echo-pass.log`。

## 注意事项

- 不要用会强杀进程的外层 `timeout` 包装 harness：规则只在正常 Dispose 时删除，被 SIGKILL/SIGTERM 中断可能留下 iptables/nft 规则。若发生，只能按精确参数/表名删除自己端口的那一条（见规范 §7），并核对 iptables/nft 基线。
- 只允许使用实验机 E1（`<ssh-target>`），不要使用 E2；所有远端文件放在 `/tmp/tsubasa-m5-*`，结束后删除并核对无残留规则/进程。
- 模拟的 upstream 服务端（Go CLI）构建方式：在 upstream 808c8d6 的 gitignored 临时副本（`benchmarks/tmp/tsubasa-oracle-m5`，`go mod edit -go=1.27.1`）执行
  `GOTOOLCHAIN=local GOOS=linux GOARCH=amd64 go build -trimpath -o ../../../artifacts/m5/upstream-linux/tsubasa-server ./cmd/tsubasa-server`。
  E1 上启动：`TSUBASA_PASSWORD=<pw> /tmp/tsubasa-m5-upstream/tsubasa-server -transport faketcp -listen 127.0.0.1:45125 -upstream 127.0.0.1:45129 -window none -v`。
- 最终的 `src/TsubasaSharp.FakeTcp/RawTcpSocket.cs` 已移除本轮临时加入的 `M5_FAKETCP_DEBUG` / `M5_FAKETCP_NO_BPF` 诊断代码；E1 上运行的自环通过二进制是加回 IP_HDRINCL 修复后的发布版本（sha256 见 evidence README）。

