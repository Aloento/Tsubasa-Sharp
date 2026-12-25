package relay

// Oracle-only generator for tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json.
// This file lives outside the repository copy of upstream. To regenerate:
//   1. Extract a pristine upstream checkout at commit
//      808c8d6b231d4e1fc29f75843717d72ce63227ff into a gitignored temp directory
//      (for example benchmarks/tmp/tsubasa-oracle-autowire).
//   2. Copy this file to <temp>/relay/autowire_oracle_test.go.
//   3. From <temp>, run:
//        AUTOWIRE_VECTORS_OUT=<repo>/tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json \
//          go test ./relay -run TestGenerateAutowireVectors -count=1 -v
//      If the local Go toolchain is older than the temp copy's go.mod directive,
//      run `go mod edit -go=<local version>` and set GOTOOLCHAIN=local in the TEMP copy only.
// The script run-oracle.ps1 next to this file performs these steps.
// No upstream source is copied into the repository. Expected values are produced by
// calling the real upstream autoWire.step / switchFailed / span / better / worse / carrying.

import (
	"encoding/json"
	"fmt"
	"math"
	"os"
	"path/filepath"
	"testing"
	"time"
)

const autoUpstreamCommit = "808c8d6b231d4e1fc29f75843717d72ce63227ff"

type tick struct {
	Bytes uint64 `json:"bytes"`
	Rtt   int64  `json:"rtt"`
}

type input struct {
	Bytes   uint64 `json:"bytes"`
	Took    int64  `json:"took"`
	Rtt     int64  `json:"rtt"`
	Lossy   bool   `json:"lossy"`
	Silent  bool   `json:"silent"`
	ProbeUp bool   `json:"probeUp"`
}

type state struct {
	Fake       bool     `json:"fake"`
	Phase      string   `json:"phase"`
	Age        int      `json:"age"`
	Dead       bool     `json:"dead"`
	Wait       int      `json:"wait"`
	Rest       int      `json:"rest"`
	Last       uint64   `json:"last"`
	Counted    bool     `json:"counted"`
	PastCount  int      `json:"pastCount"`
	TriedCount int      `json:"triedCount"`
	Past       []tick `json:"past,omitempty"`
	Tried      []tick `json:"tried,omitempty"`
}

type expectation struct {
	Action *string `json:"action"`
	State  state `json:"state"`
}

type operation struct {
	Kind     string        `json:"kind"`
	Input    *input      `json:"input,omitempty"`
	Expected expectation `json:"expected"`
}

type scenario struct {
	Name        string        `json:"name"`
	Description string        `json:"description"`
	Operations  []operation `json:"operations"`
}

type spanVector struct {
	Name  string   `json:"name"`
	Ticks []tick `json:"ticks"`
	Lo    tick   `json:"lo"`
	Hi    tick   `json:"hi"`
}

type compareVector struct {
	Name      string `json:"name"`
	Candidate tick `json:"candidate"`
	Lo        tick `json:"lo"`
	Hi        tick `json:"hi"`
	Expected  bool   `json:"expected"`
}

type carryingVector struct {
	Name     string   `json:"name"`
	Ticks    []tick `json:"ticks"`
	Expected bool     `json:"expected"`
}

type mathVectors struct {
	Span     []spanVector     `json:"span"`
	Better   []compareVector  `json:"better"`
	Worse    []compareVector  `json:"worse"`
	Carrying []carryingVector `json:"carrying"`
}

type constants struct {
	TickNanoseconds int64 `json:"tickNanoseconds"`
	TrialTicks      int   `json:"trialTicks"`
	ConfirmTicks    int   `json:"confirmTicks"`
	HistoryTicks    int   `json:"historyTicks"`
	ProbeTicks      int   `json:"probeTicks"`
	FirstWaitTicks  int   `json:"firstWaitTicks"`
	MaxWaitTicks    int   `json:"maxWaitTicks"`
}

type vectorFile struct {
	Schema         int           `json:"schema"`
	Description    string        `json:"description"`
	UpstreamModule string        `json:"upstreamModule"`
	UpstreamCommit string        `json:"upstreamCommit"`
	Generator      string        `json:"generator"`
	Constants      constants   `json:"constants"`
	Scenarios      []scenario  `json:"scenarios"`
	Math           mathVectors `json:"math"`
}

func actionName(a autoAct) string {
	switch a {
	case actNone:
		return "none"
	case actStartProbe:
		return "startProbe"
	case actStopProbe:
		return "stopProbe"
	case actToFakeTCP:
		return "toFakeTcp"
	case actToUDP:
		return "toUdp"
	default:
		return fmt.Sprintf("unknown-%d", int(a))
	}
}

func phaseName(p autoPhase) string {
	switch p {
	case autoSteady:
		return "steady"
	case autoProbing:
		return "probing"
	case autoTrial:
		return "trial"
	case autoConfirm:
		return "confirm"
	default:
		return fmt.Sprintf("unknown-%d", int(p))
	}
}

func tickJSON(t autoTick) tick { return tick{Bytes: t.bytes, Rtt: int64(t.rtt)} }

func ticksJSON(ts []autoTick) []tick {
	out := make([]tick, 0, len(ts))
	for _, t := range ts {
		out = append(out, tickJSON(t))
	}
	return out
}

func snapshot(a *autoWire, full bool) state {
	s := state{
		Fake:       a.fake,
		Phase:      phaseName(a.phase),
		Age:        a.age,
		Dead:       a.dead,
		Wait:       a.wait,
		Rest:       a.rest,
		Last:       a.last,
		Counted:    a.counted,
		PastCount:  len(a.past),
		TriedCount: len(a.tried),
	}
	if full {
		s.Past = ticksJSON(a.past)
		s.Tried = ticksJSON(a.tried)
	}
	return s
}

func must(got, want autoAct, at string) {
	if got != want {
		panic(fmt.Sprintf("%s: got action %s, want %s", at, actionName(got), actionName(want)))
	}
}

type inSpec struct {
	Delta       uint64
	Took        time.Duration
	Rtt         time.Duration
	Lossy       bool
	Silent      bool
	ProbeUp     bool
	FullHistory bool
}

type driver struct {
	aw       *autoWire
	scenario scenario
	bytes    uint64
}

func newDriver(name, description string) *driver {
	return &driver{
		aw:       newAutoWire(),
		scenario: scenario{Name: name, Description: description, Operations: make([]operation, 0)},
	}
}

func (d *driver) emit(in autoIn, full bool) autoAct {
	act := d.aw.step(in)
	action := actionName(act)
	d.scenario.Operations = append(d.scenario.Operations, operation{
		Kind: "step",
		Input: &input{
			Bytes: in.bytes, Took: int64(in.took), Rtt: int64(in.rtt),
			Lossy: in.lossy, Silent: in.silent, ProbeUp: in.probeUp,
		},
		Expected: expectation{
			Action: &action,
			State:  snapshot(d.aw, full || act != actNone),
		},
	})
	return act
}

func (d *driver) do(spec inSpec) autoAct {
	d.bytes += spec.Delta
	return d.emit(autoIn{
		bytes: d.bytes, took: spec.Took, rtt: spec.Rtt,
		lossy: spec.Lossy, silent: spec.Silent, probeUp: spec.ProbeUp,
	}, spec.FullHistory)
}

func (d *driver) fail(full bool) {
	d.aw.switchFailed()
	d.scenario.Operations = append(d.scenario.Operations, operation{
		Kind: "switchFailed",
		Expected: expectation{
			Action: nil,
			State:  snapshot(d.aw, full),
		},
	})
}

const rtt = 20 * time.Millisecond

func warmup(d *driver, n int) {
	for i := 0; i < n; i++ {
		must(d.do(inSpec{Delta: 1000, Rtt: rtt}), actNone, "warmup steady")
	}
}

func primeLossTrial(d *driver) {
	warmup(d, 5)
	lossy := inSpec{Delta: 1000, Rtt: rtt, Lossy: true}
	must(d.do(lossy), actStartProbe, "lossy warmup triggers probe")
	lossy.ProbeUp = true
	must(d.do(lossy), actToFakeTCP, "probeUp starts trial")
}

func scenarioSteady() scenario {
	d := newDriver(
		"steady-udp-keeps-history-of-64-ticks",
		"70 quiet, carrying UDP ticks produce no actions; the first is fresh and the history keeps only the last 64 differences.",
	)
	for i := 0; i < 70; i++ {
		must(d.do(inSpec{
			Delta: 1000, Rtt: time.Duration(20+i) * time.Millisecond, FullHistory: true,
		}), actNone, "steady quiet tick")
	}
	return d.scenario
}

func scenarioProbeBackoff() scenario {
	d := newDriver(
		"udp-loss-probe-timeout-backoff-doubles-to-320",
		"Seven two-tick probe failures double the failed-look wait 5,10,20,40,80,160,320 and cap it at 320; the next look starts on the rest's last countdown tick.",
	)
	warmup(d, 5)
	look := inSpec{Delta: 1000, Rtt: rtt, Lossy: true}
	must(d.do(look), actStartProbe, "first look")
	for round := 0; round < 7; round++ {
		if round > 0 {
			steps := 0
			for {
				act := d.do(look)
				steps++
				if act == actStartProbe {
					break
				}
				if act != actNone || steps > 320 {
					panic(fmt.Sprintf("probe look round %d: unexpected action %s at step %d", round, actionName(act), steps))
				}
			}
			want := 5 << (round - 1)
			if steps != want {
				panic(fmt.Sprintf("probe look round %d: started after %d steps, want %d", round, steps, want))
			}
		}
		must(d.do(look), actNone, "probe first tick")
		must(d.do(look), actStopProbe, "probe second tick timeout")
	}
	must(d.do(look), actNone, "first rest tick after 320 cap")
	return d.scenario
}

func scenarioTrialWinsConfirmAccepts() scenario {
	d := newDriver(
		"udp-loss-probe-success-trial-wins-and-confirm-accepts",
		"Probe success starts a 4-tick trial on fake-TCP; four ticks beyond the byte spread win, and two worse ticks after returning to UDP confirm the switch to fake-TCP.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 10 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "fourth better trial tick")
	must(d.do(inSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	must(d.do(inSpec{Delta: 500, Rtt: 20 * time.Millisecond, FullHistory: true}), actNone, "first worse confirm tick")
	must(d.do(inSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actToFakeTCP, "second worse confirm tick")
	must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "fresh tick on accepted wire")
	return d.scenario
}

func scenarioProbeUpOnSecondTick() scenario {
	d := newDriver(
		"probe-up-on-second-probe-tick-still-begins-trial",
		"The second probe tick succeeds even though it also reaches autoProbe: probeUp is checked before the timeout.",
	)
	warmup(d, 5)
	look := inSpec{Delta: 1000, Rtt: rtt, Lossy: true}
	must(d.do(look), actStartProbe, "look begins")
	must(d.do(look), actNone, "first probe tick without probeUp")
	look.ProbeUp = true
	must(d.do(look), actToFakeTCP, "second probe tick with probeUp")
	must(d.do(inSpec{Delta: 1000, Rtt: 10 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "trial better tick")
	}
	must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	return d.scenario
}

func scenarioTrialFirstNotBetter() scenario {
	d := newDriver(
		"trial-first-not-better-returns-and-backs-off",
		"The first counted trial tick that is not better ends the trial immediately: back to UDP, clear tried, rest 320 ticks, leave wait unchanged.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, FullHistory: true}), actToUDP, "trial first tick not better")
	return d.scenario
}

func scenarioTrialLosesMidway() scenario {
	d := newDriver(
		"trial-loses-midway-on-not-better",
		"Two better trial ticks are followed by a tick inside the history span; the trial aborts, clears tried, and returns to UDP with rest 320.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 2; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, FullHistory: true}), actToUDP, "midway trial failure")
	return d.scenario
}

func scenarioConfirmRejectsFirst() scenario {
	d := newDriver(
		"trial-wins-confirm-rejects-on-first-counted-tick",
		"After four better trial ticks and the fresh tick back on UDP, the first counted kept-wire tick that is not worse ends confirm immediately, leaving the session on UDP with rest 320.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	must(d.do(inSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	must(d.do(inSpec{Delta: 5000, Rtt: 20 * time.Millisecond, FullHistory: true}), actNone, "kept tick not worse")
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "first blocked tick after confirm rejection")
	return d.scenario
}

func scenarioConfirmRejectsSecond() scenario {
	d := newDriver(
		"trial-wins-confirm-rejects-on-second-counted-tick",
		"A first worse confirm tick waits; a second tick that is not worse ends confirm and keeps UDP.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	must(d.do(inSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	must(d.do(inSpec{Delta: 500, Rtt: 20 * time.Millisecond, FullHistory: true}), actNone, "confirm first tick worse")
	must(d.do(inSpec{Delta: 3001, Rtt: 10 * time.Millisecond, FullHistory: true}), actNone, "confirm second tick not worse")
	return d.scenario
}

func scenarioSilentImmediateSwitch() scenario {
	d := newDriver(
		"silent-udp-probe-up-switches-immediately-then-silent-fake-returns-to-udp",
		"Silence from UDP starts a probe; probeUp while still silent switches straight to fake-TCP in Steady with cleared history, rest 5, wait 10. Silence on fake-TCP immediately requests UDP.",
	)
	warmup(d, 5)
	silent := inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	must(d.do(silent), actStartProbe, "silent UDP starts probe")
	silent.ProbeUp = true
	must(d.do(silent), actToFakeTCP, "silent probe success switches immediately")
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh non-silent tick on fake")
	must(d.do(silent), actToUDP, "silent fake switches immediately")
	return d.scenario
}

func scenarioSilentProbeTimeoutAndCancel() scenario {
	d := newDriver(
		"silent-probe-timeout-retries-without-backoff-and-cancels-when-udp-answers",
		"A silent-origin probe timeout keeps wait/rest unchanged and retries immediately while silence remains. When UDP answers, stop-probe takes priority even if probeUp is set.",
	)
	silent := inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true, FullHistory: true}), actStartProbe, "silent starts probe")
	must(d.do(inSpec{Delta: 0, Rtt: 20 * time.Millisecond, Silent: true}), actNone, "silent probe first tick")
	must(d.do(inSpec{Delta: 0, Rtt: 20 * time.Millisecond, Silent: true}), actStopProbe, "silent probe timeout")
	must(d.do(silent), actStartProbe, "silent retries without backoff")
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, ProbeUp: true, FullHistory: true}), actStopProbe, "answering UDP cancels probe before probeUp is considered")
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "quiet UDP tick after cancellation")
	return d.scenario
}

func scenarioDeadSwitchFailed() scenario {
	d := newDriver(
		"silent-probe-switch-failure-stays-on-udp-with-cleared-history",
		"A failed immediate fake-TCP switch rolls fake/counted back, clears history, keeps rest 5/wait 10/dead, and a still-silent step probes again.",
	)
	warmup(d, 5)
	silent := inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	must(d.do(silent), actStartProbe, "silent starts probe")
	silent.ProbeUp = true
	must(d.do(silent), actToFakeTCP, "silent probe success")
	d.fail(true)
	must(d.do(silent), actStartProbe, "silence probes again after failed switch")
	return d.scenario
}

func scenarioSwitchFailedStartingTrial() scenario {
	d := newDriver(
		"switch-failed-when-starting-trial-doubles-probe-wait",
		"If the trial wire cannot be entered, phase Trial rolls back through nothing(false): past is kept, rest=wait=5, wait becomes 10, and the next look starts on the fifth following tick.",
	)
	primeLossTrial(d)
	d.fail(true)
	look := inSpec{Delta: 1000, Rtt: rtt, Lossy: true}
	for i := 0; i < 4; i++ {
		must(d.do(look), actNone, "blocked by failed-trial wait")
	}
	must(d.do(look), actStartProbe, "fifth tick after failed-trial wait")
	return d.scenario
}

func scenarioSwitchFailedReturningForConfirm() scenario {
	d := newDriver(
		"switch-failed-while-returning-to-confirm-stays-on-trial-wire",
		"When the switch back to the kept wire for confirm fails, fake rolls back to the trial wire, phase becomes Steady with empty history and rest unchanged at 0; five later carrying ticks auto-start UDP trial.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	d.fail(true)
	for i := 0; i < 4; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "rebuild history after confirm switch failure")
	}
	must(d.do(inSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actToUDP, "fifth tick auto-starts UDP trial from fake")
	return d.scenario
}

func scenarioSwitchFailedAccepting() scenario {
	d := newDriver(
		"switch-failed-when-accepting-trial-keeps-kept-wire-and-backoff",
		"If the final confirm switch fails, fake rolls back to the kept wire, history is cleared, rest remains 320, and wait is unchanged.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	must(d.do(inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	must(d.do(inSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	must(d.do(inSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actNone, "confirm first tick worse")
	must(d.do(inSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actToFakeTCP, "confirm accepts trial wire")
	d.fail(true)
	return d.scenario
}

func scenarioScaledAtOneSecond() scenario {
	d := newDriver(
		"trial-scaled-bytes-at-one-second-are-doubled",
		"A 1-second tick is normalized to the 2-second tick: raw 1000-byte differences become 2000 and are better than a 1000-byte history.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 1000, Took: time.Second, Rtt: 20 * time.Millisecond}), actNone, "scaled trial tick")
	}
	must(d.do(inSpec{Delta: 1000, Took: time.Second, Rtt: 20 * time.Millisecond}), actToUDP, "fourth scaled trial tick wins")
	return d.scenario
}

func scenarioScaledAtFourSeconds() scenario {
	d := newDriver(
		"trial-scaled-bytes-at-four-seconds-are-halved",
		"A 4-second tick is normalized to the 2-second tick: raw 2000-byte difference becomes 1000, equal to the history, so the trial fails immediately. Without normalization it would look better.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	must(d.do(inSpec{Delta: 2000, Took: 4 * time.Second, Rtt: 20 * time.Millisecond, FullHistory: true}), actToUDP, "scaled trial tick is not better")
	return d.scenario
}

func scenarioScaledTruncation() scenario {
	d := newDriver(
		"trial-scaled-bytes-truncate-to-whole-byte",
		"Raw delta 2 over 1.5 seconds scales to 2.666..., truncated to 2 like uint64(float64) in Go; a rounding implementation would see 3 and wrongly keep the trial.",
	)
	for i := 0; i < 5; i++ {
		must(d.do(inSpec{Delta: 2, Rtt: rtt}), actNone, "small-byte warmup")
	}
	look := inSpec{Delta: 2, Rtt: rtt, Lossy: true}
	must(d.do(look), actStartProbe, "small-byte lossy look")
	look.ProbeUp = true
	must(d.do(look), actToFakeTCP, "small-byte probe success")
	must(d.do(inSpec{Delta: 2, Rtt: rtt}), actNone, "small-byte fresh trial tick")
	must(d.do(inSpec{Delta: 2, Took: 1500 * time.Millisecond, Rtt: rtt, FullHistory: true}), actToUDP, "truncated scaled bytes are not better")
	return d.scenario
}

func scenarioNominalTookZero() scenario {
	d := newDriver(
		"trial-took-zero-uses-nominal-delta",
		"Took=0 is the nominal 2-second tick and leaves the byte difference unscaled; four raw 2000-byte ticks beat a 1000-byte history.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 2000, Rtt: 20 * time.Millisecond}), actNone, "nominal trial tick")
	}
	must(d.do(inSpec{Delta: 2000, Rtt: 20 * time.Millisecond}), actToUDP, "fourth nominal trial tick wins")
	return d.scenario
}

func primeRttBand(d *driver) {
	for i, rttMs := range []int64{100, 130, 110, 120, 105} {
		must(d.do(inSpec{Delta: 1000, Rtt: time.Duration(rttMs) * time.Millisecond}), actNone, fmt.Sprintf("rtt warmup %d", i))
	}
	look := inSpec{Delta: 1000, Rtt: 120 * time.Millisecond, Lossy: true}
	must(d.do(look), actStartProbe, "rtt look")
	look.ProbeUp = true
	must(d.do(look), actToFakeTCP, "rtt probe success")
}

func scenarioRttBoundaryFails() scenario {
	d := newDriver(
		"trial-rtt-boundary-exact-is-not-better",
		"Counted history RTTs span 105ms..130ms (25ms spread; the fresh first tick is excluded); candidate 80ms gives 80+25=105ms, exactly the least, which is not strictly shorter and fails the trial.",
	)
	primeRttBand(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 120 * time.Millisecond}), actNone, "fresh trial tick")
	must(d.do(inSpec{Delta: 1000, Rtt: 80 * time.Millisecond, FullHistory: true}), actToUDP, "rtt boundary not better")
	return d.scenario
}

func scenarioRttInsideBandWins() scenario {
	d := newDriver(
		"trial-rtt-one-nanosecond-outside-band-is-better",
		"The same 25ms RTT spread accepts 80ms minus 1ns because 79,999,999+25,000,000 < 105,000,000; four such ticks win the trial.",
	)
	primeRttBand(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 120 * time.Millisecond}), actNone, "fresh trial tick")
	inside := 80*time.Millisecond - 1
	for i := 0; i < 3; i++ {
		must(d.do(inSpec{Delta: 1000, Rtt: inside}), actNone, "rtt trial tick")
	}
	must(d.do(inSpec{Delta: 1000, Rtt: inside}), actToUDP, "fourth rtt trial tick wins")
	return d.scenario
}

func scenarioTrialBackoffBoundary() scenario {
	d := newDriver(
		"trial-failure-backoff-320-ticks-boundary",
		"After a failed trial sets rest=320, 319 lossy ticks are blocked and the 320th starts a new probe.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actToUDP, "trial failure sets 320 rest")
	look := inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Lossy: true}
	for i := 0; i < 319; i++ {
		must(d.do(look), actNone, "trial rest tick")
	}
	must(d.do(look), actStartProbe, "320th tick after trial failure starts probe")
	return d.scenario
}

func scenarioDeadThenAutoUdpTrial() scenario {
	d := newDriver(
		"dead-switch-to-fake-then-auto-udp-trial-and-confirm",
		"Silence + probeUp lands in Steady on fake-TCP with rest 5; five carrying ticks auto-start a UDP trial, four better UDP ticks trigger confirm back on fake, and two worse fake ticks accept UDP.",
	)
	silent := inSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	must(d.do(silent), actStartProbe, "silent starts probe")
	silent.ProbeUp = true
	must(d.do(silent), actToFakeTCP, "silent probe success switches to fake")
	normal := inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}
	for i := 0; i < 4; i++ {
		must(d.do(normal), actNone, "fake steady carrying tick")
	}
	must(d.do(normal), actToUDP, "fake auto-starts UDP trial on fifth carrying tick")
	must(d.do(normal), actNone, "fresh UDP trial tick")
	better := inSpec{Delta: 3000, Rtt: 10 * time.Millisecond}
	for i := 0; i < 3; i++ {
		must(d.do(better), actNone, "UDP trial better tick")
	}
	must(d.do(better), actToFakeTCP, "UDP trial reached confirm")
	must(d.do(inSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh fake confirm tick")
	must(d.do(inSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actNone, "fake confirm first worse tick")
	must(d.do(inSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actToUDP, "fake confirm accepts UDP")
	return d.scenario
}

func scenarioCounterResetWrap() scenario {
	d := newDriver(
		"cumulative-counter-reset-follows-uint64-wrap",
		"Upstream does not validate monotonicity: a reset from 8000 to 0 produces a huge uint64 delta, passes one trial tick, then zero deltas fail the trial. Preserved for exact parity; callers must supply monotonic counters.",
	)
	primeLossTrial(d)
	must(d.do(inSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	d.bytes = 0
	must(d.emit(autoIn{bytes: 0, rtt: 20 * time.Millisecond}, true), actNone, "counter reset wraps delta")
	must(d.emit(autoIn{bytes: 0, rtt: 20 * time.Millisecond}, true), actToUDP, "next zero delta fails trial")
	return d.scenario
}

func autoTick(b uint64, r int64) autoTick { return autoTick{bytes: b, rtt: time.Duration(r)} }

func mathVectorsAll() mathVectors {
	var m mathVectors

	spanCases := []struct {
		name  string
		ticks []autoTick
	}{
		{"single zero tick", []autoTick{autoTick(0, 0)}},
		{"single positive tick", []autoTick{autoTick(5, 7)}},
		{"bytes and rtt extremes may come from different ticks", []autoTick{autoTick(100, 0), autoTick(50, 30), autoTick(80, 10), autoTick(70, 0), autoTick(40, 20)}},
		{"all zero rtt leaves both rtt bounds zero", []autoTick{autoTick(10, 0), autoTick(20, 0), autoTick(5, 0)}},
		{"same bytes with varied positive rtt", []autoTick{autoTick(10, 10), autoTick(10, 40), autoTick(10, 20)}},
		{"negative and zero rtt are ignored as unmeasured", []autoTick{autoTick(10, -5), autoTick(20, 30), autoTick(15, 0)}},
	}
	for _, c := range spanCases {
		lo, hi := span(c.ticks)
		m.Span = append(m.Span, spanVector{Name: c.name, Ticks: ticksJSON(c.ticks), Lo: tickJSON(lo), Hi: tickJSON(hi)})
	}

	betterCases := []struct {
		name      string
		t, lo, hi autoTick
	}{
		{"bytes at threshold are not better", autoTick(1400, 130), autoTick(1000, 100), autoTick(1200, 130)},
		{"one byte over threshold is better", autoTick(1401, 130), autoTick(1000, 100), autoTick(1200, 130)},
		{"rtt at threshold is not better", autoTick(1000, 70), autoTick(1000, 100), autoTick(1200, 130)},
		{"one nanosecond outside rtt band is better", autoTick(1000, 69), autoTick(1000, 100), autoTick(1200, 130)},
		{"bytes below least are not better even with shorter rtt", autoTick(999, 1), autoTick(1000, 100), autoTick(1200, 130)},
		{"rtt criterion allows bytes above hi without clearing the byte threshold", autoTick(1201, 69), autoTick(1000, 100), autoTick(1200, 130)},
		{"zero candidate rtt never wins by rtt", autoTick(1000, 0), autoTick(1000, 100), autoTick(1200, 130)},
		{"zero history rtt disables rtt comparison", autoTick(150, 1), autoTick(100, 0), autoTick(200, 0)},
		{"bytes-only path works with zero history rtt", autoTick(301, 0), autoTick(100, 0), autoTick(200, 0)},
		{"zero rtt spread accepts one ns shorter", autoTick(1000, 99), autoTick(1000, 100), autoTick(1000, 100)},
		{"zero rtt spread rejects equal rtt", autoTick(1000, 100), autoTick(1000, 100), autoTick(1000, 100)},
		{"zero rtt spread accepts one byte more", autoTick(1001, 100), autoTick(1000, 100), autoTick(1000, 100)},
		{"uint64 byte threshold arithmetic wraps at max", autoTick(math.MaxUint64-31, 0), autoTick(10, 0), autoTick(math.MaxUint64-10, 0)},
		{"uint64 wrapped threshold plus one is better", autoTick(math.MaxUint64-30, 0), autoTick(10, 0), autoTick(math.MaxUint64-10, 0)},
	}
	for _, c := range betterCases {
		m.Better = append(m.Better, compareVector{
			Name: c.name, Candidate: tickJSON(c.t), Lo: tickJSON(c.lo), Hi: tickJSON(c.hi), Expected: better(c.t, c.lo, c.hi),
		})
	}

	worseCases := []struct {
		name      string
		t, lo, hi autoTick
	}{
		{"bytes below least are worse", autoTick(999, 0), autoTick(1000, 100), autoTick(1200, 130)},
		{"bytes equal least are not worse", autoTick(1000, 0), autoTick(1000, 100), autoTick(1200, 130)},
		{"bytes at most with one ns longer rtt are worse", autoTick(1200, 131), autoTick(1000, 100), autoTick(1200, 130)},
		{"equal longest rtt is not worse", autoTick(1200, 130), autoTick(1000, 100), autoTick(1200, 130)},
		{"bytes between least and most with longer rtt are worse", autoTick(1100, 131), autoTick(1000, 100), autoTick(1200, 130)},
		{"bytes above most are not worse regardless of rtt", autoTick(1201, 999), autoTick(1000, 100), autoTick(1200, 130)},
		{"zero candidate rtt never makes a tick worse", autoTick(1100, 0), autoTick(1000, 100), autoTick(1200, 130)},
		{"zero history rtt disables rtt worse test", autoTick(150, 1), autoTick(100, 0), autoTick(200, 0)},
		{"bytes below least still worse with zero history rtt", autoTick(99, 0), autoTick(100, 0), autoTick(200, 0)},
		{"zero rtt spread accepts longer rtt", autoTick(1000, 101), autoTick(1000, 100), autoTick(1000, 100)},
		{"zero rtt spread rejects equal rtt", autoTick(1000, 100), autoTick(1000, 100), autoTick(1000, 100)},
		{"equal bytes with longer rtt are worse when bytes span is zero", autoTick(1000, 131), autoTick(1000, 100), autoTick(1000, 130)},
	}
	for _, c := range worseCases {
		m.Worse = append(m.Worse, compareVector{
			Name: c.name, Candidate: tickJSON(c.t), Lo: tickJSON(c.lo), Hi: tickJSON(c.hi), Expected: worse(c.t, c.lo, c.hi),
		})
	}

	carryingCases := []struct {
		name  string
		ticks []autoTick
	}{
		{"empty", []autoTick{}},
		{"one tick", []autoTick{autoTick(100, 0)}},
		{"three ticks", []autoTick{autoTick(100, 0), autoTick(100, 0), autoTick(100, 0)}},
		{"four carried ticks", []autoTick{autoTick(100, 0), autoTick(100, 0), autoTick(100, 0), autoTick(100, 0)}},
		{"older zero outside last four is ignored", []autoTick{autoTick(0, 0), autoTick(100, 0), autoTick(100, 0), autoTick(100, 0), autoTick(100, 0)}},
		{"zero on fourth tick fails", []autoTick{autoTick(100, 0), autoTick(100, 0), autoTick(100, 0), autoTick(0, 0)}},
		{"zero inside last four fails", []autoTick{autoTick(100, 0), autoTick(100, 0), autoTick(0, 0), autoTick(100, 0), autoTick(100, 0)}},
		{"leading zeros before four positive ticks are ignored", []autoTick{autoTick(0, 0), autoTick(0, 0), autoTick(100, 0), autoTick(100, 0), autoTick(100, 0), autoTick(100, 0)}},
		{"last four with a zero fail", []autoTick{autoTick(100, 0), autoTick(100, 0), autoTick(100, 0), autoTick(0, 0), autoTick(0, 0), autoTick(0, 0), autoTick(0, 0), autoTick(100, 0)}},
	}
	for _, c := range carryingCases {
		m.Carrying = append(m.Carrying, carryingVector{Name: c.name, Ticks: ticksJSON(c.ticks), Expected: carrying(c.ticks)})
	}

	return m
}

func TestGenerateAutowireVectors(t *testing.T) {
	outPath := os.Getenv("AUTOWIRE_VECTORS_OUT")
	if outPath == "" {
		t.Skip("set AUTOWIRE_VECTORS_OUT to write autowire-upstream-vectors.json")
	}

	scenarios := []scenario{
		scenarioSteady(),
		scenarioProbeBackoff(),
		scenarioTrialWinsConfirmAccepts(),
		scenarioProbeUpOnSecondTick(),
		scenarioTrialFirstNotBetter(),
		scenarioTrialLosesMidway(),
		scenarioConfirmRejectsFirst(),
		scenarioConfirmRejectsSecond(),
		scenarioSilentImmediateSwitch(),
		scenarioSilentProbeTimeoutAndCancel(),
		scenarioDeadSwitchFailed(),
		scenarioSwitchFailedStartingTrial(),
		scenarioSwitchFailedReturningForConfirm(),
		scenarioSwitchFailedAccepting(),
		scenarioScaledAtOneSecond(),
		scenarioScaledAtFourSeconds(),
		scenarioScaledTruncation(),
		scenarioNominalTookZero(),
		scenarioRttBoundaryFails(),
		scenarioRttInsideBandWins(),
		scenarioTrialBackoffBoundary(),
		scenarioDeadThenAutoUdpTrial(),
		scenarioCounterResetWrap(),
	}
	seen := make(map[string]bool, len(scenarios))
	operations := 0
	for _, s := range scenarios {
		if s.Name == "" || len(s.Operations) == 0 {
			t.Fatalf("empty scenario %q", s.Name)
		}
		if seen[s.Name] {
			t.Fatalf("duplicate scenario %q", s.Name)
		}
		seen[s.Name] = true
		operations += len(s.Operations)
	}

	m := mathVectorsAll()
	if len(m.Span) == 0 || len(m.Better) == 0 || len(m.Worse) == 0 || len(m.Carrying) == 0 {
		t.Fatal("math vectors must not be empty")
	}

	file := vectorFile{
		Schema:         1,
		Description:    "Deterministic action, state, history, and comparison vectors produced by the pinned upstream Go auto-wire state machine.",
		UpstreamModule: "github.com/AFK-in-RL/tsubasa",
		UpstreamCommit: autoUpstreamCommit,
		Generator:      "benchmarks/oracle-upstream/autowire/autowire_oracle_test.go",
		Constants: constants{
			TickNanoseconds: int64(autoEvery),
			TrialTicks:      autoTicks,
			ConfirmTicks:    autoBack,
			HistoryTicks:    autoPast,
			ProbeTicks:      autoProbe,
			FirstWaitTicks:  autoFirst,
			MaxWaitTicks:    autoMost * autoFirst,
		},
		Scenarios: scenarios,
		Math:      m,
	}

	data, err := json.MarshalIndent(file, "", "  ")
	if err != nil {
		t.Fatal(err)
	}
	data = append(data, '\n')
	if err := os.MkdirAll(filepath.Dir(outPath), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(outPath, data, 0o644); err != nil {
		t.Fatal(err)
	}
	t.Logf("wrote %s: scenarios=%d operations=%d span=%d better=%d worse=%d carrying=%d",
		outPath, len(scenarios), operations, len(m.Span), len(m.Better), len(m.Worse), len(m.Carrying))
}
