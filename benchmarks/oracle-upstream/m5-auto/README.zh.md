# M5 auto：上游 Go oracle 与向量生成

本目录是 M5 auto slice 的**测试期 oracle**，不是 C# 产品代码的依赖。oracle 测试声明 `package relay`，在固定上游提交的临时副本中直接调用真实的 `autoWire` 状态机，记录确定性输入序列的 action、完整标量状态以及关键历史快照；C# 测试再逐操作回放并对拍，避免用 C# 实现自己验证自己。

## 固定版本与来源

- 上游仓库：`C:/CaChe/tsubasa-ref`（只读参考，脚本只读取它）。
- 上游提交：`808c8d6b231d4e1fc29f75843717d72ce63227ff`。
- 上游语义文件：`relay/autowire.go`。仓库内没有复制上游实现；只保留本目录的 Go **测试** oracle 源。
- 生成器源：`benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go`。
- C# 期望向量：`tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json`。

## 可重跑命令

在仓库根运行（PowerShell 7）：

```powershell
# 重新生成临时上游副本、运行 oracle，并更新标准向量文件
pwsh -NoProfile -File benchmarks/oracle-upstream/m5-auto/run-oracle.ps1

# 只重新生成并与已有标准向量比较 SHA-256；不一致则失败，不覆盖文件
pwsh -NoProfile -File benchmarks/oracle-upstream/m5-auto/run-oracle.ps1 -Check

# 保留 benchmarks/tmp/tsubasa-oracle-m5-auto 供查看（默认成功后删除）
pwsh -NoProfile -File benchmarks/oracle-upstream/m5-auto/run-oracle.ps1 -KeepWorkDir
```

脚本只用 `git archive` 在 `benchmarks/tmp/tsubasa-oracle-m5-auto`（gitignored）解出固定提交；不写 `C:/CaChe/tsubasa-ref`。因为本机 Go 1.27.1 低于上游 `go.mod` 声明的 1.27.3，脚本**只在临时副本**内执行 `go mod edit -go <本机版本>` 并设置 `GOTOOLCHAIN=local`，然后拷贝 oracle 测试到临时 `relay/` 并运行：

```powershell
go test ./relay -run TestGenerateM5AutoVectors -count=1 -v
```

oracle 通过环境变量 `M5_AUTO_VECTORS_OUT` 接收输出 JSON 路径。脚本先写到临时副本，成功后才复制到 `tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json`。未设置该环境变量直接运行 Go 测试时，生成测试会 skip，不会修改仓库文件。

可用参数：`-WorkDir` 必须位于 `benchmarks/tmp/` 之下（脚本会安全重建该临时目录）；`-OutFile` 的相对路径相对于仓库根；`-UpstreamRef` 可指向另一个具有同一固定提交的上游 git 目录。

## 当前向量摘要（2026-12-24 本地运行）

- schema：`1`。
- 场景：`23` 个；总操作：`973` 个（`step` 与 `switchFailed`）。
- 数学比较向量：span `6`，better `14`，worse `12`，carrying `9`。
- 文件 SHA-256：`A92A3F868CFF04779F36F4F469980B57B600326669FA93B70234EF03EA9D7BD3`。
- 文件大小：`1,007,649` 字节。

## 场景覆盖

- 稳态静默 UDP、64 tick 历史窗口与 fresh tick 排除。
- UDP lossy 触发 probe、2 tick probe 超时、wait 从 5 指数翻倍到 320、精确 rest 边界。
- probe 成功（第一或第二 tick 的 `probeUp`）进入 trial；trial 四个更好 tick 胜出，任一不更好 tick 立刻回退到 kept wire 并设置 320 rest。
- confirm 两个 counted tick 的保留/回落：首 tick 不 worse 立即结束；持续 worse 到第二个 tick 才切到 trial wire；trial 观察与确认窗口。
- silent 立即切换（UDP→probe；fake→UDP）、probeUp 在 dead+silent 下直接切换、dead 非 silent 时 ProbeUp 被 StopProbe 优先、silent probe 超时不退避。
- `SwitchFailed()` 在 trial 开始、confirm 回程、confirm 接受及稳态下的回滚状态与 wait/rest 保留。
- 耗时缩放（1s 加倍、4s 减半、1.5s 截断、0 不缩放）与 RTT 内部波动带（105..130ms，25ms spread，80ms 边界与 79,999,999ns 内侧）。
- trial 失败的 320 tick 边界、dead→fake→自动 UDP trial/confirm、累计字节计数器的 uint64 回绕。
- 每个场景每个操作都比对 expected action（`switchFailed` 为 null）和完整标量状态；非空 `past`/`tried` 数组再逐项比对字节与 RTT。

## 设计说明与限制

Go oracle 是测试专用源，不会被打包进 C# 业务库，也不应接到 CLI/网络。向量是固定场景的回归/行为证据，不等于对所有输入的形式化证明；参数与边界仍由 C# 单元测试与 oracle 共同交叉覆盖。

重新生成后，C# 测试的 envelope 测试会校验提交、常量、场景/操作和数学向量计数；若只改 JSON 未同步 oracle/测试，测试会失败。
