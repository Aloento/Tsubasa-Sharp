// M0 benchmark oracle, run from a temporary copy of the read-only upstream
// repository. It is benchmark/test tooling only, not product code: the same
// synthetic generation as src/TsubasaSharp.Benchmarks, using upstream
// internal/vaes and internal/fec directly.
package main

import (
    "crypto/cipher"
    "encoding/json"
    "flag"
    "fmt"
    "os"
    "path/filepath"
    "runtime"
    "time"

    "github.com/AFK-in-RL/tsubasa/internal/fec"
    "github.com/AFK-in-RL/tsubasa/internal/vaes"
)

type sample struct {
    Index int `json:"index"`
    Seconds float64 `json:"seconds"`
    Iterations int64 `json:"iterations"`
    LogicalGBps float64 `json:"logicalGBps"`
    SealedGBps float64 `json:"sealedGBps"`
    NsPerIteration float64 `json:"nsPerIteration"`
}

type workloadDesc struct {
    Sources int `json:"sources"`
    Repairs int `json:"repairs"`
    PayloadBytes int `json:"payloadBytes"`
    SealedBytes int `json:"sealedBytes"`
    AadBytes int `json:"aadBytes"`
    NonceBytes int `json:"nonceBytes"`
    SymbolBytes int `json:"symbolBytes"`
    WarmupMs int `json:"warmupMs"`
    MeasureMs int `json:"measureMs"`
    WarmupIterations int64 `json:"warmupIterations"`
    EncryptEverySource bool `json:"encryptEverySource"`
}

type componentResult struct {
    Name string `json:"name"`
    Iterations int64 `json:"iterations"`
    MedianLogicalGBps float64 `json:"medianLogicalGBps"`
    MinNsPerIteration float64 `json:"minNsPerIteration"`
    MaxNsPerIteration float64 `json:"maxNsPerIteration"`
}

type result struct {
    Kind string `json:"kind"`
    Mode string `json:"mode"`
    Components []componentResult `json:"components,omitempty"`
    Implementation string `json:"implementation"`
    Commit string `json:"commit"`
    GoVersion string `json:"goVersion"`
    OS string `json:"os"`
    Arch string `json:"arch"`
    GOMAXPROCS int `json:"gomaxprocs"`
    VaesWidth int `json:"vaesWidth"`
    FecKernel string `json:"fecKernel"`
    Workload *workloadDesc `json:"workload,omitempty"`
    Samples []sample `json:"samples,omitempty"`
    Digest string `json:"digest"`
    MedianLogicalGBps float64 `json:"medianLogicalGBps,omitempty"`
    MinLogicalGBps float64 `json:"minLogicalGBps,omitempty"`
    MaxLogicalGBps float64 `json:"maxLogicalGBps,omitempty"`
    MedianSealedGBps float64 `json:"medianSealedGBps,omitempty"`
    MedianNsPerIteration float64 `json:"medianNsPerIteration,omitempty"`
    IterationsPerTrial int `json:"iterationsPerTrial,omitempty"`
    Trials int `json:"trials,omitempty"`
    AllocatedBytesPerTrial []uint64 `json:"allocatedBytesPerTrial,omitempty"`
    MallocsPerTrial []uint64 `json:"mallocsPerTrial,omitempty"`
    AllocatedBytesPerIteration float64 `json:"allocatedBytesPerIteration,omitempty"`
    MallocsPerIteration float64 `json:"mallocsPerIteration,omitempty"`
}

type workload struct {
    sources, repairs, payload, sealed, symbol int
    plain [][]byte
    slots [][]byte
    fecFrames [][]byte
    key, nonce, aad []byte
    gcm cipher.AEAD
    enc *fec.Encoder
    sink byte
    lastCoded [][]byte
}

func newWorkload(sources, repairs, payload int) (*workload, error) {
    w := &workload{sources: sources, repairs: repairs, payload: payload, sealed: payload + 16, symbol: payload + 18}
    w.key, w.nonce, w.aad = make([]byte, 32), make([]byte, 12), make([]byte, 16)
    for i := range w.key { w.key[i] = byte(i*7 + 1) }
    for i := range w.nonce { w.nonce[i] = byte(0xA0 + i) }
    for i := range w.aad { w.aad[i] = byte(i*13 + 5) }
    gcm, err := vaes.NewGCM(w.key)
    if err != nil { return nil, err }
    w.gcm = gcm
    w.plain = make([][]byte, sources)
    w.slots = make([][]byte, sources)
    w.fecFrames = make([][]byte, sources)
    for i := 0; i < sources; i++ {
        pt := make([]byte, payload)
        for j := range pt { pt[j] = byte((i*31 + j*7 + 3) & 0xFF) }
        w.plain[i] = pt
        w.slots[i] = make([]byte, 0, w.sealed)
        w.fecFrames[i] = gcm.Seal(nil, w.nonce, pt, w.aad)
    }
    w.enc = fec.NewEncoder()
    return w, nil
}

func (w *workload) iterate() {
    for i := 0; i < w.sources; i++ {
        w.slots[i] = w.gcm.Seal(w.slots[i][:0], w.nonce, w.plain[i], w.aad)
    }
    for i := 0; i < w.sources; i++ { w.enc.AddSource(w.slots[i]) }
    _, coded := w.enc.Seal(w.repairs)
    w.lastCoded = coded
    if len(coded) > 0 { w.sink ^= coded[len(coded)-1][len(coded[len(coded)-1])-1] }
}

func (w *workload) digest() string {
    w.iterate()
    h := uint64(14695981039346656037)
    for i := 0; i < w.sources; i++ {
        for _, b := range w.slots[i] { h = (h ^ uint64(b)) * 1099511628211 }
    }
    for _, c := range w.lastCoded {
        for _, b := range c { h = (h ^ uint64(b)) * 1099511628211 }
    }
    return fmt.Sprintf("%016x", h)
}

func (w *workload) iterateAeadOnly() {
    for i := 0; i < w.sources; i++ {
        w.slots[i] = w.gcm.Seal(w.slots[i][:0], w.nonce, w.plain[i], w.aad)
    }
}

func (w *workload) iterateFecOnly() {
    for i := 0; i < w.sources; i++ { w.enc.AddSource(w.fecFrames[i]) }
    _, coded := w.enc.Seal(w.repairs)
    if len(coded) > 0 { w.sink ^= coded[len(coded)-1][len(coded[len(coded)-1])-1] }
}

func measureKind(w *workload, milliseconds int, kind int) int64 {
    start := time.Now()
    deadline := start.Add(time.Duration(milliseconds) * time.Millisecond)
    var iterations int64
    for {
        for j := 0; j < 16; j++ {
            if kind == 0 { w.iterateAeadOnly() } else if kind == 1 { w.iterateFecOnly() } else { w.iterate() }
        }
        iterations += 16
        if !time.Now().Before(deadline) { break }
    }
    return iterations
}

func measure(w *workload, milliseconds int) int64 {
    start := time.Now()
    duration := time.Duration(milliseconds) * time.Millisecond
    deadline := start.Add(duration)
    var iterations int64
    for {
        for j := 0; j < 16; j++ { w.iterate() }
        iterations += 16
        if !time.Now().Before(deadline) { break }
    }
    return iterations
}

func median(v []float64) float64 {
    s := append([]float64(nil), v...)
    for i := 1; i < len(s); i++ { for j := i; j > 0 && s[j] < s[j-1]; j-- { s[j], s[j-1] = s[j-1], s[j] } }
    if len(s)%2 == 1 { return s[len(s)/2] }
    return (s[len(s)/2-1] + s[len(s)/2]) / 2
}

func main() {
    mode := flag.String("mode", "hotloop", "hotloop or alloc")
    sources := flag.Int("sources", 16, "source packets per generation")
    repairs := flag.Int("repairs", 4, "repair symbols per generation")
    payload := flag.Int("payload", 1200, "plaintext bytes per source packet")
    warmupMs := flag.Int("warmup-ms", 1500, "warmup milliseconds")
    measureMs := flag.Int("measure-ms", 3000, "measured milliseconds per sample")
    samples := flag.Int("samples", 5, "measured samples")
    allocIterations := flag.Int("allocation-iterations", 2000, "iterations per allocation trial")
    commit := flag.String("commit", os.Getenv("TSUBASA_COMMIT"), "commit hash to record")
    jsonPath := flag.String("json", "", "output JSON file")
    flag.Parse()
    if *commit == "" { *commit = "unknown" }
    runtime.GOMAXPROCS(1)
    runtime.LockOSThread()

    w, err := newWorkload(*sources, *repairs, *payload)
    if err != nil { fmt.Fprintln(os.Stderr, err); os.Exit(2) }

    res := result{Kind: "go-upstream-oracle", Mode: *mode, Implementation: "upstream internal/vaes + internal/fec", Commit: *commit,
        GoVersion: runtime.Version(), OS: runtime.GOOS, Arch: runtime.GOARCH, GOMAXPROCS: runtime.GOMAXPROCS(0),
        VaesWidth: vaes.M0Width(), FecKernel: fec.Kernel()}

    if *mode == "hotloop" {
        warmupIters := measure(w, *warmupMs)
        dw, _ := newWorkload(*sources, *repairs, *payload)
        res.Digest = dw.digest()
        list := make([]sample, 0, *samples)
        for s := 0; s < *samples; s++ {
            start := time.Now()
            iterations := measure(w, *measureMs)
            elapsed := time.Since(start)
            secs := elapsed.Seconds()
            logical := float64(iterations) * float64(*sources) * float64(*payload)
            sealed := float64(iterations) * float64(*sources) * float64(*payload+16)
            list = append(list, sample{Index: s, Seconds: secs, Iterations: iterations, LogicalGBps: logical / secs / 1e9,
                SealedGBps: sealed / secs / 1e9, NsPerIteration: secs * 1e9 / float64(iterations)})
        }
        logicals, sealeds, ns := make([]float64, len(list)), make([]float64, len(list)), make([]float64, len(list))
        for i, s := range list { logicals[i], sealeds[i], ns[i] = s.LogicalGBps, s.SealedGBps, s.NsPerIteration }
        res.Workload = &workloadDesc{Sources: *sources, Repairs: *repairs, PayloadBytes: *payload, SealedBytes: *payload + 16,
            AadBytes: 16, NonceBytes: 12, SymbolBytes: *payload + 18, WarmupMs: *warmupMs, MeasureMs: *measureMs,
            WarmupIterations: warmupIters, EncryptEverySource: true}
        res.Samples = list
        res.MedianLogicalGBps, res.MinLogicalGBps, res.MaxLogicalGBps = median(logicals), logicals[0], logicals[0]
        for _, x := range logicals { if x < res.MinLogicalGBps { res.MinLogicalGBps = x }; if x > res.MaxLogicalGBps { res.MaxLogicalGBps = x } }
        res.MedianSealedGBps, res.MedianNsPerIteration = median(sealeds), median(ns)
    } else if *mode == "components" {
        names := []string{"aead-only", "fec-only", "combined"}
        for c, name := range names {
            measureKind(w, *warmupMs, c)
            logicals, ns := make([]float64, *samples), make([]float64, *samples)
            var iterations int64
            for s := 0; s < *samples; s++ {
                start := time.Now()
                iterations = measureKind(w, *measureMs, c)
                elapsed := time.Since(start)
                secs := elapsed.Seconds()
                logicals[s] = float64(iterations) * float64(*sources) * float64(*payload) / secs / 1e9
                ns[s] = secs * 1e9 / float64(iterations)
            }
            comp := componentResult{Name: name, Iterations: iterations, MedianLogicalGBps: median(logicals), MinNsPerIteration: ns[0], MaxNsPerIteration: ns[0]}
            for _, x := range ns { if x < comp.MinNsPerIteration { comp.MinNsPerIteration = x }; if x > comp.MaxNsPerIteration { comp.MaxNsPerIteration = x } }
            res.Components = append(res.Components, comp)
        }
        dw, _ := newWorkload(*sources, *repairs, *payload)
        res.Digest = dw.digest()
    } else if *mode == "alloc" {
        measure(w, *warmupMs)
        res.IterationsPerTrial, res.Trials = *allocIterations, *samples
        var before, after runtime.MemStats
        var sumBytes, sumMallocs uint64
        for t := 0; t < *samples; t++ {
            runtime.GC()
            runtime.ReadMemStats(&before)
            for i := 0; i < *allocIterations; i++ { w.iterate() }
            runtime.ReadMemStats(&after)
            bytesDelta, mallocDelta := after.TotalAlloc-before.TotalAlloc, after.Mallocs-before.Mallocs
            res.AllocatedBytesPerTrial = append(res.AllocatedBytesPerTrial, bytesDelta)
            res.MallocsPerTrial = append(res.MallocsPerTrial, mallocDelta)
            sumBytes += bytesDelta; sumMallocs += mallocDelta
        }
        res.AllocatedBytesPerIteration = float64(sumBytes) / float64(*allocIterations**samples)
        res.MallocsPerIteration = float64(sumMallocs) / float64(*allocIterations**samples)
        dw, _ := newWorkload(*sources, *repairs, *payload)
        res.Digest = dw.digest()
    } else {
        fmt.Fprintln(os.Stderr, "unknown mode", *mode); os.Exit(2)
    }

    out, err := json.MarshalIndent(res, "", "  ")
    if err != nil { fmt.Fprintln(os.Stderr, err); os.Exit(2) }
    out = append(out, '\n')
    if *jsonPath == "" { os.Stdout.Write(out) } else {
        abs, _ := filepath.Abs(*jsonPath)
        if err := os.MkdirAll(filepath.Dir(abs), 0o755); err != nil { fmt.Fprintln(os.Stderr, err); os.Exit(2) }
        if err := os.WriteFile(abs, out, 0o644); err != nil { fmt.Fprintln(os.Stderr, err); os.Exit(2) }
        fmt.Println("wrote", abs)
    }
}
