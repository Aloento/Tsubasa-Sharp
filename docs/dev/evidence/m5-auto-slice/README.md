# M5 auto slice 证据摘要

- 日期：2026-12-24（本地）。
- 上游固定参考：`C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`，`relay/autowire.go`（只读）。
- 范围：纯托管确定性库、C# 测试、测试期 Go oracle 与向量、中文规范、证据。**未宣称 G8 通过，未做 CLI/网络/真实载体切换集成。**

## 最终验证结果

| 检查 | 命令 | 结果 | 日志 |
|---|---|---|---|
| C# 单元测试 + oracle 回放 | `dotnet test tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj -c Release --nologo --logger "console;verbosity=normal"` | **45 通过，0 失败，0 跳过**；0.6504 秒 | `dotnet-test-release.log` |
| 库 Release 构建 | `dotnet build src/TsubasaSharp.Carrier/TsubasaSharp.Carrier.csproj -c Release --nologo` | **0 警告，0 错误** | `dotnet-build-library-release.log` |
| 上游 oracle 与逐文件对拍 | `dotnet test` 内 `Oracle_EveryScenarioOperationMatchesActionAndFullState`、4 个数学测试、envelope 测试 | **23 场景 / 973 操作** 全部动作+完整标量状态匹配；41 个数学向量（span 6、better 14、worse 12、carrying 9）匹配 | `dotnet-test-release.log` |
| oracle 重新生成漂移检查 | `pwsh -NoProfile -File benchmarks/oracle-upstream/m5-auto/run-oracle.ps1 -Check` | **PASS**；临时副本中 `go test ./relay -run TestGenerateM5AutoVectors -count=1 -v` 通过；重新生成 SHA-256 与已有向量一致 | `oracle-regenerate-check.log` |
| 范围检查 | `git status --short --untracked-files=all -- <授权路径>` | 仅授权范围内新增文件；无 commit/push；临时目录成功清理（`Test-Path` 为 False）；仓库授权范围内无上游 `autowire.go` 拷贝 | `git-status-scope-all.txt`、`git-status-scope.txt` |

向量文件 `tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json`：

- 大小：`1,007,649` 字节。
- SHA-256：`A92A3F868CFF04779F36F4F469980B57B600326669FA93B70234EF03EA9D7BD3`。
- 生成器：`benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go`，在固定上游临时副本中以 `package relay` 调用真实 `autoWire`。只保留 oracle 测试源，不复制上游业务实现进仓库。

最终测试输出的关键统计（完整日志见链接）：`测试总数: 45 / 通过数: 45 / 失败: 0 / 跳过: 0`；构建为 `0 个警告 / 0 个错误`。

## 交付文件清单

### 库 `src/TsubasaSharp.Carrier/`

- [TsubasaSharp.Carrier.csproj](../../../../src/TsubasaSharp.Carrier/TsubasaSharp.Carrier.csproj)
- [AutoWire.cs](../../../../src/TsubasaSharp.Carrier/AutoWire.cs)：状态机 `Step` / `SwitchFailed` / `CaptureSnapshot`、常量、固定容量历史数组。
- [AutoWireAction.cs](../../../../src/TsubasaSharp.Carrier/AutoWireAction.cs)：动作与 Phase 枚举。
- [AutoWireInput.cs](../../../../src/TsubasaSharp.Carrier/AutoWireInput.cs)：`AutoTick`、`AutoWireInput`、`Tick` 便捷构造。
- [AutoWireMath.cs](../../../../src/TsubasaSharp.Carrier/AutoWireMath.cs)：内部 `Span`、`IsBetter`、`IsWorse`、`IsCarrying`，显式 `unchecked` 保留 Go 整数回绕。
- [AutoWireSnapshot.cs](../../../../src/TsubasaSharp.Carrier/AutoWireSnapshot.cs)：不可变诊断快照（数组为副本）。

### 测试与向量 `tests/TsubasaSharp.Carrier.Tests/`

- [TsubasaSharp.Carrier.Tests.csproj](../../../../tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj)
- [AutoWireTests.cs](../../../../tests/TsubasaSharp.Carrier.Tests/AutoWireTests.cs)：稳态、历史窗口/回绕、UDP lossy、退避/边界、probe/trial/confirm、silent 优先、耗时缩放、波动带、SwitchFailed 等状态机测试。
- [AutoWireMathTests.cs](../../../../tests/TsubasaSharp.Carrier.Tests/AutoWireMathTests.cs)：内部数学判定直接边界测试。
- [OracleVectorTests.cs](../../../../tests/TsubasaSharp.Carrier.Tests/OracleVectorTests.cs)：JSON envelope pin、全部 973 操作回放、非空 past/tried 逐项比较、41 个数学向量比较。
- [autowire-upstream-vectors.json](../../../../tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json)：上游生成的动作/状态/数学期望向量。

### Oracle `benchmarks/oracle-upstream/m5-auto/`

- [autowire_oracle_test.go](../../../../benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go)：`package relay` 的测试期 oracle 生成器（23 场景）。
- [run-oracle.ps1](../../../../benchmarks/oracle-upstream/m5-auto/run-oracle.ps1)：从只读上游按固定提交 `git archive` 到 gitignored 临时目录、临时修正 Go 版本、运行完整 `relay` 包生成器、hash 校验/更新。
- [README.zh.md](../../../../benchmarks/oracle-upstream/m5-auto/README.zh.md)：oracle 来源、场景说明、重跑命令与参数。

### 规范与证据

- [m5-auto-slice-zh.md](../../specs/m5-auto-slice-zh.md)：中文规范，逐项标注【上游行为观察】/【本切片】，含 Step 精确顺序、各 Phase 转移、wait/rest 边界、Span/Better/Worse/Carrying、边界与测试映射、限制与后续集成。
- 本目录日志：`dotnet-test-release.log`、`dotnet-build-library-release.log`、`oracle-regenerate-check.log`、`git-status-scope.txt`、`git-status-scope-all.txt`、`README.md`。

## 重跑方法

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
& "%USERPROFILE%/.dotnet/dotnet.exe" test tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj -c Release --nologo --logger "console;verbosity=normal"
pwsh -NoProfile -File benchmarks/oracle-upstream/m5-auto/run-oracle.ps1 -Check
```

默认 `run-oracle.ps1` 不带 `-Check` 时会重新生成并覆盖标准向量；`-Check` 只比较、不覆盖。脚本默认成功后清理 `benchmarks/tmp/tsubasa-oracle-m5-auto`，`-KeepWorkDir` 可保留。

## 限制（未做/后续）

- 不接 CLI、不执行真实网络或真实载体切换；不做指标采样与两端 server/agent 联调，不接 WARP/具体双载体栈。
- 上游本身没有 autowire 单元测试；本切片的 Go oracle 是测试专用、只在上游临时副本运行，仓库业务代码不依赖 Go，也不复制上游源码。
- 向量是有限确定性场景的回归证据，不是对所有可能输入的形式化证明；C# 45 个测试与 973 操作 oracle 对拍是当前完成度的验证边界。
- 不宣称 G8 通过；本切片交付时未改 `PLAN.md`、根 `README.md`、报告或根 props。最终由 lead 将 Carrier 项目、测试、向量/oracle 与证据提交为 `c507b8d` 并加入 `TsubasaSharp.slnx`。
