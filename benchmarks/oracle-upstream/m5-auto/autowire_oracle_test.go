package relay

// Oracle-only generator for tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json.
// This file lives outside the repository copy of upstream. To regenerate:
//   1. Extract a pristine upstream checkout at commit
//      808c8d6b231d4e1fc29f75843717d72ce63227ff into a gitignored temp directory
//      (for example benchmarks/tmp/tsubasa-oracle-m5-auto).
//   2. Copy this file to <temp>/relay/autowire_oracle_test.go.
//   3. From <temp>, run:
//        M5_AUTO_VECTORS_OUT=<repo>/tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json \
//          go test ./relay -run TestGenerateM5AutoVectors -count=1 -v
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

const m5AutoUpstreamCommit = "808c8d6b231d4e1fc29f75843717d72ce63227ff"

type m5Tick struct {
	Bytes uint64 `json:"bytes"`
	Rtt   int64  `json:"rtt"`
}

type m5Input struct {
	Bytes   uint64 `json:"bytes"`
	Took    int64  `json:"took"`
	Rtt     int64  `json:"rtt"`
	Lossy   bool   `json:"lossy"`
	Silent  bool   `json:"silent"`
	ProbeUp bool   `json:"probeUp"`
}

type m5State struct {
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
	Past       []m5Tick `json:"past,omitempty"`
	Tried      []m5Tick `json:"tried,omitempty"`
}

type m5Expectation struct {
	Action *string `json:"action"`
	State  m5State `json:"state"`
}

type m5Operation struct {
	Kind     string        `json:"kind"`
	Input    *m5Input      `json:"input,omitempty"`
	Expected m5Expectation `json:"expected"`
}

type m5Scenario struct {
	Name        string        `json:"name"`
	Description string        `json:"description"`
	Operations  []m5Operation `json:"operations"`
}

type m5SpanVector struct {
	Name  string   `json:"name"`
	Ticks []m5Tick `json:"ticks"`
	Lo    m5Tick   `json:"lo"`
	Hi    m5Tick   `json:"hi"`
}

type m5CompareVector struct {
	Name      string `json:"name"`
	Candidate m5Tick `json:"candidate"`
	Lo        m5Tick `json:"lo"`
	Hi        m5Tick `json:"hi"`
	Expected  bool   `json:"expected"`
}

type m5CarryingVector struct {
	Name     string   `json:"name"`
	Ticks    []m5Tick `json:"ticks"`
	Expected bool     `json:"expected"`
}

type m5MathVectors struct {
	Span     []m5SpanVector     `json:"span"`
	Better   []m5CompareVector  `json:"better"`
	Worse    []m5CompareVector  `json:"worse"`
	Carrying []m5CarryingVector `json:"carrying"`
}

type m5Constants struct {
	TickNanoseconds int64 `json:"tickNanoseconds"`
	TrialTicks      int   `json:"trialTicks"`
	ConfirmTicks    int   `json:"confirmTicks"`
	HistoryTicks    int   `json:"historyTicks"`
	ProbeTicks      int   `json:"probeTicks"`
	FirstWaitTicks  int   `json:"firstWaitTicks"`
	MaxWaitTicks    int   `json:"maxWaitTicks"`
}

type m5VectorFile struct {
	Schema         int           `json:"schema"`
	Description    string        `json:"description"`
	UpstreamModule string        `json:"upstreamModule"`
	UpstreamCommit string        `json:"upstreamCommit"`
	Generator      string        `json:"generator"`
	Constants      m5Constants   `json:"constants"`
	Scenarios      []m5Scenario  `json:"scenarios"`
	Math           m5MathVectors `json:"math"`
}

func m5ActionName(a autoAct) string {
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

func m5PhaseName(p autoPhase) string {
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

func m5TickJSON(t autoTick) m5Tick { return m5Tick{Bytes: t.bytes, Rtt: int64(t.rtt)} }

func m5TicksJSON(ts []autoTick) []m5Tick {
	out := make([]m5Tick, 0, len(ts))
	for _, t := range ts {
		out = append(out, m5TickJSON(t))
	}
	return out
}

func m5Snapshot(a *autoWire, full bool) m5State {
	s := m5State{
		Fake:       a.fake,
		Phase:      m5PhaseName(a.phase),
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
		s.Past = m5TicksJSON(a.past)
		s.Tried = m5TicksJSON(a.tried)
	}
	return s
}

func m5Must(got, want autoAct, at string) {
	if got != want {
		panic(fmt.Sprintf("%s: got action %s, want %s", at, m5ActionName(got), m5ActionName(want)))
	}
}

type m5InSpec struct {
	Delta       uint64
	Took        time.Duration
	Rtt         time.Duration
	Lossy       bool
	Silent      bool
	ProbeUp     bool
	FullHistory bool
}

type m5Driver struct {
	aw       *autoWire
	scenario m5Scenario
	bytes    uint64
}

func newM5Driver(name, description string) *m5Driver {
	return &m5Driver{
		aw:       newAutoWire(),
		scenario: m5Scenario{Name: name, Description: description, Operations: make([]m5Operation, 0)},
	}
}

func (d *m5Driver) emit(in autoIn, full bool) autoAct {
	act := d.aw.step(in)
	action := m5ActionName(act)
	d.scenario.Operations = append(d.scenario.Operations, m5Operation{
		Kind: "step",
		Input: &m5Input{
			Bytes: in.bytes, Took: int64(in.took), Rtt: int64(in.rtt),
			Lossy: in.lossy, Silent: in.silent, ProbeUp: in.probeUp,
		},
		Expected: m5Expectation{
			Action: &action,
			State:  m5Snapshot(d.aw, full || act != actNone),
		},
	})
	return act
}

func (d *m5Driver) do(spec m5InSpec) autoAct {
	d.bytes += spec.Delta
	return d.emit(autoIn{
		bytes: d.bytes, took: spec.Took, rtt: spec.Rtt,
		lossy: spec.Lossy, silent: spec.Silent, probeUp: spec.ProbeUp,
	}, spec.FullHistory)
}

func (d *m5Driver) fail(full bool) {
	d.aw.switchFailed()
	d.scenario.Operations = append(d.scenario.Operations, m5Operation{
		Kind: "switchFailed",
		Expected: m5Expectation{
			Action: nil,
			State:  m5Snapshot(d.aw, full),
		},
	})
}

const m5Rtt = 20 * time.Millisecond

func m5Warmup(d *m5Driver, n int) {
	for i := 0; i < n; i++ {
		m5Must(d.do(m5InSpec{Delta: 1000, Rtt: m5Rtt}), actNone, "warmup steady")
	}
}

func m5PrimeLossTrial(d *m5Driver) {
	m5Warmup(d, 5)
	lossy := m5InSpec{Delta: 1000, Rtt: m5Rtt, Lossy: true}
	m5Must(d.do(lossy), actStartProbe, "lossy warmup triggers probe")
	lossy.ProbeUp = true
	m5Must(d.do(lossy), actToFakeTCP, "probeUp starts trial")
}

func m5ScenarioSteady() m5Scenario {
	d := newM5Driver(
		"steady-udp-keeps-history-of-64-ticks",
		"70 quiet, carrying UDP ticks produce no actions; the first is fresh and the history keeps only the last 64 differences.",
	)
	for i := 0; i < 70; i++ {
		m5Must(d.do(m5InSpec{
			Delta: 1000, Rtt: time.Duration(20+i) * time.Millisecond, FullHistory: true,
		}), actNone, "steady quiet tick")
	}
	return d.scenario
}

func m5ScenarioProbeBackoff() m5Scenario {
	d := newM5Driver(
		"udp-loss-probe-timeout-backoff-doubles-to-320",
		"Seven two-tick probe failures double the failed-look wait 5,10,20,40,80,160,320 and cap it at 320; the next look starts on the rest's last countdown tick.",
	)
	m5Warmup(d, 5)
	look := m5InSpec{Delta: 1000, Rtt: m5Rtt, Lossy: true}
	m5Must(d.do(look), actStartProbe, "first look")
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
					panic(fmt.Sprintf("probe look round %d: unexpected action %s at step %d", round, m5ActionName(act), steps))
				}
			}
			want := 5 << (round - 1)
			if steps != want {
				panic(fmt.Sprintf("probe look round %d: started after %d steps, want %d", round, steps, want))
			}
		}
		m5Must(d.do(look), actNone, "probe first tick")
		m5Must(d.do(look), actStopProbe, "probe second tick timeout")
	}
	m5Must(d.do(look), actNone, "first rest tick after 320 cap")
	return d.scenario
}

func m5ScenarioTrialWinsConfirmAccepts() m5Scenario {
	d := newM5Driver(
		"udp-loss-probe-success-trial-wins-and-confirm-accepts",
		"Probe success starts a 4-tick trial on fake-TCP; four ticks beyond the byte spread win, and two worse ticks after returning to UDP confirm the switch to fake-TCP.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 10 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "fourth better trial tick")
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	m5Must(d.do(m5InSpec{Delta: 500, Rtt: 20 * time.Millisecond, FullHistory: true}), actNone, "first worse confirm tick")
	m5Must(d.do(m5InSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actToFakeTCP, "second worse confirm tick")
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "fresh tick on accepted wire")
	return d.scenario
}

func m5ScenarioProbeUpOnSecondTick() m5Scenario {
	d := newM5Driver(
		"probe-up-on-second-probe-tick-still-begins-trial",
		"The second probe tick succeeds even though it also reaches autoProbe: probeUp is checked before the timeout.",
	)
	m5Warmup(d, 5)
	look := m5InSpec{Delta: 1000, Rtt: m5Rtt, Lossy: true}
	m5Must(d.do(look), actStartProbe, "look begins")
	m5Must(d.do(look), actNone, "first probe tick without probeUp")
	look.ProbeUp = true
	m5Must(d.do(look), actToFakeTCP, "second probe tick with probeUp")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 10 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "trial better tick")
	}
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	return d.scenario
}

func m5ScenarioTrialFirstNotBetter() m5Scenario {
	d := newM5Driver(
		"trial-first-not-better-returns-and-backs-off",
		"The first counted trial tick that is not better ends the trial immediately: back to UDP, clear tried, rest 320 ticks, leave wait unchanged.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, FullHistory: true}), actToUDP, "trial first tick not better")
	return d.scenario
}

func m5ScenarioTrialLosesMidway() m5Scenario {
	d := newM5Driver(
		"trial-loses-midway-on-not-better",
		"Two better trial ticks are followed by a tick inside the history span; the trial aborts, clears tried, and returns to UDP with rest 320.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 2; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, FullHistory: true}), actToUDP, "midway trial failure")
	return d.scenario
}

func m5ScenarioConfirmRejectsFirst() m5Scenario {
	d := newM5Driver(
		"trial-wins-confirm-rejects-on-first-counted-tick",
		"After four better trial ticks and the fresh tick back on UDP, the first counted kept-wire tick that is not worse ends confirm immediately, leaving the session on UDP with rest 320.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	m5Must(d.do(m5InSpec{Delta: 5000, Rtt: 20 * time.Millisecond, FullHistory: true}), actNone, "kept tick not worse")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "first blocked tick after confirm rejection")
	return d.scenario
}

func m5ScenarioConfirmRejectsSecond() m5Scenario {
	d := newM5Driver(
		"trial-wins-confirm-rejects-on-second-counted-tick",
		"A first worse confirm tick waits; a second tick that is not worse ends confirm and keeps UDP.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	m5Must(d.do(m5InSpec{Delta: 500, Rtt: 20 * time.Millisecond, FullHistory: true}), actNone, "confirm first tick worse")
	m5Must(d.do(m5InSpec{Delta: 3001, Rtt: 10 * time.Millisecond, FullHistory: true}), actNone, "confirm second tick not worse")
	return d.scenario
}

func m5ScenarioSilentImmediateSwitch() m5Scenario {
	d := newM5Driver(
		"silent-udp-probe-up-switches-immediately-then-silent-fake-returns-to-udp",
		"Silence from UDP starts a probe; probeUp while still silent switches straight to fake-TCP in Steady with cleared history, rest 5, wait 10. Silence on fake-TCP immediately requests UDP.",
	)
	m5Warmup(d, 5)
	silent := m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	m5Must(d.do(silent), actStartProbe, "silent UDP starts probe")
	silent.ProbeUp = true
	m5Must(d.do(silent), actToFakeTCP, "silent probe success switches immediately")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh non-silent tick on fake")
	m5Must(d.do(silent), actToUDP, "silent fake switches immediately")
	return d.scenario
}

func m5ScenarioSilentProbeTimeoutAndCancel() m5Scenario {
	d := newM5Driver(
		"silent-probe-timeout-retries-without-backoff-and-cancels-when-udp-answers",
		"A silent-origin probe timeout keeps wait/rest unchanged and retries immediately while silence remains. When UDP answers, stop-probe takes priority even if probeUp is set.",
	)
	silent := m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true, FullHistory: true}), actStartProbe, "silent starts probe")
	m5Must(d.do(m5InSpec{Delta: 0, Rtt: 20 * time.Millisecond, Silent: true}), actNone, "silent probe first tick")
	m5Must(d.do(m5InSpec{Delta: 0, Rtt: 20 * time.Millisecond, Silent: true}), actStopProbe, "silent probe timeout")
	m5Must(d.do(silent), actStartProbe, "silent retries without backoff")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, ProbeUp: true, FullHistory: true}), actStopProbe, "answering UDP cancels probe before probeUp is considered")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "quiet UDP tick after cancellation")
	return d.scenario
}

func m5ScenarioDeadSwitchFailed() m5Scenario {
	d := newM5Driver(
		"silent-probe-switch-failure-stays-on-udp-with-cleared-history",
		"A failed immediate fake-TCP switch rolls fake/counted back, clears history, keeps rest 5/wait 10/dead, and a still-silent step probes again.",
	)
	m5Warmup(d, 5)
	silent := m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	m5Must(d.do(silent), actStartProbe, "silent starts probe")
	silent.ProbeUp = true
	m5Must(d.do(silent), actToFakeTCP, "silent probe success")
	d.fail(true)
	m5Must(d.do(silent), actStartProbe, "silence probes again after failed switch")
	return d.scenario
}

func m5ScenarioSwitchFailedStartingTrial() m5Scenario {
	d := newM5Driver(
		"switch-failed-when-starting-trial-doubles-probe-wait",
		"If the trial wire cannot be entered, phase Trial rolls back through nothing(false): past is kept, rest=wait=5, wait becomes 10, and the next look starts on the fifth following tick.",
	)
	m5PrimeLossTrial(d)
	d.fail(true)
	look := m5InSpec{Delta: 1000, Rtt: m5Rtt, Lossy: true}
	for i := 0; i < 4; i++ {
		m5Must(d.do(look), actNone, "blocked by failed-trial wait")
	}
	m5Must(d.do(look), actStartProbe, "fifth tick after failed-trial wait")
	return d.scenario
}

func m5ScenarioSwitchFailedReturningForConfirm() m5Scenario {
	d := newM5Driver(
		"switch-failed-while-returning-to-confirm-stays-on-trial-wire",
		"When the switch back to the kept wire for confirm fails, fake rolls back to the trial wire, phase becomes Steady with empty history and rest unchanged at 0; five later carrying ticks auto-start UDP trial.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	d.fail(true)
	for i := 0; i < 4; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "rebuild history after confirm switch failure")
	}
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actToUDP, "fifth tick auto-starts UDP trial from fake")
	return d.scenario
}

func m5ScenarioSwitchFailedAccepting() m5Scenario {
	d := newM5Driver(
		"switch-failed-when-accepting-trial-keeps-kept-wire-and-backoff",
		"If the final confirm switch fails, fake rolls back to the kept wire, history is cleared, rest remains 320, and wait is unchanged.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actNone, "better trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}), actToUDP, "trial reaches confirm")
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh confirm tick")
	m5Must(d.do(m5InSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actNone, "confirm first tick worse")
	m5Must(d.do(m5InSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actToFakeTCP, "confirm accepts trial wire")
	d.fail(true)
	return d.scenario
}

func m5ScenarioScaledAtOneSecond() m5Scenario {
	d := newM5Driver(
		"trial-scaled-bytes-at-one-second-are-doubled",
		"A 1-second tick is normalized to the 2-second tick: raw 1000-byte differences become 2000 and are better than a 1000-byte history.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 1000, Took: time.Second, Rtt: 20 * time.Millisecond}), actNone, "scaled trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 1000, Took: time.Second, Rtt: 20 * time.Millisecond}), actToUDP, "fourth scaled trial tick wins")
	return d.scenario
}

func m5ScenarioScaledAtFourSeconds() m5Scenario {
	d := newM5Driver(
		"trial-scaled-bytes-at-four-seconds-are-halved",
		"A 4-second tick is normalized to the 2-second tick: raw 2000-byte difference becomes 1000, equal to the history, so the trial fails immediately. Without normalization it would look better.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	m5Must(d.do(m5InSpec{Delta: 2000, Took: 4 * time.Second, Rtt: 20 * time.Millisecond, FullHistory: true}), actToUDP, "scaled trial tick is not better")
	return d.scenario
}

func m5ScenarioScaledTruncation() m5Scenario {
	d := newM5Driver(
		"trial-scaled-bytes-truncate-to-whole-byte",
		"Raw delta 2 over 1.5 seconds scales to 2.666..., truncated to 2 like uint64(float64) in Go; a rounding implementation would see 3 and wrongly keep the trial.",
	)
	for i := 0; i < 5; i++ {
		m5Must(d.do(m5InSpec{Delta: 2, Rtt: m5Rtt}), actNone, "small-byte warmup")
	}
	look := m5InSpec{Delta: 2, Rtt: m5Rtt, Lossy: true}
	m5Must(d.do(look), actStartProbe, "small-byte lossy look")
	look.ProbeUp = true
	m5Must(d.do(look), actToFakeTCP, "small-byte probe success")
	m5Must(d.do(m5InSpec{Delta: 2, Rtt: m5Rtt}), actNone, "small-byte fresh trial tick")
	m5Must(d.do(m5InSpec{Delta: 2, Took: 1500 * time.Millisecond, Rtt: m5Rtt, FullHistory: true}), actToUDP, "truncated scaled bytes are not better")
	return d.scenario
}

func m5ScenarioNominalTookZero() m5Scenario {
	d := newM5Driver(
		"trial-took-zero-uses-nominal-delta",
		"Took=0 is the nominal 2-second tick and leaves the byte difference unscaled; four raw 2000-byte ticks beat a 1000-byte history.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 2000, Rtt: 20 * time.Millisecond}), actNone, "nominal trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 2000, Rtt: 20 * time.Millisecond}), actToUDP, "fourth nominal trial tick wins")
	return d.scenario
}

func m5PrimeRttBand(d *m5Driver) {
	for i, rttMs := range []int64{100, 130, 110, 120, 105} {
		m5Must(d.do(m5InSpec{Delta: 1000, Rtt: time.Duration(rttMs) * time.Millisecond}), actNone, fmt.Sprintf("rtt warmup %d", i))
	}
	look := m5InSpec{Delta: 1000, Rtt: 120 * time.Millisecond, Lossy: true}
	m5Must(d.do(look), actStartProbe, "rtt look")
	look.ProbeUp = true
	m5Must(d.do(look), actToFakeTCP, "rtt probe success")
}

func m5ScenarioRttBoundaryFails() m5Scenario {
	d := newM5Driver(
		"trial-rtt-boundary-exact-is-not-better",
		"Counted history RTTs span 105ms..130ms (25ms spread; the fresh first tick is excluded); candidate 80ms gives 80+25=105ms, exactly the least, which is not strictly shorter and fails the trial.",
	)
	m5PrimeRttBand(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 120 * time.Millisecond}), actNone, "fresh trial tick")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 80 * time.Millisecond, FullHistory: true}), actToUDP, "rtt boundary not better")
	return d.scenario
}

func m5ScenarioRttInsideBandWins() m5Scenario {
	d := newM5Driver(
		"trial-rtt-one-nanosecond-outside-band-is-better",
		"The same 25ms RTT spread accepts 80ms minus 1ns because 79,999,999+25,000,000 < 105,000,000; four such ticks win the trial.",
	)
	m5PrimeRttBand(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 120 * time.Millisecond}), actNone, "fresh trial tick")
	inside := 80*time.Millisecond - 1
	for i := 0; i < 3; i++ {
		m5Must(d.do(m5InSpec{Delta: 1000, Rtt: inside}), actNone, "rtt trial tick")
	}
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: inside}), actToUDP, "fourth rtt trial tick wins")
	return d.scenario
}

func m5ScenarioTrialBackoffBoundary() m5Scenario {
	d := newM5Driver(
		"trial-failure-backoff-320-ticks-boundary",
		"After a failed trial sets rest=320, 319 lossy ticks are blocked and the 320th starts a new probe.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actToUDP, "trial failure sets 320 rest")
	look := m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Lossy: true}
	for i := 0; i < 319; i++ {
		m5Must(d.do(look), actNone, "trial rest tick")
	}
	m5Must(d.do(look), actStartProbe, "320th tick after trial failure starts probe")
	return d.scenario
}

func m5ScenarioDeadThenAutoUdpTrial() m5Scenario {
	d := newM5Driver(
		"dead-switch-to-fake-then-auto-udp-trial-and-confirm",
		"Silence + probeUp lands in Steady on fake-TCP with rest 5; five carrying ticks auto-start a UDP trial, four better UDP ticks trigger confirm back on fake, and two worse fake ticks accept UDP.",
	)
	silent := m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond, Silent: true}
	m5Must(d.do(silent), actStartProbe, "silent starts probe")
	silent.ProbeUp = true
	m5Must(d.do(silent), actToFakeTCP, "silent probe success switches to fake")
	normal := m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}
	for i := 0; i < 4; i++ {
		m5Must(d.do(normal), actNone, "fake steady carrying tick")
	}
	m5Must(d.do(normal), actToUDP, "fake auto-starts UDP trial on fifth carrying tick")
	m5Must(d.do(normal), actNone, "fresh UDP trial tick")
	better := m5InSpec{Delta: 3000, Rtt: 10 * time.Millisecond}
	for i := 0; i < 3; i++ {
		m5Must(d.do(better), actNone, "UDP trial better tick")
	}
	m5Must(d.do(better), actToFakeTCP, "UDP trial reached confirm")
	m5Must(d.do(m5InSpec{Delta: 3000, Rtt: 20 * time.Millisecond}), actNone, "fresh fake confirm tick")
	m5Must(d.do(m5InSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actNone, "fake confirm first worse tick")
	m5Must(d.do(m5InSpec{Delta: 500, Rtt: 20 * time.Millisecond}), actToUDP, "fake confirm accepts UDP")
	return d.scenario
}

func m5ScenarioCounterResetWrap() m5Scenario {
	d := newM5Driver(
		"cumulative-counter-reset-follows-uint64-wrap",
		"Upstream does not validate monotonicity: a reset from 8000 to 0 produces a huge uint64 delta, passes one trial tick, then zero deltas fail the trial. Preserved for exact parity; callers must supply monotonic counters.",
	)
	m5PrimeLossTrial(d)
	m5Must(d.do(m5InSpec{Delta: 1000, Rtt: 20 * time.Millisecond}), actNone, "fresh trial tick")
	d.bytes = 0
	m5Must(d.emit(autoIn{bytes: 0, rtt: 20 * time.Millisecond}, true), actNone, "counter reset wraps delta")
	m5Must(d.emit(autoIn{bytes: 0, rtt: 20 * time.Millisecond}, true), actToUDP, "next zero delta fails trial")
	return d.scenario
}

func m5AutoTick(b uint64, r int64) autoTick { return autoTick{bytes: b, rtt: time.Duration(r)} }

func m5MathVectorsAll() m5MathVectors {
	var m m5MathVectors

	spanCases := []struct {
		name  string
		ticks []autoTick
	}{
		{"single zero tick", []autoTick{m5AutoTick(0, 0)}},
		{"single positive tick", []autoTick{m5AutoTick(5, 7)}},
		{"bytes and rtt extremes may come from different ticks", []autoTick{m5AutoTick(100, 0), m5AutoTick(50, 30), m5AutoTick(80, 10), m5AutoTick(70, 0), m5AutoTick(40, 20)}},
		{"all zero rtt leaves both rtt bounds zero", []autoTick{m5AutoTick(10, 0), m5AutoTick(20, 0), m5AutoTick(5, 0)}},
		{"same bytes with varied positive rtt", []autoTick{m5AutoTick(10, 10), m5AutoTick(10, 40), m5AutoTick(10, 20)}},
		{"negative and zero rtt are ignored as unmeasured", []autoTick{m5AutoTick(10, -5), m5AutoTick(20, 30), m5AutoTick(15, 0)}},
	}
	for _, c := range spanCases {
		lo, hi := span(c.ticks)
		m.Span = append(m.Span, m5SpanVector{Name: c.name, Ticks: m5TicksJSON(c.ticks), Lo: m5TickJSON(lo), Hi: m5TickJSON(hi)})
	}

	betterCases := []struct {
		name      string
		t, lo, hi autoTick
	}{
		{"bytes at threshold are not better", m5AutoTick(1400, 130), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"one byte over threshold is better", m5AutoTick(1401, 130), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"rtt at threshold is not better", m5AutoTick(1000, 70), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"one nanosecond outside rtt band is better", m5AutoTick(1000, 69), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"bytes below least are not better even with shorter rtt", m5AutoTick(999, 1), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"rtt criterion allows bytes above hi without clearing the byte threshold", m5AutoTick(1201, 69), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"zero candidate rtt never wins by rtt", m5AutoTick(1000, 0), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"zero history rtt disables rtt comparison", m5AutoTick(150, 1), m5AutoTick(100, 0), m5AutoTick(200, 0)},
		{"bytes-only path works with zero history rtt", m5AutoTick(301, 0), m5AutoTick(100, 0), m5AutoTick(200, 0)},
		{"zero rtt spread accepts one ns shorter", m5AutoTick(1000, 99), m5AutoTick(1000, 100), m5AutoTick(1000, 100)},
		{"zero rtt spread rejects equal rtt", m5AutoTick(1000, 100), m5AutoTick(1000, 100), m5AutoTick(1000, 100)},
		{"zero rtt spread accepts one byte more", m5AutoTick(1001, 100), m5AutoTick(1000, 100), m5AutoTick(1000, 100)},
		{"uint64 byte threshold arithmetic wraps at max", m5AutoTick(math.MaxUint64-31, 0), m5AutoTick(10, 0), m5AutoTick(math.MaxUint64-10, 0)},
		{"uint64 wrapped threshold plus one is better", m5AutoTick(math.MaxUint64-30, 0), m5AutoTick(10, 0), m5AutoTick(math.MaxUint64-10, 0)},
	}
	for _, c := range betterCases {
		m.Better = append(m.Better, m5CompareVector{
			Name: c.name, Candidate: m5TickJSON(c.t), Lo: m5TickJSON(c.lo), Hi: m5TickJSON(c.hi), Expected: better(c.t, c.lo, c.hi),
		})
	}

	worseCases := []struct {
		name      string
		t, lo, hi autoTick
	}{
		{"bytes below least are worse", m5AutoTick(999, 0), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"bytes equal least are not worse", m5AutoTick(1000, 0), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"bytes at most with one ns longer rtt are worse", m5AutoTick(1200, 131), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"equal longest rtt is not worse", m5AutoTick(1200, 130), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"bytes between least and most with longer rtt are worse", m5AutoTick(1100, 131), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"bytes above most are not worse regardless of rtt", m5AutoTick(1201, 999), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"zero candidate rtt never makes a tick worse", m5AutoTick(1100, 0), m5AutoTick(1000, 100), m5AutoTick(1200, 130)},
		{"zero history rtt disables rtt worse test", m5AutoTick(150, 1), m5AutoTick(100, 0), m5AutoTick(200, 0)},
		{"bytes below least still worse with zero history rtt", m5AutoTick(99, 0), m5AutoTick(100, 0), m5AutoTick(200, 0)},
		{"zero rtt spread accepts longer rtt", m5AutoTick(1000, 101), m5AutoTick(1000, 100), m5AutoTick(1000, 100)},
		{"zero rtt spread rejects equal rtt", m5AutoTick(1000, 100), m5AutoTick(1000, 100), m5AutoTick(1000, 100)},
		{"equal bytes with longer rtt are worse when bytes span is zero", m5AutoTick(1000, 131), m5AutoTick(1000, 100), m5AutoTick(1000, 130)},
	}
	for _, c := range worseCases {
		m.Worse = append(m.Worse, m5CompareVector{
			Name: c.name, Candidate: m5TickJSON(c.t), Lo: m5TickJSON(c.lo), Hi: m5TickJSON(c.hi), Expected: worse(c.t, c.lo, c.hi),
		})
	}

	carryingCases := []struct {
		name  string
		ticks []autoTick
	}{
		{"empty", []autoTick{}},
		{"one tick", []autoTick{m5AutoTick(100, 0)}},
		{"three ticks", []autoTick{m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0)}},
		{"four carried ticks", []autoTick{m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0)}},
		{"older zero outside last four is ignored", []autoTick{m5AutoTick(0, 0), m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0)}},
		{"zero on fourth tick fails", []autoTick{m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(0, 0)}},
		{"zero inside last four fails", []autoTick{m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(0, 0), m5AutoTick(100, 0), m5AutoTick(100, 0)}},
		{"leading zeros before four positive ticks are ignored", []autoTick{m5AutoTick(0, 0), m5AutoTick(0, 0), m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0)}},
		{"last four with a zero fail", []autoTick{m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(100, 0), m5AutoTick(0, 0), m5AutoTick(0, 0), m5AutoTick(0, 0), m5AutoTick(0, 0), m5AutoTick(100, 0)}},
	}
	for _, c := range carryingCases {
		m.Carrying = append(m.Carrying, m5CarryingVector{Name: c.name, Ticks: m5TicksJSON(c.ticks), Expected: carrying(c.ticks)})
	}

	return m
}

func TestGenerateM5AutoVectors(t *testing.T) {
	outPath := os.Getenv("M5_AUTO_VECTORS_OUT")
	if outPath == "" {
		t.Skip("set M5_AUTO_VECTORS_OUT to write autowire-upstream-vectors.json")
	}

	scenarios := []m5Scenario{
		m5ScenarioSteady(),
		m5ScenarioProbeBackoff(),
		m5ScenarioTrialWinsConfirmAccepts(),
		m5ScenarioProbeUpOnSecondTick(),
		m5ScenarioTrialFirstNotBetter(),
		m5ScenarioTrialLosesMidway(),
		m5ScenarioConfirmRejectsFirst(),
		m5ScenarioConfirmRejectsSecond(),
		m5ScenarioSilentImmediateSwitch(),
		m5ScenarioSilentProbeTimeoutAndCancel(),
		m5ScenarioDeadSwitchFailed(),
		m5ScenarioSwitchFailedStartingTrial(),
		m5ScenarioSwitchFailedReturningForConfirm(),
		m5ScenarioSwitchFailedAccepting(),
		m5ScenarioScaledAtOneSecond(),
		m5ScenarioScaledAtFourSeconds(),
		m5ScenarioScaledTruncation(),
		m5ScenarioNominalTookZero(),
		m5ScenarioRttBoundaryFails(),
		m5ScenarioRttInsideBandWins(),
		m5ScenarioTrialBackoffBoundary(),
		m5ScenarioDeadThenAutoUdpTrial(),
		m5ScenarioCounterResetWrap(),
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

	m := m5MathVectorsAll()
	if len(m.Span) == 0 || len(m.Better) == 0 || len(m.Worse) == 0 || len(m.Carrying) == 0 {
		t.Fatal("math vectors must not be empty")
	}

	file := m5VectorFile{
		Schema:         1,
		Description:    "Deterministic action, state, history, and comparison vectors produced by the pinned upstream Go auto-wire state machine.",
		UpstreamModule: "github.com/AFK-in-RL/tsubasa",
		UpstreamCommit: m5AutoUpstreamCommit,
		Generator:      "benchmarks/oracle-upstream/m5-auto/autowire_oracle_test.go",
		Constants: m5Constants{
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
