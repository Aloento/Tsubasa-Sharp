# TsubasaSharp.Carrier

This module owns carrier selection. `AutoWire` is the pure decision state machine; `CarrierCoordinator` is the stateful runtime that feeds it measurements, executes its actions and publishes observable state. Only two carriers exist: `Udp` and `FakeTcp` (fake-TCP). There is no fallback to real TCP/TLS.

> Scope: library slice with deterministic tests. It does not include the real data-plane adapters, CLI/Session wiring, platform detection, or a real-network G8 acceptance run.

## Public surface

- `AutoWire`, `AutoWireInput`, `AutoWireAction`, `AutoWireSnapshot` — unchanged pure selector and its upstream oracle vectors.
- `CarrierKind` (`Udp`, `FakeTcp`) and `CarrierSelectionMode` (`Udp`, `FakeTcp`, `Auto`).
- Ports (interfaces to implement when wiring the data plane):
  - `ICarrierSignalSource`: `SampleAsync(CarrierSampleRequest, ct)`, `StartProbeAsync(CarrierKind, ct)`, `StopProbeAsync(CarrierKind, ct)`.
  - `ICarrierSwitchExecutor`: `SwitchAsync(CarrierKind target, ct)` (idempotent; on throw the old carrier is assumed still active).
  - `ICarrierStatePublisher`: `PublishAsync(CarrierSnapshot, ct)` (called with `CancellationToken.None`).
- `CarrierCoordinatorOptions`: `Mode` (default `Auto`), `FakeTcpSupported` (default `true`; the caller must supply the real platform/privilege capability), `TimeProvider` (default `TimeProvider.System`).
- `CarrierCoordinator`: constructor `(ICarrierSignalSource, ICarrierSwitchExecutor, ICarrierStatePublisher? publisher = null, CarrierCoordinatorOptions? options = null)`, `TickInterval` (2 s), `Snapshot`, events `Changed`/`DecisionMade`, and `StartAsync` / `RunAsync` / `StopAsync` / `TickAsync` / `DisposeAsync`.
- `CarrierSnapshot`: revision, stage, mode, capability flag, `ActiveCarrier`, `TargetCarrier`, `BlockReason`/`BlockDetail` (populated only while `Stage == Blocked`), `LastMeasurement`, `LastDecision`, `LastError`, `TickCount`, `UpdatedAt`, `IsBlocked`.
- `CarrierStage`: `Stopped`, `Starting`, `Steady`, `Probing`, `Trial`, `Confirm`, `Switching`, `Blocked`, `Stopping`.
- `CarrierBlockReason`: `None`, `FakeTcpUnsupported`, `ConfiguredCarrierUnavailable`, `AllCarriersUnavailable`, `SwitchFailed`, `RollbackFailed`, `InitialSwitchFailed`, `PortFailure`.
- `CarrierDecisionKind`: `None`, `Start`, `Keep`, `Probe`, `Switch`, `Rollback`, `Block`, `Recover`, `Stop`; `CarrierDecision` adds a lifetime-monotonic `Sequence`, virtual-clock `Timestamp`, `From`, `To` and human-readable `Reason`.

Every snapshot is an immutable record. `Revision` strictly increases per publish (including across Stop/restart on the same coordinator) and `UpdatedAt` comes from the injected `TimeProvider`. `Changed` fires for every snapshot, `DecisionMade` fires once when a decision newer than the last raised one is published. Both run outside internal locks; handler and publisher exceptions are swallowed so observers cannot change decisions.

## Modes

| Mode | Start | Steady behaviour | Failure behaviour |
|---|---|---|---|
| `Udp` | switch executor to UDP, then `Steady` | keeps delivering UDP even when `Lossy`; no probing/switching | `Silent` -> `Blocked(ConfiguredCarrierUnavailable)`; while blocked each tick samples UDP with `Recovery=true`; reachable -> switch to UDP -> `Steady` |
| `FakeTcp` | switch to fake-TCP (if unsupported: `Blocked(FakeTcpUnsupported)` without calling the executor or timer work) | same fixed behaviour on fake-TCP | same as above on fake-TCP; an unsupported fixed-fake mode stays `Blocked` and does not sample or switch |
| `Auto` | switch to UDP, then `Steady` | runs `AutoWire` below | blocks fail-closed, then recovery-samples UDP and fake-TCP alternately |

When `FakeTcpSupported == false`, auto mode stays on UDP: when `AutoWire` asks for a probe it never enters public `Probing`, never calls `StartProbeAsync`, never reports a probe decision and keeps UDP through loss. Silent UDP then enters `Blocked(AllCarriersUnavailable)`; recovery only samples UDP.

## Runtime state machine

`TickInterval` is 2 seconds, matching `AutoWire.TickNanoseconds`. `StartAsync`/`RunAsync` create one `TimeProvider` timer and a single-reader bounded tick channel; a slow tick coalesces pending timer signals instead of queueing unbounded ticks. `TickAsync(ct)` performs one nominal tick manually, serialized on the same gate as the timer loop, and is valid only while running (otherwise `InvalidOperationException`).

### AutoWire rules (unchanged constants/rules)

`TrialTicks=4`, `ConfirmTicks=2`, `HistoryTicks=64`, `ProbeTicks=2`, `FirstWaitTicks=5`, `MaxWaitTicks=320`. The first tick after a move/failure/start is *fresh*: it is not counted and not appended to history. `Rest=N` means the next N ticks are skipped (decrement then check).

1. **Lossy UDP -> probe**: once the last four carrying UDP ticks show loss, `StartProbe` for fake-TCP; `Probe` stage. Probe up on the next tick -> `Switch` to fake-TCP and `Trial` (a fresh tick, then four better ticks; `IsBetter` is the unchanged `AutoWireMath` rule on delivered bytes and RTT).
2. **Probe never comes up**: after `ProbeTicks` the probe is stopped, a `Keep` decision is emitted, and backoff is `Rest=Wait`, `Wait=min(2*Wait, 320)`, starting at 5 and doubling.
3. **Trial succeeds** (four better ticks): switch back to the kept (UDP) carrier and enter `Confirm`. The first fresh tick is ignored; a not-worse confirmation tick -> `Keep` and `Steady`, restarting the 320-tick rest; two worse counted ticks -> switch to the trial carrier, `Steady`, `Rest=320`, history taken from the trial ticks.
4. **Trial does not improve**: switch back to the kept carrier immediately, `Steady`, `Rest=320` (one long cooldown, not exponential), with a `Switch` decision whose reason says the trial did not improve.
5. **Silent current carrier**: with `Silent=true` in auto, a probe starts at once (or, if the previous probe had already established that the alternative was unavailable, the coordinator blocks instead of ping-ponging — see extensions). `ProbeUp` while the current carrier is silent switches immediately to the alternative and starts a 5-tick rest and 10-tick next wait, with empty history. A healthy fake-TCP carrier with rest 0 and four carrying ticks starts a trial on UDP again; if UDP is still silent the trial fails on its first counted tick and returns to fake-TCP with the 320-tick rest.
6. **Health of both carriers** is tracked from samples: `Available` when non-silent, `Unavailable` when silent (a probe that reports up marks the candidate available for that tick). This health is used only by the rollback and silent-switch guards; AutoWire itself still drives normal decisions.

### Coordinator extensions and their rationale

These are the only runtime rules added on top of `AutoWire`; none changes the upstream thresholds.

- **Silent-switch guard**: when `AutoWire`'s dead path asks to switch while the current sample is `Silent` *and* the target's last health is `Unavailable`, the executor is not called. The selector is rolled back via `SwitchFailed()` and the coordinator enters `Blocked(AllCarriersUnavailable)` with a detail containing `refusing switch`. Without this guard the dead path would bounce between two silent carriers every tick.
- **Switch failure and rollback**: a `Switch` action first publishes `Switching` (old active, new target), stops any open probe, then awaits the executor. If `SwitchAsync` throws (other than cancellation) the selector is rolled back with `SwitchFailed()`, the target is marked `Unavailable`, and `LastError` is set. If the previous carrier was last measured `Available`, the coordinator publishes another `Switching` snapshot targeting the previous carrier, calls `SwitchAsync(previous)` explicitly, and on success ends `Steady` with `LastDecision = Rollback (From=failed target, To=previous)`; the AutoWire failure backoff applies (5 ticks for a failed trial, rising wait). If the previous carrier is not `Available` -> `Blocked(SwitchFailed)`. If the explicit rollback switch also throws -> `Blocked(RollbackFailed)`. No success is ever published for a failed switch.
- **Initial start failures**: an unsupported fixed fake-TCP start -> `Blocked(FakeTcpUnsupported)` with no executor call; a throwing initial switch -> `Blocked(InitialSwitchFailed)` with `LastError`. `StartAsync` returns normally in both cases; the loop is running and recovery sampling may leave Blocked.
- **Blocked / fail-closed**: while `Blocked`, `ActiveCarrier` and `TargetCarrier` are null and traffic must be refused. Each tick samples one recovery candidate with `CarrierSampleRequest(candidate, ProbeCarrier: null, Recovery: true)`. Auto mode alternates fake-TCP and UDP, always starting with UDP after entering Blocked; fixed modes sample only their configured carrier. A non-silent sample -> publish `Switching (Active=null, Target=candidate)` -> `SwitchAsync(candidate)` -> on success `Steady`, `Recover` decision, `BlockReason=None`, `BlockDetail=null`, `LastError=null`, and a **fresh `AutoWire`** seeded on the recovered carrier with zeroed delivered accumulator (no stale pre-outage history). A silent sample stays Blocked. A failed recovery switch stays Blocked, marks the candidate unavailable, sets `LastError`, appends `; recovery switch to <candidate> failed: <message>` to `BlockDetail` and keeps the existing block reason (or uses `SwitchFailed` if none).
- **Probe timeout on a silent current carrier**: instead of silently backing off while dead, the coordinator enters `Blocked(AllCarriersUnavailable)` with detail `... probe did not come up`.
- **Port failures**: sample exceptions in a normal tick enter `Blocked(PortFailure)` with detail `sampling <carrier> failed: <message>` (a recovery-sample exception keeps Blocked and records `LastError`, not an exception escape). Probe start/stop failures are recorded in `LastError` and treated as an unavailable candidate; probe stop failures never abort a switch or shutdown. Unexpected tick exceptions enter `Blocked(PortFailure)` if the lifecycle is still running.

### Lifecycle

- **StartAsync**: idempotent while running (no reset, no publish, no extra switch/timer); concurrent callers serialize on a lifecycle gate and share the one start. An already-cancelled token throws before doing anything. Cancellation while the initial switch is in flight aborts to `Stopped` (publishes a `Stopped` snapshot, disposes any timer) and rethrows; a later `StartAsync` is allowed. Unsupported/executor failures are reported in the snapshot, not as exceptions.
- **RunAsync**: starts if needed, then joins the loop. Multiple callers share the same run. Cancellation requests a graceful stop (same as `StopAsync`), waits for cleanup and completes normally with no `OperationCanceledException`; an already-cancelled token returns without starting. Cancellation during startup aborts startup and returns normally. On normal `StopAsync` the loop completes and `RunAsync` returns normally too.
- **StopAsync**: idempotent and safe before start, while starting, while Blocked and after disposal; concurrent callers share one shutdown and one `Stopping` + one `Stopped` snapshot. The token passed to `StopAsync` cancels only that caller's wait (`OperationCanceledException` for that caller); cleanup continues in the background and later callers wait for it. Stop disposes the timer, completes the tick channel, cancels and drains the loop, waits for an in-flight serialized tick, publishes `Stopping` (active/target cleared), stops any open probe best-effort with `CancellationToken.None`, then publishes `Stopped` with `LastDecision=Stop (From=previous active)`.
- **DisposeAsync**: first call stops the coordinator and disposes its run CTS; later calls are no-ops. After disposal `StartAsync`, `RunAsync` and `TickAsync` throw `ObjectDisposedException`, while `StopAsync` and `DisposeAsync` remain safe.
- **TickAsync**: one manual tick, throws `InvalidOperationException` unless the lifecycle is `Running`. If it is in flight when `StopAsync` is called, shutdown cancels the run token and waits for the tick; the tick ends without publishing a switch result.

## Measurement contract

`CarrierSampleRequest` tells the signal source what the tick is about: the active carrier (or recovery candidate), and whether a probe is open (`ProbeCarrier`) or this is a Blocked recovery sample (`Recovery`). `CarrierSample` returns the delta of application-delivered bytes for that carrier since its previous sample, path RTT in nanoseconds (0 = unmeasured), and the flags:

- `Lossy`: recent loss was observed while traffic still gets through. Lossy UDP is what triggers probing in auto; in fixed UDP it is simply kept.
- `Silent`: data sent to the server was not answered (blackholed / full block). This is the signal for fail-closed; zero delivered bytes alone with `Silent=false` is not treated as a block.
- `ProbeUp`: only meaningful while `ProbeCarrier` is non-null; whether the candidate's reachability probe is connected. When `Recovery=true`, only `Silent=false` is used (candidate reachable again).

Each tick is a nominal 2-second window; the coordinator accumulates `DeliveredBytesDelta` and passes `ElapsedNanoseconds=0` to `AutoWire` (nominal cadence), so adapters should report the delta since the previous sample for that carrier and keep the tick cadence. `LastMeasurement` is the raw observation of the tick (`Carrier`, bytes delta, RTT, flags, and `ProbeUp` for the requested probe).

## Wiring the later data plane

1. **Capability**: decide `FakeTcpSupported` from the real platform/privilege check (do not default to `true` in production wiring when fake-TCP cannot run) and pick `CarrierSelectionMode` from configuration.
2. **Signal source adapter** (`ICarrierSignalSource`): track per-carrier application-delivered byte counters and RTT samples between ticks; detect liveness (answered vs unanswered) to set `Silent`; detect lossy-but-delivering to set `Lossy`; expose the fake-TCP probe state for `ProbeCarrier` ticks; `StartProbeAsync`/`StopProbeAsync` drive that probe only. No carrier switching happens here. Honor the cancellation token.
3. **Switch executor adapter** (`ICarrierSwitchExecutor`): make the requested carrier the one carrying traffic. It must be idempotent and must do all real socket/fake-TCP setup/teardown. On failure leave the previous carrier active and throw; the coordinator will call `SwitchAsync(previous)` for an explicit rollback when that carrier was measured available. While `Snapshot.Stage == Blocked`, the data plane must fail closed (reject/queue per product policy; never send on a carrier that is not the published `ActiveCarrier`).
4. **Publisher/CLI adapter** (`ICarrierStatePublisher` and/or `Changed`/`DecisionMade`): render `Snapshot` (active, target, stage, block reason/detail, last measurement, last decision, last error, revision/timestamp) in status/doctor/UI; forward `DecisionMade` to event logs/telemetry. Publishers are awaited but failures and slow/synchronous re-entrant calls should be avoided; they cannot alter decisions.
5. **Ownership**: one coordinator per data-plane instance. `await coordinator.StartAsync(ct)` at startup or `await coordinator.RunAsync(shutdownToken)`; on shutdown `await coordinator.StopAsync()` (or cancel the `RunAsync` token) and `await coordinator.DisposeAsync()`. Keep `CancellationTokenSource` ownership with the host.

## Deterministic tests

`tests/TsubasaSharp.Carrier.Tests` keeps the 45 upstream AutoWire vector/unit tests and adds coordinator tests using only a virtual `TimeProvider` and fake signal source / switch executor / state publisher (`CarrierRuntimeTestSupport.cs`):

- `CarrierCoordinatorAutoTests`: lossy UDP probe -> trial -> confirm -> accept; probe failure backoff (5 then 10 ticks); trial not better -> UDP with 320-tick cooldown; confirm passes -> keep UDP; silent UDP immediate switch; healthy fake-TCP periodic UDP trial and return; both silent -> Blocked -> recovery sampling (UDP and fake-TCP); silent-switch guard; switch failure rollback to UDP (and backoff); switch failure without usable current -> Blocked -> recover; initial switch failure -> Blocked -> recover; rollback failure -> Blocked -> recover; recovery switch failure stays Blocked; unsupported fake-TCP never probes and blocks on silent UDP; sampling port failure; event ordering/isolation.
- `CarrierCoordinatorFixedModeTests`: fixed UDP and fixed fake-TCP keep lossy traffic, block on silence and recover; fixed fake-TCP unsupported starts Blocked without executor calls and stays there.
- `CarrierCoordinatorLifecycleTests`: Stop before start is a no-op; concurrent StartAsync shares one initial switch and later StartAsync is idempotent; pre-cancelled and in-flight-cancelled StartAsync; RunAsync cancellation/join/startup-cancel; concurrent StopAsync and later StopAsync idempotency; StopAsync token cancels only the caller wait; TickAsync before start/after stop; concurrent manual ticks serialize; virtual 2-second timer cadence and timestamps; restart after stop is a fresh window with monotonic revisions; DisposeAsync idempotency and ObjectDisposedException; throwing Changed/DecisionMade handlers and publisher isolation.

Run: `~/.dotnet/dotnet.exe test tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj -c Release` (from the repository root).
