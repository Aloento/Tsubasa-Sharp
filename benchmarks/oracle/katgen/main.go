// Test-vector generator for Tsubasa-Sharp crypto primitives. This is benchmark/test tooling,
// not product code: it uses Go's standard-library ML-KEM (FIPS 203) and HKDF
// as an implementation independent of the C# BouncyCastle/.NET code.
package main

import (
    "crypto/hkdf"
    "crypto/mlkem"
    "crypto/sha256"
    "encoding/binary"
    "encoding/hex"
    "encoding/json"
    "fmt"
    "os"
    "path/filepath"
)

type mlKem768Vector struct {
    Note             string `json:"note"`
    SeedHex          string `json:"seedHex"`
    EncapsulationKeyHex string `json:"encapsulationKeyHex"`
    CiphertextHex    string `json:"ciphertextHex"`
    SharedSecretHex  string `json:"sharedSecretHex"`
}

type sessionKeyVector struct {
    Note                     string `json:"note"`
    PskHex                   string `json:"pskHex"`
    X25519SharedSecretHex    string `json:"x25519SharedSecretHex"`
    EphemeralClientPublicHex string `json:"ephemeralClientPublicHex"`
    EphemeralServerPublicHex string `json:"ephemeralServerPublicHex"`
    Version                  byte   `json:"version"`
    SharedCapabilities       uint64 `json:"sharedCapabilities"`
    ClientToServerKeyHex     string `json:"clientToServerKeyHex"`
    ServerToClientKeyHex     string `json:"serverToClientKeyHex"`
    ChainKeyHex              string `json:"chainKeyHex"`
    MlKemEncapsulationKeyHex string `json:"mlKemEncapsulationKeyHex"`
    MlKemCiphertextHex       string `json:"mlKemCiphertextHex"`
    MlKemSharedSecretHex     string `json:"mlKemSharedSecretHex"`
    UpgradedClientToServerKeyHex string `json:"upgradedClientToServerKeyHex"`
    UpgradedServerToClientKeyHex string `json:"upgradedServerToClientKeyHex"`
    HybridUpgradedClientToServerKeyHex string `json:"hybridUpgradedClientToServerKeyHex"`
    HybridUpgradedServerToClientKeyHex string `json:"hybridUpgradedServerToClientKeyHex"`
}

func mustHex(s string) []byte {
    b, err := hex.DecodeString(s)
    if err != nil { panic(err) }
    return b
}

func hexOf(b []byte) string { return hex.EncodeToString(b) }

func main() {
    outDir := "."
    if len(os.Args) > 1 { outDir = os.Args[1] }
    if err := os.MkdirAll(outDir, 0o755); err != nil { panic(err) }

    seed := make([]byte, 64)
    for i := range seed { seed[i] = byte(i) }
    dk, err := mlkem.NewDecapsulationKey768(seed)
    if err != nil { panic(err) }
    ek := dk.EncapsulationKey()
    ss, ct := ek.Encapsulate()
    kem := mlKem768Vector{
        Note: "Go 1.27.1 crypto/mlkem: fixed 64-byte seed (d||z); Encapsulate used crypto/rand once. FIPS 203 ML-KEM-768.",
        SeedHex: hexOf(seed), EncapsulationKeyHex: hexOf(ek.Bytes()),
        CiphertextHex: hexOf(ct), SharedSecretHex: hexOf(ss),
    }

    psk := make([]byte, 32)
    for i := range psk { psk[i] = byte(i) }
    dh := mustHex("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742") // RFC 7748 section 6.1
    ephC := mustHex("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a")
    ephS := mustHex("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f")
    version := byte(2)
    caps := uint64(0x19) // CapPQ|CapStream|CapDatagram

    prk, err := hkdf.Extract(sha256.New, dh, psk)
    if err != nil { panic(err) }
    transcript := append(append(append([]byte{}, ephC...), ephS...), version)
    ctx := append([]byte("v0|"), transcript...)
    c2s, err := hkdf.Expand(sha256.New, prk, "tsubasa key c2s "+string(ctx), 32)
    if err != nil { panic(err) }
    s2c, err := hkdf.Expand(sha256.New, prk, "tsubasa key s2c "+string(ctx), 32)
    if err != nil { panic(err) }
    capsLE := make([]byte, 8)
    binary.LittleEndian.PutUint64(capsLE, caps)
    chainInfo := append(append([]byte("tsubasa chain v1|"), transcript...), capsLE...)
    chain, err := hkdf.Expand(sha256.New, prk, string(chainInfo), 32)
    if err != nil { panic(err) }

    prk2, err := hkdf.Extract(sha256.New, ss, chain)
    if err != nil { panic(err) }
    expandUpgrade := func(h [32]byte) ([]byte, []byte) {
        pqCtx := append([]byte("pq v1|"), h[:]...)
        c2s, err := hkdf.Expand(sha256.New, prk2, "tsubasa key c2s "+string(pqCtx), 32)
        if err != nil { panic(err) }
        s2c, err := hkdf.Expand(sha256.New, prk2, "tsubasa key s2c "+string(pqCtx), 32)
        if err != nil { panic(err) }
        return c2s, s2c
    }
    // Ordinary two-phase upgrade (PROTOCOL.md section 6, link/pq.go): transcript = ek||ct, no label.
    rawTranscript := append(append([]byte{}, ek.Bytes()...), ct...)
    hRaw := sha256.Sum256(rawTranscript)
    upC2S, upS2C := expandUpgrade(hRaw)
    // One-round-trip hybrid handshake (crypto/hybrid.go): transcript = label||ek||ct.
    hybrid := append([]byte("tsubasa-hybrid-v1|"), rawTranscript...)
    hHybrid := sha256.Sum256(hybrid)
    hybC2S, hybS2C := expandUpgrade(hHybrid)

    session := sessionKeyVector{
        Note: "HKDF-SHA256 schedule from the v2 wire specification, computed with Go crypto/hkdf. Inputs bind RFC 7748 keys and the ML-KEM-768 vector above. upgraded* fields are the ordinary two-phase upgrade (sha256(ek||ct)); hybridUpgraded* add the tsubasa-hybrid-v1| transcript label.",
        PskHex: hexOf(psk), X25519SharedSecretHex: hexOf(dh),
        EphemeralClientPublicHex: hexOf(ephC), EphemeralServerPublicHex: hexOf(ephS),
        Version: version, SharedCapabilities: caps,
        ClientToServerKeyHex: hexOf(c2s), ServerToClientKeyHex: hexOf(s2c), ChainKeyHex: hexOf(chain),
        MlKemEncapsulationKeyHex: hexOf(ek.Bytes()), MlKemCiphertextHex: hexOf(ct), MlKemSharedSecretHex: hexOf(ss),
        UpgradedClientToServerKeyHex: hexOf(upC2S), UpgradedServerToClientKeyHex: hexOf(upS2C),
        HybridUpgradedClientToServerKeyHex: hexOf(hybC2S), HybridUpgradedServerToClientKeyHex: hexOf(hybS2C),
    }

    if err := writeJSON(filepath.Join(outDir, "mlkem768-kat.json"), kem); err != nil { panic(err) }
    if err := writeJSON(filepath.Join(outDir, "session-key-schedule.json"), session); err != nil { panic(err) }
    fmt.Println("wrote ML-KEM-768 and session-key vectors to", outDir)
    fmt.Println("ML-KEM shared secret:", hexOf(ss))
}

func writeJSON(path string, v any) error {
    b, err := json.MarshalIndent(v, "", "  ")
    if err != nil { return err }
    b = append(b, '\n')
    return os.WriteFile(path, b, 0o644)
}
