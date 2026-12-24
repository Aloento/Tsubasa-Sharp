package frame

// Oracle-only generator for tests/TsubasaSharp.Protocol.Tests/Vectors/m2-fec-frames-kat.json.
// It lives outside the repository copy of upstream. To run it, copy this file into
// benchmarks/tmp/tsubasa-oracle/internal/frame/, set M2_FEC_FRAME_KAT_OUT to the
// fixture path, and run:
//   go test ./internal/frame -run TestGenerateM2FecFrameKAT -count=1 -v
// The vectors are produced only by calling upstream's exported frame builders
// (BuildData, BuildKeepalive, BuildFecData, BuildFecRepair, BuildNack). No upstream
// implementation is copied into this repository.

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"os"
	"path/filepath"
	"testing"
	"time"
)

const m2FecFrameKatUpstreamCommit = "808c8d6b231d4e1fc29f75843717d72ce63227ff"

type m2FecFrameKatVectors struct {
	Schema         int                   `json:"schema"`
	Description    string                `json:"description"`
	UpstreamModule string                `json:"upstreamModule"`
	UpstreamCommit string                `json:"upstreamCommit"`
	GeneratedAtUTC string                `json:"generatedAtUtc"`
	FecData        []m2FecFrameKatData   `json:"fecData"`
	FecRepair      []m2FecFrameKatRepair `json:"fecRepair"`
	Nack           []m2FecFrameKatNack   `json:"nack"`
}

type m2FecFrameKatData struct {
	Name     string `json:"name"`
	Gen      uint32 `json:"gen"`
	Idx      uint16 `json:"idx"`
	InnerHex string `json:"innerHex"`
	WireHex  string `json:"wireHex"`
}

type m2FecFrameKatRepair struct {
	Name     string `json:"name"`
	Gen      uint32 `json:"gen"`
	K        uint16 `json:"k"`
	E        uint16 `json:"e"`
	Seed     uint32 `json:"seed"`
	CodedHex string `json:"codedHex"`
	PadTo    int    `json:"padTo"`
	WireHex  string `json:"wireHex"`
}

type m2FecFrameKatNack struct {
	Name    string               `json:"name"`
	Entries []m2FecFrameKatEntry `json:"entries"`
	PadTo   int                  `json:"padTo"`
	WireHex string               `json:"wireHex"`
}

type m2FecFrameKatEntry struct {
	Gen  uint32 `json:"gen"`
	Have uint16 `json:"have"`
	Try  uint8  `json:"try"`
}

func m2FecFrameKatHex(b []byte) string { return hex.EncodeToString(b) }

func m2FecFrameKatRepeat(b byte, n int) []byte {
	return bytes.Repeat([]byte{b}, n)
}

func m2FecFrameKatBuildNack(t *testing.T, entries []NackEntry, padTo int) []byte {
	t.Helper()
	wire, err := BuildNack(entries, padTo)
	if err != nil {
		t.Fatalf("BuildNack(padTo=%d): %v", padTo, err)
	}
	return wire
}

func TestGenerateM2FecFrameKAT(t *testing.T) {
	outPath := os.Getenv("M2_FEC_FRAME_KAT_OUT")
	if outPath == "" {
		t.Skip("set M2_FEC_FRAME_KAT_OUT to write m2-fec-frames-kat.json")
	}

	paddedInner, err := BuildData([]byte("payload"), 0x01020304, 50)
	if err != nil {
		t.Fatalf("BuildData(padded): %v", err)
	}
	minimalInner, err := BuildData([]byte("x"), 0xFFFFFFFF, 0)
	if err != nil {
		t.Fatalf("BuildData(minimal): %v", err)
	}
	keepaliveInner := BuildKeepalive(24)

	dataCases := []struct {
		name  string
		gen   uint32
		idx   uint16
		inner []byte
	}{
		{"padded-data-inner", 0x11223344, 0x0007, paddedInner},
		{"minimal-data-inner", 0x00000000, 0x0000, minimalInner},
		{"padded-keepalive-inner", 0x01020304, 0x0304, keepaliveInner},
		{"empty-inner", 0xA1B2C3D4, 0xFFFF, nil},
	}
	vectors := m2FecFrameKatVectors{
		Schema:         1,
		Description:    "Deterministic M2 outer FEC/NACK frame vectors emitted by the upstream Go frame builders at the pinned reference commit.",
		UpstreamModule: "github.com/AFK-in-RL/tsubasa",
		UpstreamCommit: m2FecFrameKatUpstreamCommit,
		GeneratedAtUTC: time.Now().UTC().Format(time.RFC3339Nano),
	}
	for _, c := range dataCases {
		wire := BuildFecData(c.gen, c.idx, c.inner)
		vectors.FecData = append(vectors.FecData, m2FecFrameKatData{
			Name: c.name, Gen: c.gen, Idx: c.idx,
			InnerHex: m2FecFrameKatHex(c.inner), WireHex: m2FecFrameKatHex(wire),
		})
	}

	repairCases := []struct {
		name  string
		gen   uint32
		k     uint16
		e     uint16
		seed  uint32
		coded []byte
		padTo int
	}{
		{"padded", 42, 8, 120, 0xCAFEBABE, m2FecFrameKatRepeat(0xAB, 120), 600},
		{"minimal", 0x11223344, 0xFFFF, 5, 0x01020304, []byte{0x10, 0x20, 0x30, 0x40, 0x50}, 0},
		{"empty-coded-padded", 0, 0, 0, 0xFFFFFFFF, nil, 20},
		{"padto-below-needed", 7, 3, 4, 9, []byte{0xDE, 0xAD, 0xBE, 0xEF}, 3},
		{"coded-exceeds-e", 9, 2, 3, 0x0A0B0C0D, []byte{1, 2, 3, 4, 5}, 0},
	}
	for _, c := range repairCases {
		wire := BuildFecRepair(c.gen, c.k, c.e, c.seed, c.coded, c.padTo)
		vectors.FecRepair = append(vectors.FecRepair, m2FecFrameKatRepair{
			Name: c.name, Gen: c.gen, K: c.k, E: c.e, Seed: c.seed,
			CodedHex: m2FecFrameKatHex(c.coded), PadTo: c.padTo, WireHex: m2FecFrameKatHex(wire),
		})
	}

	baseNacks := []NackEntry{
		{Gen: 0xFFFFFFFE, Have: 15, Try: 0},
		{Gen: 7, Have: 0, Try: 2},
		{Gen: 8, Have: 1023, Try: 255},
	}
	maxNacks := make([]NackEntry, 255)
	for i := range maxNacks {
		maxNacks[i] = NackEntry{Gen: uint32(i), Have: uint16(i * 17), Try: uint8(i)}
	}
	nackCases := []struct {
		name    string
		entries []NackEntry
		padTo   int
	}{
		{"padded", baseNacks, 64},
		{"minimal", baseNacks, 0},
		{"empty", nil, 0},
		{"empty-padded", nil, 16},
		{"zero-and-duplicates", []NackEntry{{Gen: 0, Have: 0, Try: 0}, {Gen: 7, Have: 3, Try: 1}, {Gen: 7, Have: 3, Try: 1}, {Gen: 0, Have: 65535, Try: 255}}, 0},
		{"max-entries", maxNacks, 0},
	}
	for _, c := range nackCases {
		wire := m2FecFrameKatBuildNack(t, c.entries, c.padTo)
		entries := make([]m2FecFrameKatEntry, len(c.entries))
		for i, e := range c.entries {
			entries[i] = m2FecFrameKatEntry{Gen: e.Gen, Have: e.Have, Try: e.Try}
		}
		vectors.Nack = append(vectors.Nack, m2FecFrameKatNack{
			Name: c.name, Entries: entries, PadTo: c.padTo, WireHex: m2FecFrameKatHex(wire),
		})
	}

	data, err := json.MarshalIndent(vectors, "", "  ")
	if err != nil {
		t.Fatalf("json.MarshalIndent: %v", err)
	}
	if err := os.MkdirAll(filepath.Dir(outPath), 0o755); err != nil {
		t.Fatalf("MkdirAll: %v", err)
	}
	if err := os.WriteFile(outPath, append(data, '\n'), 0o644); err != nil {
		t.Fatalf("WriteFile: %v", err)
	}
	t.Logf("wrote %s: fecData=%d fecRepair=%d nack=%d", outPath, len(vectors.FecData), len(vectors.FecRepair), len(vectors.Nack))
}
