package obfs

// Oracle-only generator for tests/TsubasaSharp.Obfs.Tests/Vectors/obfs-upstream-kat.json.
// It lives outside the repository copy of upstream. To regenerate:
//   1. Copy a pristine upstream checkout at commit 808c8d6b231d4e1fc29f75843717d72ce63227ff
//      into a gitignored temp dir (e.g. benchmarks/tmp/tsubasa-oracle-m4).
//   2. Copy this file into <temp>/internal/obfs/obfs_kat_generator_test.go.
//   3. From <temp>, run:
//        M4_OBFS_KAT_OUT=<repo>/tests/TsubasaSharp.Obfs.Tests/Vectors/obfs-upstream-kat.json \
//          go test ./internal/obfs -run TestGenerateM4ObfsKAT -count=1 -v
//      (If the local Go toolchain is older than go.mod's directive, run
//       `go mod edit -go=<local version>` in the TEMP copy only, with GOTOOLCHAIN=local.)
// No upstream source is copied into this repository. The fixed-nonce vectors call
// upstream's New (key derivation) and Obfuscator.xor (AES-256-CTR), applying the
// framing of upstream's wrap with given prefix/nonce instead of its random draws.
// The liveWrap vectors call the exported upstream Wrap directly.

import (
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"testing"
	"time"
)

const m4ObfsKatUpstreamCommit = "808c8d6b231d4e1fc29f75843717d72ce63227ff"

type m4ObfsKatFile struct {
	Schema         int               `json:"schema"`
	Description    string            `json:"description"`
	UpstreamModule string            `json:"upstreamModule"`
	UpstreamCommit string            `json:"upstreamCommit"`
	Generator      string            `json:"generator"`
	GeneratedAtUTC string            `json:"generatedAtUtc"`
	KeyDerivation  []m4ObfsKatKey    `json:"keyDerivation"`
	Vectors        []m4ObfsKatVector `json:"vectors"`
	LiveWrap       []m4ObfsKatLive   `json:"liveWrap"`
}

type m4ObfsKatKey struct {
	Name   string `json:"name"`
	PskHex string `json:"pskHex"`
	KeyHex string `json:"keyHex"`
}

type m4ObfsKatVector struct {
	Name         string `json:"name"`
	PrefixStyle  string `json:"prefixStyle"`
	PskHex       string `json:"pskHex"`
	PlaintextHex string `json:"plaintextHex"`
	PrefixHex    string `json:"prefixHex"`
	NonceHex     string `json:"nonceHex"`
	WrappedHex   string `json:"wrappedHex"`
}

type m4ObfsKatLive struct {
	Name         string `json:"name"`
	PrefixStyle  string `json:"prefixStyle"`
	PskHex       string `json:"pskHex"`
	PlaintextHex string `json:"plaintextHex"`
	WrappedHex   string `json:"wrappedHex"`
}

func m4ObfsKatHex(b []byte) string { return hex.EncodeToString(b) }

func m4ObfsKatPattern(n int) []byte {
	b := make([]byte, n)
	for i := range b {
		b[i] = byte(i*37 + 11)
	}
	return b
}

func m4ObfsKatDeriveKey(psk []byte) []byte {
	key := sha256.Sum256(append([]byte("tsubasa-obfs-v1\x00"), psk...))
	return key[:]
}

// m4ObfsKatWrapFixed mirrors the framing in upstream internal/obfs/obfs.go wrap
// (prefix, TLS header, nonce, body) with the random draws replaced by prefix and
// nonce, and applies upstream's Obfuscator.xor for the AES-256-CTR body.
func m4ObfsKatWrapFixed(o *Obfuscator, pkt, prefix, nonce []byte, mode Mode) []byte {
	out := make([]byte, overhead+len(pkt))
	if mode == ModeTLS {
		rlen := nonceLen + len(pkt)
		out[0], out[1], out[2] = 0x17, 0x03, 0x03
		out[3], out[4] = byte(rlen>>8), byte(rlen)
	} else {
		copy(out[:prefixLen], prefix)
	}
	copy(out[prefixLen:overhead], nonce)
	o.xor(nonce, out[overhead:], pkt)
	return out
}

func TestGenerateM4ObfsKAT(t *testing.T) {
	outPath := os.Getenv("M4_OBFS_KAT_OUT")
	if outPath == "" {
		t.Skip("set M4_OBFS_KAT_OUT to write obfs-upstream-kat.json")
	}

	psk := []byte("m4-obfs-upstream-oracle-psk-0123456789")
	fixedSizes := []int{0, 1, 12, 16, 17, 64, 100, 128, 1200, 1452, 2016, 2017, 4096, 4097}
	liveSizes := []int{0, 1, 100, 1200, 2017, 4096}

	file := m4ObfsKatFile{
		Schema:         1,
		Description:    "Deterministic Tsubasa outer-obfs vectors from the pinned upstream Go reference: fixed-nonce wrapping plus datagrams captured from its exported Wrap.",
		UpstreamModule: "github.com/AFK-in-RL/tsubasa",
		UpstreamCommit: m4ObfsKatUpstreamCommit,
		Generator:      "benchmarks/oracle-upstream/m4/obfs_kat_generator_test.go",
		GeneratedAtUTC: time.Now().UTC().Format(time.RFC3339),
	}

	keyCases := []struct {
		name string
		psk  []byte
	}{
		{"empty-psk", []byte{}},
		{"upstream-phrase", []byte("a sufficiently long pre-shared key for obfs")},
		{"pattern-32", m4ObfsKatPattern(32)},
		{"oracle-psk", psk},
	}
	for _, c := range keyCases {
		file.KeyDerivation = append(file.KeyDerivation, m4ObfsKatKey{
			Name: c.name, PskHex: m4ObfsKatHex(c.psk), KeyHex: m4ObfsKatHex(m4ObfsKatDeriveKey(c.psk)),
		})
	}

	styles := []struct {
		name string
		mode Mode
	}{
		{"random", ModePlain},
		{"tlsRecord", ModeTLS},
	}
	nonces := [][]byte{
		{0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b},
		{0xa0, 0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xab},
		{0x10, 0x32, 0x54, 0x76, 0x98, 0xba, 0xdc, 0xfe, 0xef, 0xcd, 0xab, 0x89},
		{0xff, 0xee, 0xdd, 0xcc, 0xbb, 0xaa, 0x99, 0x88, 0x77, 0x66, 0x55, 0x44},
	}
	prefixes := [][]byte{
		{0xde, 0xad, 0xbe, 0xef, 0x00},
		{0x00, 0x11, 0x22, 0x33, 0x44},
		{0x17, 0x03, 0x03, 0x00, 0x05}, // TLS-looking bytes under Random: upstream never interprets the prefix
		{0x80, 0x40, 0x20, 0x10, 0x08},
	}

	for si, style := range styles {
		o := New(psk, style.mode)
		for i, size := range fixedSizes {
			pkt := m4ObfsKatPattern(size)
			nonce := nonces[(i+si)%len(nonces)]
			prefix := prefixes[(i+si)%len(prefixes)]
			wrapped := m4ObfsKatWrapFixed(o, pkt, prefix, nonce, style.mode)

			// Self-check every vector with upstream's own Unwrap before recording it.
			got, err := o.Unwrap(wrapped)
			if err != nil || !bytes.Equal(got, pkt) {
				t.Fatalf("%s/%d: upstream Unwrap mismatch: err=%v", style.name, size, err)
			}
			recordedPrefix := wrapped[:prefixLen]
			if style.mode == ModePlain && !bytes.Equal(recordedPrefix, prefix) {
				t.Fatalf("%s/%d: random prefix not copied", style.name, size)
			}
			if style.mode == ModeTLS {
				rlen := int(wrapped[3])<<8 | int(wrapped[4])
				if rlen != nonceLen+size {
					t.Fatalf("%s/%d: TLS length %d != %d", style.name, size, rlen, nonceLen+size)
				}
			}

			file.Vectors = append(file.Vectors, m4ObfsKatVector{
				Name:         fmt.Sprintf("%s-payload-%d", style.name, size),
				PrefixStyle:  style.name,
				PskHex:       m4ObfsKatHex(psk),
				PlaintextHex: m4ObfsKatHex(pkt),
				PrefixHex:    m4ObfsKatHex(recordedPrefix),
				NonceHex:     m4ObfsKatHex(nonce),
				WrappedHex:   m4ObfsKatHex(wrapped),
			})
		}
	}

	for _, style := range styles {
		o := New(psk, style.mode)
		for _, size := range liveSizes {
			pkt := m4ObfsKatPattern(size)
			wrapped := o.Wrap(pkt) // upstream's real Wrap, with its own random prefix and nonce
			got, err := o.Unwrap(wrapped)
			if err != nil || !bytes.Equal(got, pkt) {
				t.Fatalf("live %s/%d: upstream round trip failed: err=%v", style.name, size, err)
			}
			if len(wrapped) != overhead+size {
				t.Fatalf("live %s/%d: wrapped length %d, want %d", style.name, size, len(wrapped), overhead+size)
			}
			if style.mode == ModeTLS {
				if wrapped[0] != 0x17 || wrapped[1] != 0x03 || wrapped[2] != 0x03 {
					t.Fatalf("live %s/%d: bad TLS prefix %x", style.name, size, wrapped[:3])
				}
				if int(wrapped[3])<<8|int(wrapped[4]) != nonceLen+size {
					t.Fatalf("live %s/%d: bad TLS length", style.name, size)
				}
			}
			file.LiveWrap = append(file.LiveWrap, m4ObfsKatLive{
				Name:         fmt.Sprintf("live-%s-payload-%d", style.name, size),
				PrefixStyle:  style.name,
				PskHex:       m4ObfsKatHex(psk),
				PlaintextHex: m4ObfsKatHex(pkt),
				WrappedHex:   m4ObfsKatHex(wrapped),
			})
		}
	}

	data, err := json.MarshalIndent(file, "", "  ")
	if err != nil {
		t.Fatalf("json.MarshalIndent: %v", err)
	}
	if err := os.MkdirAll(filepath.Dir(outPath), 0o755); err != nil {
		t.Fatalf("MkdirAll: %v", err)
	}
	if err := os.WriteFile(outPath, append(data, '\n'), 0o644); err != nil {
		t.Fatalf("WriteFile: %v", err)
	}
	t.Logf("wrote %s: keyDerivation=%d fixedVectors=%d liveWrap=%d", outPath, len(file.KeyDerivation), len(file.Vectors), len(file.LiveWrap))
}
