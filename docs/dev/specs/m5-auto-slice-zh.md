# M5 auto slice 规范：纯托管 deterministic 自动载体状态机

- 状态：本切片库级实现、单元测试与上游 oracle 对拍均已运行；**不代表 G8 通过，也不代表端到端自动载体切换已集成**。
- 上游参考（只读）：`C:/CaChe/tsubasa-ref`，提交 `808c8d6b231d4e1fc29f75843717d72ce63227ff`，语义文件 `relay/autowire.go`。
- 本切片库：`src/TsubasaSharp.Carrier/`；测试：`tests/TsubasaSharp.Carrier.Tests/`；oracle 源：`benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go`；向量：`tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json`。
- 证据目录：`docs/dev/evidence/m5-auto-slice/`。

## 标注约定与来源

- **【上游行为观察】**：由固定提交的上游 `relay/autowire.go` 逐行语义核对得到，并由临时副本中运行真实 `autoWire` 的 Go oracle 生成动作/状态向量复核。本文未复制上游源码进仓库，oracle 只在临时副本中调用上游实现。
- **【本切片】**：C# 的公开接口、文件划分、测试/证据组织，或本切片明确不做的集成范围。

除特别标为【本切片】外，下文状态机的参数、顺序、边界和比较规则都是【上游行为观察】。

## 1. 目标与确定性边界

【本切片】`TsubasaSharp.Carrier` 只提供一个由调用者推进的状态机库：

- 调用者每个 tick 输入累计应用交付字节、实际耗时、路径 RTT、lossy、silent、probeUp；库返回应执行的动作。
- 库没有网络、套接字、定时器、系统时钟、随机数、日志或后台任务；相同输入序列必然得到相同动作与状态。
- 是否真正切换载体由调用者执行；切换失败时调用者调用 `SwitchFailed()`。库不读取载体、不主动采样指标。
- 具体载体切换、指标采集、CLI/网络接线与两端 server 要求属于后续集成，见第 9 节。

## 2. 公开 API 与状态

【本切片】命名空间 `TsubasaSharp.Carrier`：

```csharp
public enum AutoWireAction { None = 0, StartProbe, StopProbe, ToFakeTcp, ToUdp }
public enum AutoWirePhase { Steady = 0, Probing, Trial, Confirm }

public readonly record struct AutoTick(ulong Bytes, long RttNanoseconds);

public readonly record struct AutoWireInput(
    ulong DeliveredBytes, long ElapsedNanoseconds, long RttNanoseconds,
    bool Lossy, bool Silent, bool ProbeUp)
{
    public static AutoWireInput Tick(ulong deliveredBytes, long rttNanoseconds = 0,
        bool lossy = false, bool silent = false, bool probeUp = false);
}

public readonly record struct AutoWireSnapshot(
    bool Fake, AutoWirePhase Phase, int Age, bool Dead, int Wait, int Rest,
    ulong Last, bool Counted, AutoTick[] Past, AutoTick[] Tried);

public sealed class AutoWire
{
    public const long TickNanoseconds = 2_000_000_000L;
    public const int TrialTicks = 4;
    public const int ConfirmTicks = 2;
    public const int HistoryTicks = 64;
    public const int ProbeTicks = 2;
    public const int FirstWaitTicks = 5;
    public const int MaxWaitTicks = 320;

    public AutoWire();
    public AutoWireAction Step(AutoWireInput input);
    public void SwitchFailed();
    public AutoWireSnapshot CaptureSnapshot();
}
```

`AutoWireInput.Tick(...)` 是 `ElapsedNanoseconds = 0`（名义 2 秒 tick、不缩放）的便捷构造。

| 输入 | 单位/含义 | 上游语义来源 |
|---|---|---|
| `DeliveredBytes` | 自开始以来应用通过隧道的双向**交付字节累计值**；不是线上包数或发送队列字节。 | 【上游行为观察】`autoIn.bytes` |
| `ElapsedNanoseconds` | 距离上一步的实际纳秒数；`0` 表示名义 2 秒 tick。`> 0` 时按 2 秒/实际耗时缩放本步字节；`<= 0` 不缩放。 | 【上游行为观察】`autoIn.took` |
| `RttNanoseconds` | 测量到的路径 RTT 纳秒；`0` 表示没有测量。Span/判定只采纳 `> 0` 的 RTT。 | 【上游行为观察】`autoIn.rtt` |
| `Lossy` | 该载体近期有丢包（任一方向）。 | 【上游行为观察】`autoIn.lossy` |
| `Silent` | 发给服务器的数据没有被应答（link.Silent）。 | 【上游行为观察】`autoIn.silent` |
| `ProbeUp` | 所请求的 fake-TCP probe 已连通。 | 【上游行为观察】`autoIn.probeUp` |

`Fake` 表示状态机认为当前会话在 fake-TCP；`false` 表示 UDP。动作含义：`None` 无动作；`StartProbe` 开始尝试建立 fake-TCP probe；`StopProbe` 停止 probe；`ToFakeTcp` / `ToUdp` 请求会话切到对应载体。`Step` 已更新内部状态并返回即将切换的目标；调用者必须在下一步前执行动作，失败则调用 `SwitchFailed()`。

初始状态【上游行为观察】：`Fake=false, Phase=Steady, Age=0, Dead=false, Wait=5, Rest=0, Last=0, Counted=false, Past=[], Tried=[]`。`CaptureSnapshot()` 返回内部数组的副本，仅用于诊断/测试；`Step` 与 `SwitchFailed` 的组合不是线程安全的，调用者须串行调用。

## 3. 常量、wait、rest 与 trial 长度

【上游行为观察】常量与语义：

| C# 常量 | 值 | 语义 |
|---|---:|---|
| `TickNanoseconds` | 2,000,000,000 ns | 2 秒名义 tick；`autoEvery` |
| `TrialTicks` | 4 | trial 需要连续 4 个 counted tick 都更好；也是进入 trial 前至少需有的 carrying 历史 tick 数 |
| `ConfirmTicks` | 2 | 回到 kept wire 后最多观察 2 个 counted tick（但首 tick 不 worse 立即结束） |
| `HistoryTicks` | 64 | `Past` 最多保留最近 64 个 counted tick |
| `ProbeTicks` | 2 | 进入 `Probing` 后给 fake-TCP probe 的 tick 数 |
| `FirstWaitTicks` | 5 | 初始 `Wait`，即 `1 + TrialTicks` |
| `MaxWaitTicks` | 320 | `64 * 5`；退避上限，也是 trial 结束后统一 `Rest` |

- `Wait` 只由 `Nothing(trial=false)` 更新：`Rest=Wait`，随后 `Wait=min(2*Wait, 320)`；初始 5，因此超时退避序列为 10、20、40、80、160、320、320…。
- `Rest` 在每次 `Step` 开头**先递减**（若大于 0），再做 Phase 的 guard。因此 `Rest=N` 时，后续第 1 至第 N-1 次 tick 被挡住，**第 N 次 tick 到达时 Rest 已为 0，可以启动 probe**。例如 `Rest=5`：4 次无动作，第 5 次可返回 `StartProbe`；`Rest=320`：319 次无动作，第 320 次可启动。
- `Nothing(trial=true)` 与 confirm 结束设置 `Rest=320`，但**不改变 `Wait`**；只有 probe 未进入 trial 的超时/失败才翻倍 `Wait`。
- `Nothing(...)` 在 `Dead=true` 时保持 `Rest` 与 `Wait` 不变。

## 4. 每个 Step 的处理顺序

【上游行为观察】下述顺序本身是语义的一部分，不能交换：

1. `fresh = !Counted`。任何 `Move()` 或 `SwitchFailed()` 都把 `Counted=false`，所以载体动作后的第一个 tick 是 fresh。
2. 计算原始观测：`delta = unchecked(input.DeliveredBytes - Last)`（uint64 模回绕），`Rtt = input.RttNanoseconds`。
3. 若 `ElapsedNanoseconds > 0`，则 `Bytes = unchecked((ulong)((double)delta * 2_000_000_000.0 / (double)ElapsedNanoseconds))`；按 2 秒名义 tick 缩放，向零截断取整，再按 uint64 转换。`Rtt` 不缩放。若 `ElapsedNanoseconds <= 0`，使用未缩放的 `delta`（`0` 即名义 2 秒）。
4. 用本步缩放后的 `tick` 更新 `Last = input.DeliveredBytes`、`Counted = true`。即使本步 fresh，也照常更新这两个值。
5. 若 `Rest > 0`，`Rest--`。
6. 若 `Phase != Trial` 且 `fresh == false`，将该 `tick` 追加到 `Past`；超过 64 时丢最旧，保留最近 64 个。**Confirm 的 counted tick 也会追加到 `Past`**；Trial 的 tick 从不进入 `Past`（只进入 `Tried`，且仅在 better 时）。
7. 按当前 `Phase` 执行第 5 节的分支。`Trial`/`Confirm` 的 fresh tick 在读取 span 之前直接返回 `None`；但第 2–6 步已经执行（Last/Counted/Rest 更新，且 fresh 不会追加 Past）。

【上游行为观察】首次调用 `Counted=false`，所以第一个 tick 必为 fresh，只建立累计字节基线，不进入历史。`DeliveredBytes` 回绕时差值按 64 位无符号回绕；Go oracle 与 C# 测试均覆盖该边界。

## 5. 各 Phase 的转移

### 5.1 Steady

【上游行为观察】精确判断顺序：

```text
if Silent == false:
    if Rest > 0 || (Fake == false && Lossy == false) || !Carrying(Past):
        return None
Dead = Silent
if Fake:
    return TryOtherWire()
Phase = Probing; Age = 0; return StartProbe
```

- `Carrying(Past)` 要求 `Past.Length >= 4` 且**最后 4 个** tick 的 `Bytes` 都非零（RTT 无关）。因此初始/零流量/最近 4 个 tick 有零字节时，非 silent 的 lossy 也不会启动 probe。
- 非 silent 的 UDP 必须同时满足 `Rest==0`、`Lossy==true`、`Carrying(Past)==true` 才启动 probe。非 silent 的 fake 稳态因 `(!Fake && !Lossy)` 为假，只需 `Rest==0` 且 carrying 即可开始尝试回 UDP（不要求 lossy）。
- `Silent==true` 在 Steady 直接跳过整个 guard 并把 `Dead=true`：UDP 会立即 `StartProbe`（不要求历史/不受 Rest 限制）；fake 会立即 `TryOtherWire()`。
- `Dead` 只在 Steady 的 guard 通过（或 silent 绕过 guard）后才赋为本步 `Silent`。离开 Probing、Trial、`SwitchFailed` 都不会清除它；`Dead=true` 时需要在后续 Steady 非 silent 且 guard 通过（例如 carrying 且 lossy、Rest=0）才会重新赋为 `false`。

### 5.2 Probing

【上游行为观察】顺序：

1. `Age++`。
2. 若 `Dead && !Silent`：`Phase=Steady`，立即返回 `StopProbe`，**不再看 ProbeUp**。
3. 否则若 `ProbeUp`：`return TryOtherWire()`。
4. 否则若 `Age >= 2`：`Nothing(trial=false)`，返回 `StopProbe`。
5. 否则返回 `None`。

说明：`StartProbe` 的当步把 `Age` 设为 0；之后的两次 tick 是 probe 观察窗口。第 2 个 tick 上 `ProbeUp` 与超时同时成立时，`ProbeUp` 先于 `Age >= 2` 检查。第 1 或第 2 个 tick 的 `ProbeUp` 都可进入 `TryOtherWire()`。`Dead && !Silent` 的优先分支使“死链恢复但 probeUp 同时到来”直接 `StopProbe`，不会进入 trial。

### 5.3 Trial

【上游行为观察】`Phase==Trial` 时：

1. 若本步 `fresh`：返回 `None`（不追加/读取 `Tried`）。
2. 取 `lo, hi = Span(Past)`；若 `!Better(tick, lo, hi)`：调用 `Nothing(trial=true)`，再 `Move()` 返回切换回 kept wire 的动作。
3. 否则把该 `tick` 追加到 `Tried`。
4. 若 `Tried.Length == 4`：设 `Phase=Confirm`、`Age=0`，并 `Move()` 返回**切回 kept wire** 的动作（此时尚未把 trial wire 当成新载体，接下来在 Confirm 再看 kept wire）。
5. 否则返回 `None`。

`Nothing(trial=true)` 把 `Phase=Steady`、清空 `Tried`；若 `Dead=false` 则 `Rest=320`（`Wait` 不变）；若 `Dead=true` 则 `Rest/Wait` 都不变。`Move()` 在 Trial 失败时把 `Fake` 从 trial wire 翻回 kept wire，`Counted=false`，返回 `ToUdp`（从 fake-TCP trial 回 UDP）或 `ToFakeTcp`（从 UDP trial 回 fake-TCP）。

### 5.4 Confirm

【上游行为观察】`Phase==Confirm` 时：

1. 若本步 `fresh`：返回 `None`（不计 Age；但第 4 节顶部的 Last/Counted/Rest 更新仍执行，且 fresh 不追加 Past）。
2. 取 `lo, hi = Span(Tried)`；计算 `worse = Worse(tick, lo, hi)`。
3. `Age++`。若 `worse && Age < 2`：返回 `None`（继续等第二个 counted tick）。
4. 否则设 `Phase=Steady`、`Rest=320`：
   - 若 `worse`：`Past = Tried`（四个 trial tick），清空 `Tried`，`Move()`（从 kept wire 切到 trial wire）并返回对应 `ToFakeTcp`/`ToUdp`。
   - 若 `!worse`：清空 `Tried`，`Fake` 不变，返回 `None`（继续留在 kept wire）。

重要边界：**首 counted tick 若 `!worse`，立即在第 3 步后进入结束分支，不会等待第二个 tick**（此时 `Age==1`）。若首 counted tick `worse`，才等待第二个 counted tick；第二 tick 可以 `!worse`（留在 kept wire），也可以 `worse`（切到 trial wire）。confirm 的 counted tick 已在第 6 步追加到 `Past`；若最终 `worse` 则 `Past` 被四个 `Tried` tick 覆盖，否则 `Past` 保留原历史加上 confirm 计数 tick。

### 5.5 动作辅助与 SwitchFailed

【上游行为观察】

| 辅助 | 行为 |
|---|---|
| `TryOtherWire()` | 置 `Phase=Trial`、清空 `Tried`；若 `Dead==true`，再置 `Phase=Steady`、清空 `Past`、`Rest=5`、`Wait=10`（不经过 Trial/Confirm，立即切换）；最后 `Move()`。**不修改 Age/Dead**。 |
| `Move()` | `Fake = !Fake`；`Counted=false`；返回 `Fake ? ToFakeTcp : ToUdp`。 |
| `Nothing(trial)` | `Phase=Steady`、清空 `Tried`；若 `Dead==true`：不改 `Rest/Wait`；否则 `trial==true` 时 `Rest=320`，`trial==false` 时 `Rest=Wait` 且 `Wait=min(2*Wait,320)`。 |
| `SwitchFailed()` | `Fake=!Fake`；`Counted=false`。若当前 `Phase==Trial`：调用 `Nothing(trial=false)` 后返回（不清空 `Past`，通常 `Rest=旧Wait`、`Wait` 翻倍，`Dead` 决定是否改）。否则：`Phase=Steady`、清空 `Past`、清空 `Tried`；`Rest/Wait/Dead/Age` 均不改。 |

`SwitchFailed()` 的场景含义：

- **Trial 起点切换失败**（probeUp 后尝试切到 trial wire 失败）：回滚到 kept wire，`Fake=false`，`Phase=Steady`，`Past` 保留，`Rest=旧 Wait` 且 `Wait` 翻倍（初始 wait 5 时得到 `Rest=5, Wait=10`）。
- **Trial 胜出返回 kept wire 时切换失败**（Confirm 阶段）：实际仍在 trial wire，`Fake=true`，`Phase=Steady`，`Past`/`Tried` 清空，`Rest/Wait` 保持（通常 0/5）。
- **Confirm 决定 `worse` 接受 trial wire 时切换失败**：回滚到 kept wire，`Fake=false`，`Phase=Steady`，`Past`/`Tried` 清空，`Rest=320` 与 `Wait` 保持。
- **Steady 中切换失败**：`Fake` 翻转，`Phase=Steady`，`Past`/`Tried` 清空，`Rest/Wait` 保持。

## 6. 数学判定（Span / Better / Worse / Carrying）

【上游行为观察】`AutoWireMath` 为本库 internal 实现，精确规则如下：

```text
Span(ts):
    lo.bytes = min(ts[i].bytes); hi.bytes = max(ts[i].bytes)
    lo.rtt = smallest rtt > 0，若无则为 0
    hi.rtt = largest  rtt > 0，若无则为 0

Better(t, lo, hi) :=
    t.bytes > hi.bytes + (hi.bytes - lo.bytes)             // uint64 回绕
    OR (t.bytes >= lo.bytes && t.rtt > 0 && lo.rtt > 0
        && t.rtt + (hi.rtt - lo.rtt) < lo.rtt)             // long 回绕

Worse(t, lo, hi) :=
    t.bytes < lo.bytes
    OR (t.bytes <= hi.bytes && t.rtt > 0 && hi.rtt > 0 && t.rtt > hi.rtt)

Carrying(past) := past.length >= 4 && 最后 4 个 tick 的 bytes 全部 != 0
```

- 字节和 RTT 的加法/减法在 C# 中显式 `unchecked`，保留 upstream Go 的无符号/有符号整数回绕行为；普通输入不会触及回绕。
- `Span` 忽略 `rtt <= 0` 的 tick；bytes 的最小/最大覆盖所有 tick。空集合调用 `Span` 会抛 `InvalidOperationException`；正常可达状态进入 Trial/Confirm 时 `Past`/`Tried` 非空（Trial 至少由 carrying 的 `Past` 启动，Confirm 由恰好 4 个 `Tried` 启动）。
- `Better` 的两个分支为 OR：字节分支不要求 RTT；RTT 分支要求候选字节不少于历史最小字节，且只有正 RTT 参与。两个阈值都包含“内部波动幅度”：字节要超过 `hi.bytes + (hi-lo)`，RTT 要在最正值基础上减去 `hi.rtt-lo.rtt` 后仍严格小于 `lo.rtt`。
- `Worse` 只用于 Confirm：`bytes < lo.bytes` 直接 worse；或候选字节不超过历史最大字节，同时正 RTT 严格高于历史最大正 RTT。RTT 等于 `hi.rtt` 不算 worse；没有正 RTT 基线不算 RTT worse。
- 边界样例（均有单元测试/oracle 向量）：bytes span `[1000,1200]` 时 `1400` 不更好、`1401` 更好；RTT span `[100ms,130ms]`（spread 30ms）时 `69ms` 更好、`70ms` 不更好；`80ms - 1ns` 在 `[105ms,130ms]`（spread 25ms）下严格优于 `105ms`；`999 bytes` 对 `lo=1000` 是 worse，`1201 bytes` 即使 RTT 很高也不 worse（超出字节上界）。

## 7. 必须保留的边界与测试对应

【上游行为观察】下列边界均由 C# 单元测试直接覆盖，并由 oracle 序列向量独立复核：

| 边界/场景 | 行为 | C# 测试（`AutoWireTests`） |
|---|---|---|
| 稳态无动作 | quiet carrying UDP 不产生动作，历史封顶 64 | `Steady_QuietCarryingUdp_DoesNothing` |
| fresh/历史窗口 | 首个 tick 不入历史；保留最近 64 个 counted tick | `History_FirstTickIsFreshAndWindowKeepsLast64CountedTicks` |
| 累计计数器回绕 | uint64 差值回绕 | `History_CumulativeCounterWrap_UsesUncheckedUint64Delta` |
| UDP lossy 触发 probe | 需要至少 4 个 carrying tick | `Steady_NeedsFourCarryingTicks_ThenLossyStartsProbe` |
| carrying 零字节 | 最近 4 个 tick 含 0 则阻塞 lossy 触发 | `Steady_ZeroInLastFourTicks_BlocksLossyProbe` |
| probe 失败退避 | wait 5→10→20→40→80→160→320，精确 rest 边界 | `ProbeTimeout_InitialWaitFiveThenDoublesAndCapsAt320` |
| Trial 失败后 rest | rest=320，第 320 个后续 tick 可启动 probe；wait 不变 | `TrialFailure_Rest320BoundaryAllowsProbeOn320thFollowingTick` |
| 第二 probe tick 成功 | age==2 时 ProbeUp 优先于超时进入 trial | `ProbeUp_OnSecondProbeTickAtTimeoutEdge_StartsTrial` |
| Trial 首 tick 不更好 | 立即回 kept wire，rest=320 | `Trial_FirstNotBetterTick_ReturnsToKeptWireAndSetsMaxRest` |
| Trial 四 tick 胜出 | 第 4 个更好 tick 切回 kept wire 并进入 Confirm | `Trial_FourBetterTicks_StartsConfirmAndMovesBackToKeptWire` |
| Trial 中途失败 | 任一后续不更好 tick 立即回退 | `Trial_NotBetterAfterPartialRun_ReturnsImmediately` |
| 内部波动带（字节） | 1400/1401 边界取决于 hi−lo | `Trial_BytesThresholdUsesHistorySpreadNotOnlyWorstValue` |
| 内部波动带（RTT） | 105..130ms 的 25ms spread，80ms 边界与 1ns 内侧 | `Trial_RttThresholdUsesHistorySpreadAndNanoseconds` |
| trial 时间缩放 | 1s×2、4s÷2、1.5s 截断 2666、elapsed=0 不缩放 | `Trial_ElapsedDurationScalesDeliveredBytesToTwoSeconds` |
| 缩放用于失败判定 | 4s 缩放后为 1000，不大于历史阈值导致失败 | `Trial_FourSecondElapsedHalvesByteCountAndCanFail` |
| Confirm 回落 | kept wire 首 tick worse 等待，第二 tick still worse 切到 trial wire | `Confirm_KeptWireWorse_WaitsOnFirstTickAndFallsBackToTrialWireOnSecond` |
| Confirm 立即保持 | 首 counted tick 不 worse 立即稳态（Age=1），留在 kept wire | `Confirm_FirstCountedTickNotWorse_FinalizesKeptWireImmediately` |
| Confirm 恢复 | 首 tick worse、第二 tick 不 worse 则留 kept wire | `Confirm_FirstCountedWorseThenRecoveredOnSecond_KeepsKeptWire` |
| Silent 立即切换 | UDP silent 启动 probe；第二 tick silent+probeUp 直接切 fake（无 trial） | `Silent_UdpStartsProbeAndSecondTickProbeUpSwitchesImmediately` |
| Silent fake 立即回落 | fake 稳态 silent 直接 TryOtherWire 到 UDP，不受 Rest 阻挡 | `Silent_FakeSteady_FallsBackToUdpImmediately` |
| Silent 优先 StopProbe | dead 且非 silent 时 ProbeUp 被 StopProbe 分支压过 | `Silent_WhileDeadButNotSilent_ProbeUpLosesToStopProbe` |
| Silent 超时 | dead 期间不翻倍 wait，不设置 rest | `Silent_ProbeTimeout_RetriesWithoutBackoff` |
| SwitchFailed：Trial 起点 | 回滚 UDP，保留 Past，rest=5、wait=10 | `SwitchFailed_StartingTrial_RollsBackToUdpAndDoublesWait` |
| SwitchFailed：Confirm 回程 | 实际留在 trial wire，清历史，rest/wait 保持 | `SwitchFailed_ConfirmReturn_StaysOnTrialWireAndClearsHistory` |
| SwitchFailed：接受时失败 | 实际留 kept wire，清历史，rest=320 保持 | `SwitchFailed_AcceptingTrial_KeepsKeptWireAndPreservesRest` |
| SwitchFailed：稳态 | fake 翻转，清历史，rest/wait 保持 | `SwitchFailed_InSteady_ClearsHistoryWithoutChangingRestOrWait` |

`AutoWireMathTests` 另外直接覆盖 `Span` 空集异常/负 RTT 过滤、`Better` 字节与 RTT 严格不等式、`Worse` 正 RTT 前提与字节带边界、`Carrying` 的末四个非零字节规则。

## 8. 上游 oracle、测试与复现证据

【本切片】Go oracle 测试源在 `benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go`，以 `package relay` 在上游固定提交的临时副本中编译执行；它直接调用临时副本的真实 `autoWire`，不使用 C# 实现。仓库内没有复制上游 `autowire.go` 源码。

当前生成结果（2026-12-24 本地运行）：

- 场景 **23** 个、操作 **973** 个；数学向量 41 个（span 6、better 14、worse 12、carrying 9）。
- 向量文件 `tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json`，1,007,649 字节，SHA-256 `A92A3F868CFF04779F36F4F469980B57B600326669FA93B70234EF03EA9D7BD3`。
- 使用独立临时副本完整 `go test ./relay -run TestGenerateM5AutoVectors -count=1 -v`：PASS，hash 与逐文件测试结果一致。
- `pwsh -NoProfile -File benchmarks/oracle-upstream/m5-auto/run-oracle.ps1 -Check`：重新生成后向量 SHA-256 与仓库向量完全一致。
- C# `dotnet test tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj -c Release --nologo`：**45 通过、0 失败、0 跳过**。其中 `Oracle_EveryScenarioOperationMatchesActionAndFullState` 逐步比对全部 973 个操作的动作、标量状态及非空历史数组；四个 oracle 数学测试比对 41 个向量；envelope 测试 pin 上游提交、常量、场景/操作/数学向量计数。
- 测试项目与库以 Release 直接构建测试，0 警告/错误；未修改解决方案或根目录 props。

复现：

```powershell
# 重新生成并验证 oracle（-Check 不覆盖现有向量；脚本默认清理临时副本）
pwsh -NoProfile -File benchmarks/oracle-upstream/m5-auto/run-oracle.ps1 -Check

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
& "%USERPROFILE%/.dotnet/dotnet.exe" test tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj -c Release --nologo
```

详细命令、临时副本 Go 版本处理（上游 `go.mod` 为 1.27.3、本机 Go 1.27.1，只在临时副本 `go mod edit -go 1.27.1` 且 `GOTOOLCHAIN=local`）与场景表见 `benchmarks/oracle-upstream/m5-auto/README.zh.md`。

## 9. 本切片的限制与后续集成

【本切片】以下工作**没有做**，不要将本切片解释为最终端到端功能或 G8 通过：

- 不接 CLI，不触发真实网络请求；不实现真正的 fake-TCP/UDP 载体切换。`ToFakeTcp`/`ToUdp` 只是状态机动作，调用者仍需完成切换与失败回报。
- 不实现指标采样：调用者仍需正确提供每个 tick 的应用交付字节累计值、RTT、lossy、silent、probeUp 和实际耗时。实际采样窗口、统计来源、探测超时、丢包判定与 link.Silent 生成都不在此库。
- 不包含两端 server/agent 的配套要求：真实 probe 建立、fake-TCP 会话迁移、UDP 恢复、持久状态与服务端握手等仍需后续联调与验收。
- 不接 WARP 或其它具体双载体/路由栈，不做生产并发、重连、指标导出或性能/内存基准。状态机实例由调用者串行驱动。
- 不修改 `PLAN.md`、根 `README.md`、报告、`.slnx`、根目录 props；新 csproj 可按第 8 节路径直接测试。是否纳入解决方案由总负责人决定。
- oracle 场景是固定的确定性回归/行为证据，并非对所有输入的形式化证明；上游本身未提供 autowire 单元测试，本切片的 oracle 测试源只存在于临时副本与测试基准目录，不属于产品代码。
