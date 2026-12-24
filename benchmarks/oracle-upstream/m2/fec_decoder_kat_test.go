package fec_test

// Go oracle generator for tests/TsubasaSharp.Crypto.Tests/Vectors/fec-decoder-kat.json.
// Copy this file into the temporary upstream checkout at internal/fec (package fec_test),
// set FEC_DECODER_KAT_OUT to the destination JSON path, and run:
//   go test ./internal/fec -run TestGenerateFecDecoderKAT -count=1 -v

import (
	"encoding/hex"
	"encoding/json"
	"os"
	"path/filepath"
	"testing"

	"github.com/AFK-in-RL/tsubasa/internal/fec"
)

const fecKatUpstreamCommit = "808c8d6b231d4e1fc29f75843717d72ce63227ff"

type fecDecoderKatFile struct {
	Schema         int                     `json:"schema"`
	Description    string                  `json:"description"`
	UpstreamCommit string                  `json:"upstreamCommit"`
	Generator      string                  `json:"generator"`
	Scenarios      []fecDecoderKatScenario `json:"scenarios"`
}

type fecDecoderKatScenario struct {
	Name           string                `json:"name"`
	Description    string                `json:"description"`
	MaxGenerations int                   `json:"maxGenerations"`
	Sources        []fecDecoderKatSource `json:"sources"`
	Repairs        []fecDecoderKatRepair `json:"repairs"`
	Events         []fecDecoderKatEvent  `json:"events"`
}

type fecDecoderKatSource struct {
	Generation  uint32 `json:"generation"`
	SourceIndex int    `json:"sourceIndex"`
	PayloadHex  string `json:"payloadHex"`
}

type fecDecoderKatRepair struct {
	Generation  uint32 `json:"generation"`
	SourceCount int    `json:"sourceCount"`
	RepairIndex int    `json:"repairIndex"`
	Seed        uint32 `json:"seed"`
	CodedHex    string `json:"codedHex"`
}

type fecDecoderKatEvent struct {
	Kind     string                  `json:"kind"`
	Index    int                     `json:"index"`
	Expected []fecDecoderKatEmission `json:"expected"`
}

type fecDecoderKatEmission struct {
	Generation    uint32 `json:"generation"`
	SourceIndex   int    `json:"sourceIndex"`
	PayloadHex    string `json:"payloadHex"`
	Reconstructed bool   `json:"reconstructed"`
}

type fecKatRng struct{ state uint64 }

func (r *fecKatRng) next() uint64 {
	r.state += 0x9e3779b97f4a7c15
	z := r.state
	z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9
	z = (z ^ (z >> 27)) * 0x94d049bb133111eb
	return z ^ (z >> 31)
}

func (r *fecKatRng) bytes(n int) []byte {
	out := make([]byte, n)
	for i := range out {
		out[i] = byte(r.next() >> 56)
	}
	return out
}

func (r *fecKatRng) intn(n int) int {
	if n <= 1 {
		return 0
	}
	return int(r.next() % uint64(n))
}

func (r *fecKatRng) permutation(n int) []int {
	p := make([]int, n)
	for i := range p {
		p[i] = i
	}
	for i := n - 1; i > 0; i-- {
		j := r.intn(i + 1)
		p[i], p[j] = p[j], p[i]
	}
	return p
}

func fecKatPayloads(rng *fecKatRng, lengths []int) [][]byte {
	out := make([][]byte, len(lengths))
	for i, n := range lengths {
		out[i] = rng.bytes(n)
	}
	return out
}

func fecKatEmissions(rec []fec.Recovered) []fecDecoderKatEmission {
	out := make([]fecDecoderKatEmission, 0, len(rec))
	for _, item := range rec {
		out = append(out, fecDecoderKatEmission{
			Generation:    item.Gen,
			SourceIndex:   item.Idx,
			PayloadHex:    hex.EncodeToString(item.Payload),
			Reconstructed: item.Reconstructed,
		})
	}
	return out
}

type fecKatBuilder struct {
	t              *testing.T
	encoder        *fec.Encoder
	decoder        *fec.Decoder
	scenario       fecDecoderKatScenario
	sourcePayloads [][]byte
	repairCoded    [][]byte
}

func newFecKatBuilder(t *testing.T, name, description string, maxGenerations int) *fecKatBuilder {
	t.Helper()
	return &fecKatBuilder{
		t:       t,
		encoder: fec.NewEncoder(),
		decoder: fec.NewDecoder(maxGenerations),
		scenario: fecDecoderKatScenario{
			Name:           name,
			Description:    description,
			MaxGenerations: maxGenerations,
			Sources:        make([]fecDecoderKatSource, 0),
			Repairs:        make([]fecDecoderKatRepair, 0),
			Events:         make([]fecDecoderKatEvent, 0),
		},
	}
}

func (b *fecKatBuilder) addGeneration(payloads [][]byte, repairCount int) (uint32, []int, []int) {
	b.t.Helper()
	if len(payloads) == 0 {
		b.t.Fatal("an oracle generation needs at least one source")
	}
	var generation uint32
	sourceIDs := make([]int, 0, len(payloads))
	for sourceIndex, payload := range payloads {
		gen, idx := b.encoder.AddSource(payload)
		if idx != sourceIndex {
			b.t.Fatalf("encoder source index: got %d want %d", idx, sourceIndex)
		}
		if sourceIndex == 0 {
			generation = gen
		} else if gen != generation {
			b.t.Fatalf("encoder changed generation within a batch: got %d want %d", gen, generation)
		}
		id := len(b.scenario.Sources)
		b.scenario.Sources = append(b.scenario.Sources, fecDecoderKatSource{
			Generation:  gen,
			SourceIndex: idx,
			PayloadHex:  hex.EncodeToString(payload),
		})
		b.sourcePayloads = append(b.sourcePayloads, append([]byte(nil), payload...))
		sourceIDs = append(sourceIDs, id)
	}
	metas, coded := b.encoder.Seal(repairCount)
	if len(metas) != repairCount || len(coded) != repairCount {
		b.t.Fatalf("encoder returned %d/%d repairs, want %d", len(metas), len(coded), repairCount)
	}
	repairIDs := make([]int, 0, repairCount)
	for repairIndex := range metas {
		meta := metas[repairIndex]
		bytes := coded[repairIndex]
		if meta.Gen != generation || int(meta.K) != len(payloads) || int(meta.E) != len(bytes) {
			b.t.Fatalf("unexpected repair metadata: %+v, coded bytes=%d", meta, len(bytes))
		}
		id := len(b.scenario.Repairs)
		b.scenario.Repairs = append(b.scenario.Repairs, fecDecoderKatRepair{
			Generation:  meta.Gen,
			SourceCount: int(meta.K),
			RepairIndex: repairIndex,
			Seed:        meta.Seed,
			CodedHex:    hex.EncodeToString(bytes),
		})
		b.repairCoded = append(b.repairCoded, append([]byte(nil), bytes...))
		repairIDs = append(repairIDs, id)
	}
	return generation, sourceIDs, repairIDs
}

func (b *fecKatBuilder) emitSource(catalogIndex int) {
	b.t.Helper()
	s := b.scenario.Sources[catalogIndex]
	rec := b.decoder.AddSource(s.Generation, s.SourceIndex, b.sourcePayloads[catalogIndex])
	b.scenario.Events = append(b.scenario.Events, fecDecoderKatEvent{
		Kind:     "source",
		Index:    catalogIndex,
		Expected: fecKatEmissions(rec),
	})
}

func (b *fecKatBuilder) emitRepair(catalogIndex int) {
	b.t.Helper()
	r := b.scenario.Repairs[catalogIndex]
	coded := b.repairCoded[catalogIndex]
	rec := b.decoder.AddRepair(fec.RepairMeta{
		Gen:  r.Generation,
		K:    uint16(r.SourceCount),
		E:    uint16(len(coded)),
		Seed: r.Seed,
	}, coded)
	b.scenario.Events = append(b.scenario.Events, fecDecoderKatEvent{
		Kind:     "repair",
		Index:    catalogIndex,
		Expected: fecKatEmissions(rec),
	})
}

func (b *fecKatBuilder) verifyRecovered(generation uint32, missing []int) {
	b.t.Helper()
	recovered := make(map[int]string, len(missing))
	for _, event := range b.scenario.Events {
		for _, item := range event.Expected {
			if item.Generation != generation || !item.Reconstructed {
				continue
			}
			if _, duplicate := recovered[item.SourceIndex]; duplicate {
				b.t.Fatalf("duplicate reconstructed emission for generation %d source %d", generation, item.SourceIndex)
			}
			recovered[item.SourceIndex] = item.PayloadHex
		}
	}
	want := make(map[int]bool, len(missing))
	for _, idx := range missing {
		want[idx] = true
	}
	if len(recovered) != len(want) {
		b.t.Fatalf("generation %d recovered %d sources, want %d", generation, len(recovered), len(want))
	}
	for _, source := range b.scenario.Sources {
		if source.Generation == generation && want[source.SourceIndex] {
			if recovered[source.SourceIndex] != source.PayloadHex {
				b.t.Fatalf("generation %d source %d reconstructed payload mismatch", generation, source.SourceIndex)
			}
		}
	}
}

func (b *fecKatBuilder) verifyUniqueEmissions() {
	b.t.Helper()
	type key struct {
		generation uint32
		source     int
	}
	seen := make(map[key]bool)
	var total int
	for eventIndex, event := range b.scenario.Events {
		for _, item := range event.Expected {
			k := key{item.Generation, item.SourceIndex}
			if seen[k] {
				b.t.Fatalf("scenario %q emits generation %d source %d twice (event %d)", b.scenario.Name, item.Generation, item.SourceIndex, eventIndex)
			}
			seen[k] = true
			total++
		}
	}
	if total == 0 {
		b.t.Fatalf("scenario %q emitted nothing", b.scenario.Name)
	}
}

func TestGenerateFecDecoderKAT(t *testing.T) {
	outPath := os.Getenv("FEC_DECODER_KAT_OUT")
	if outPath == "" {
		t.Skip("set FEC_DECODER_KAT_OUT to write fec-decoder-kat.json")
	}
	scenarios := []fecDecoderKatScenario{
		buildVariedLossesKAT(t),
		buildAllLostKAT(t),
		buildMixedOrderKAT(t),
		buildMultipleGenerationsKAT(t),
		buildK256KAT(t),
	}
	file := fecDecoderKatFile{
		Schema:         1,
		Description:    "Upstream internal/fec baseline encoder and decoder emissions. Replay events in order against the referenced source/repair catalogs; expected is the exact upstream decoder output for that call.",
		UpstreamCommit: fecKatUpstreamCommit,
		Generator:      "benchmarks/oracle-upstream/m2/fec_decoder_kat_test.go",
		Scenarios:      scenarios,
	}
	data, err := json.MarshalIndent(file, "", "  ")
	if err != nil {
		t.Fatalf("marshal: %v", err)
	}
	data = append(data, '\n')
	if err := os.MkdirAll(filepath.Dir(outPath), 0o755); err != nil {
		t.Fatalf("mkdir: %v", err)
	}
	if err := os.WriteFile(outPath, data, 0o644); err != nil {
		t.Fatalf("write: %v", err)
	}
	t.Logf("wrote %d scenarios, %d bytes to %s", len(scenarios), len(data), outPath)
}

func buildVariedLossesKAT(t *testing.T) fecDecoderKatScenario {
	t.Helper()
	b := newFecKatBuilder(t, "varied-lengths-losses-1-2-3", "Three generations with mixed payload lengths; lose one, two, and three sources and recover from repairs in shuffled order.", 32)
	rng := &fecKatRng{state: 0x1111222233334444}
	specs := []struct {
		lengths []int
		missing []int
	}{
		{[]int{0, 1, 2, 17, 31, 32, 33, 257}, []int{0}},
		{[]int{3, 0, 64, 65, 127, 128, 129, 300}, []int{1, 5}},
		{[]int{7, 5, 0, 63, 64, 1200, 257, 1}, []int{0, 2, 6}},
	}
	for _, spec := range specs {
		payloads := fecKatPayloads(rng, spec.lengths)
		gen, sourceIDs, repairIDs := b.addGeneration(payloads, len(payloads))
		isMissing := make(map[int]bool, len(spec.missing))
		for _, idx := range spec.missing {
			isMissing[idx] = true
		}
		for idx := range payloads {
			if !isMissing[idx] {
				b.emitSource(sourceIDs[idx])
			}
		}
		for _, repairIndex := range rng.permutation(len(repairIDs)) {
			b.emitRepair(repairIDs[repairIndex])
		}
		b.verifyRecovered(gen, spec.missing)
	}
	b.verifyUniqueEmissions()
	return b.scenario
}

func buildAllLostKAT(t *testing.T) fecDecoderKatScenario {
	t.Helper()
	b := newFecKatBuilder(t, "all-sources-lost-k-repairs", "All eight sources are lost; exactly eight repairs in shuffled order reconstruct every payload, including zero-length and long ones.", 8)
	rng := &fecKatRng{state: 0x2222333344445555}
	payloads := fecKatPayloads(rng, []int{0, 1, 7, 32, 33, 64, 257, 511})
	gen, _, repairIDs := b.addGeneration(payloads, len(payloads))
	for _, repairIndex := range rng.permutation(len(repairIDs)) {
		b.emitRepair(repairIDs[repairIndex])
	}
	b.verifyRecovered(gen, []int{0, 1, 2, 3, 4, 5, 6, 7})
	b.verifyUniqueEmissions()
	return b.scenario
}

func buildMixedOrderKAT(t *testing.T) fecDecoderKatScenario {
	t.Helper()
	b := newFecKatBuilder(t, "mixed-order-duplicates", "Sources and repairs arrive out of order, with duplicate sources and repair seeds before and after solving.", 8)
	rng := &fecKatRng{state: 0x3333444455556666}
	payloads := fecKatPayloads(rng, []int{5, 2, 40, 257, 3, 17})
	gen, sourceIDs, repairIDs := b.addGeneration(payloads, len(payloads)+2)
	for _, step := range []struct {
		kind string
		idx  int
	}{
		{"repair", 2},
		{"repair", 4},
		{"repair", 2},
		{"source", 5},
		{"source", 1},
		{"repair", 0},
		{"source", 5},
		{"source", 0},
		{"repair", 2},
		{"repair", 1},
		{"source", 3},
		{"repair", 0},
		{"source", 2},
		{"repair", 5},
	} {
		if step.kind == "source" {
			b.emitSource(sourceIDs[step.idx])
		} else {
			b.emitRepair(repairIDs[step.idx])
		}
	}
	b.verifyRecovered(gen, []int{2, 3, 4})
	b.verifyUniqueEmissions()
	return b.scenario
}

func buildMultipleGenerationsKAT(t *testing.T) fecDecoderKatScenario {
	t.Helper()
	b := newFecKatBuilder(t, "multiple-generations-interleaved", "Three recoverable generations interleaved symbol-by-symbol plus one unclosed generation that only sends sources.", 16)
	rng := &fecKatRng{state: 0x4444555566667777}
	specs := []struct {
		lengths []int
		missing []int
	}{
		{[]int{10, 0, 33, 64, 127}, []int{1, 4}},
		{[]int{1, 2, 3, 250, 4}, []int{0, 2, 4}},
		{[]int{0, 512, 7, 8, 9}, []int{0, 3}},
	}
	type built struct {
		gen         uint32
		sourceIDs   []int
		repairIDs   []int
		missing     []int
		survivors   []int
		repairOrder []int
	}
	gens := make([]built, 0, len(specs)+1)
	for _, spec := range specs {
		payloads := fecKatPayloads(rng, spec.lengths)
		gen, sourceIDs, repairIDs := b.addGeneration(payloads, len(payloads))
		isMissing := make(map[int]bool, len(spec.missing))
		for _, idx := range spec.missing {
			isMissing[idx] = true
		}
		survivors := make([]int, 0, len(payloads)-len(spec.missing))
		for idx := range payloads {
			if !isMissing[idx] {
				survivors = append(survivors, sourceIDs[idx])
			}
		}
		gens = append(gens, built{gen, sourceIDs, repairIDs, spec.missing, survivors, rng.permutation(len(repairIDs))})
	}
	openPayloads := fecKatPayloads(rng, []int{5, 0, 19})
	_, openSourceIDs, _ := b.addGeneration(openPayloads, 3)
	for round := 0; ; round++ {
		progress := false
		for i := range gens {
			if round < len(gens[i].survivors) {
				b.emitSource(gens[i].survivors[round])
				progress = true
			}
		}
		if round < len(openSourceIDs) {
			b.emitSource(openSourceIDs[round])
			progress = true
		}
		if !progress {
			break
		}
	}
	for i := range gens {
		for _, repairIndex := range gens[i].repairOrder {
			b.emitRepair(gens[i].repairIDs[repairIndex])
		}
		b.verifyRecovered(gens[i].gen, gens[i].missing)
	}
	b.verifyUniqueEmissions()
	return b.scenario
}

func buildK256KAT(t *testing.T) fecDecoderKatScenario {
	t.Helper()
	b := newFecKatBuilder(t, "k-256-varied-lengths-partial-loss", "A 256-source generation with varied lengths; 24 sources are lost and recovered from shuffled repairs.", 8)
	rng := &fecKatRng{state: 0x5555666677778888}
	lengths := make([]int, 256)
	for i := range lengths {
		lengths[i] = 1 + i%17
	}
	payloads := fecKatPayloads(rng, lengths)
	gen, sourceIDs, repairIDs := b.addGeneration(payloads, 256)
	perm := rng.permutation(len(sourceIDs))
	missing := append([]int(nil), perm[:24]...)
	isMissing := make(map[int]bool, len(missing))
	for _, idx := range missing {
		isMissing[idx] = true
	}
	for idx := range payloads {
		if !isMissing[idx] {
			b.emitSource(sourceIDs[idx])
		}
	}
	for _, repairIndex := range rng.permutation(len(repairIDs)) {
		b.emitRepair(repairIDs[repairIndex])
	}
	b.verifyRecovered(gen, missing)
	b.verifyUniqueEmissions()
	return b.scenario
}
