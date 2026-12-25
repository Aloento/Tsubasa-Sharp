package faketcp

// Oracle-only generator for tests/TsubasaSharp.FakeTcp.Tests/Vectors/faketcp-kat.json.
// It lives outside the repository's upstream copy. To regenerate:
//   1. Export upstream commit 808c8d6b231d4e1fc29f75843717d72ce63227ff into a
//      gitignored temp dir (e.g. benchmarks/tmp/tsubasa-oracle-faketcp).
//   2. Copy this file into <temp>/internal/faketcp/faketcp_kat_generator_test.go.
//   3. From <temp>, run:
//        FAKETCP_KAT_OUT=<repo>/tests/TsubasaSharp.FakeTcp.Tests/Vectors/faketcp-kat.json \
//          GOTOOLCHAIN=local go test ./internal/faketcp -run TestGenerateFakeTcpKAT -count=1 -v
//      If the local Go toolchain is older than go.mod's directive, run
//      `go mod edit -go=<local version>` in the TEMP copy only.
// No upstream source is copied into this repository: only the JSON emitted by
// this generator is committed (tests/TsubasaSharp.FakeTcp.Tests/Vectors/).

import (
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/netip"
	"os"
	"testing"
	"time"
)

const ftKatCommit = "808c8d6b231d4e1fc29f75843717d72ce63227ff"

type ftKatFile struct {
	Schema         int                `json:"schema"`
	Description    string             `json:"description"`
	UpstreamModule string             `json:"upstreamModule"`
	UpstreamCommit string             `json:"upstreamCommit"`
	Generator      string             `json:"generator"`
	GeneratedAtUTC string             `json:"generatedAtUtc"`
	Checksums      []ftKatChecksum    `json:"checksums"`
	TcpChecksums   []ftKatTcpChecksum `json:"tcpChecksums"`
	UdpChecksums   []ftKatUdpChecksum `json:"udpChecksums"`
	Packets        []ftKatPacket      `json:"packets"`
	Scenarios      []ftKatScenario    `json:"scenarios"`
	WindowVectors  []ftKatWindow      `json:"windowVectors"`
}

type ftKatChecksum struct {
	Name     string `json:"name"`
	DataHex  string `json:"dataHex"`
	Checksum int    `json:"checksum"`
}

type ftKatTcpChecksum struct {
	Name       string `json:"name"`
	SrcIP      string `json:"srcIp"`
	DstIP      string `json:"dstIp"`
	SegmentHex string `json:"segmentHex"`
	Checksum   int    `json:"checksum"`
}

type ftKatUdpChecksum struct {
	Name        string `json:"name"`
	SrcIP       string `json:"srcIp"`
	DstIP       string `json:"dstIp"`
	DatagramHex string `json:"datagramHex"` // checksum field zero
	Checksum    int    `json:"checksum"`
}

type ftKatPacket struct {
	Name         string `json:"name"`
	Hex          string `json:"hex"`
	SrcIP        string `json:"srcIp"`
	DstIP        string `json:"dstIp"`
	SrcPort      int    `json:"srcPort"`
	DstPort      int    `json:"dstPort"`
	Seq          uint32 `json:"seq"`
	Ack          uint32 `json:"ack"`
	Flags        uint8  `json:"flags"`
	Window       int    `json:"window"`
	Checksum     int    `json:"checksum"`
	ID           int    `json:"id"`
	TTL          int    `json:"ttl"`
	OptionsHex   string `json:"optionsHex"`
	PayloadHex   string `json:"payloadHex"`
	TotalLength  int    `json:"totalLength"`
}

type ftKatFlow struct {
	IP   string `json:"ip"`
	Port int    `json:"port"`
	ISN  uint32 `json:"isn"`
}

type ftKatStep struct {
	Actor       string   `json:"actor"`
	Op          string   `json:"op"`
	InputHex    string   `json:"inputHex,omitempty"`
	PayloadHex  string   `json:"payloadHex,omitempty"`
	SendHex     []string `json:"sendHex"`
	DeliverHex  []string `json:"deliverHex"`
	State       string   `json:"state"`
	Established bool     `json:"established"`
}

type ftKatScenario struct {
	Name        string       `json:"name"`
	Description string       `json:"description"`
	Client      ftKatFlow    `json:"client"`
	Server      ftKatFlow    `json:"server"`
	Steps       []ftKatStep  `json:"steps"`
}

type ftKatWindow struct {
	Name            string   `json:"name"`
	Target          string   `json:"target"`
	Stages          []int    `json:"stages"`
	PayloadSize     int      `json:"payloadSize"`
	SealPayloadHex  string   `json:"sealPayloadHex"`
	SealHex         []string `json:"sealHex"`
}

func ftHex(b []byte) string { return hex.EncodeToString(b) }

func ftEmptyOrHexList(pkts [][]byte) []string {
	out := make([]string, 0, len(pkts))
	for _, p := range pkts {
		out = append(out, ftHex(p))
	}
	return out
}

func ftOne(nilIfEmpty []byte) []string {
	if nilIfEmpty == nil {
		return []string{}
	}
	return []string{ftHex(nilIfEmpty)}
}

func ftStateName(s state) string {
	switch s {
	case stateInit:
		return "init"
	case stateSynSent:
		return "synSent"
	case stateSynRcvd:
		return "synRcvd"
	case stateEstab:
		return "estab"
	case stateClosed:
		return "closed"
	default:
		return "unknown"
	}
}

func ftPattern(n int) []byte {
	b := make([]byte, n)
	for i := range b {
		b[i] = byte(i*37 + 11)
	}
	return b
}

func ftNewFlow(ip string, port int, isn uint32) ftKatFlow {
	return ftKatFlow{IP: ip, Port: port, ISN: isn}
}

type ftKatRecorder struct {
	scenario ftKatScenario
}

func (r *ftKatRecorder) record(actor, op string, ep *Endpoint, input, payload []byte, send, deliver [][]byte) {
	r.scenario.Steps = append(r.scenario.Steps, ftKatStep{
		Actor:       actor,
		Op:          op,
		InputHex:    ftHex(input),
		PayloadHex:  ftHex(payload),
		SendHex:     ftEmptyOrHexList(send),
		DeliverHex:  ftEmptyOrHexList(deliver),
		State:       ftStateName(ep.st),
		Established: ep.st == stateEstab,
	})
}

func (r *ftKatRecorder) open(actor string, ep *Endpoint) []byte {
	pkt := ep.Open()
	var send [][]byte
	if pkt != nil {
		send = [][]byte{pkt}
	}
	r.record(actor, "open", ep, nil, nil, send, nil)
	return pkt
}

func (r *ftKatRecorder) on(actor string, ep *Endpoint, input []byte) ([][]byte, [][]byte) {
	send, deliver := ep.OnPacket(input)
	r.record(actor, "onPacket", ep, input, nil, send, deliver)
	return send, deliver
}

func (r *ftKatRecorder) seal(actor string, ep *Endpoint, payload []byte) []byte {
	pkt := ep.Seal(payload)
	var send [][]byte
	if pkt != nil {
		send = [][]byte{pkt}
	}
	r.record(actor, "seal", ep, nil, payload, send, nil)
	return pkt
}

func (r *ftKatRecorder) reset(actor string, ep *Endpoint) []byte {
	pkt := ep.Reset()
	var send [][]byte
	if pkt != nil {
		send = [][]byte{pkt}
	}
	r.record(actor, "reset", ep, nil, nil, send, nil)
	return pkt
}

func ftNewScenario(name, description string) (*ftKatRecorder, *Endpoint, *Endpoint) {
	c := ftNewFlow("10.0.0.1", 40000, 1000)
	s := ftNewFlow("10.0.0.2", 443, 5000)
	cli := NewEndpoint(cIP, 40000, sIP, 443, c.ISN, false)
	srv := NewEndpoint(sIP, 443, cIP, 40000, s.ISN, true)
	r := &ftKatRecorder{scenario: ftKatScenario{Name: name, Description: description, Client: c, Server: s}}
	return r, cli, srv
}

func ftHandshake(r *ftKatRecorder, cli, srv *Endpoint) {
	syn := r.open("client", cli)
	synack, _ := r.on("server", srv, syn)
	ack, _ := r.on("client", cli, synack[0])
	r.on("server", srv, ack[0])
}

func ftResetPacket(srcIP, dstIP [4]byte, srcPort, dstPort uint16, seq, ack uint32, flags uint8) []byte {
	return buildPacket(segment{
		srcIP: srcIP, dstIP: dstIP, srcPort: srcPort, dstPort: dstPort,
		seq: seq, ack: ack, flags: flags, ttl: 64,
	})
}

func ftPacketRecord(name string, pkt []byte) ftKatPacket {
	s, err := parsePacket(pkt)
	if err != nil {
		panic(err)
	}
	return ftKatPacket{
		Name:        name,
		Hex:         ftHex(pkt),
		SrcIP:       netip.AddrFrom4(s.srcIP).String(),
		DstIP:       netip.AddrFrom4(s.dstIP).String(),
		SrcPort:     int(s.srcPort),
		DstPort:     int(s.dstPort),
		Seq:         s.seq,
		Ack:         s.ack,
		Flags:       s.flags,
		Window:      int(s.window),
		Checksum:    int(binary.BigEndian.Uint16(pkt[20+16 : 20+18])),
		ID:          int(s.id),
		TTL:         int(s.ttl),
		OptionsHex:  ftHex(s.options),
		PayloadHex:  ftHex(s.payload),
		TotalLength: len(pkt),
	}
}

func ftScenarioHandshakeData() ftKatScenario {
	r, cli, srv := ftNewScenario("handshake-data-ordering", "Canonical handshake, data, duplicates, out-of-order delivery and monotonic ACK.")
	ftHandshake(r, cli, srv)

	h := r.seal("client", cli, []byte("hello"))
	r.on("server", srv, h)
	w := r.seal("server", srv, []byte("world!"))
	r.on("client", cli, w)

	p1 := r.seal("client", cli, []byte("ABCDE"))
	p2 := r.seal("client", cli, []byte("XYZ"))
	r.on("server", srv, p1)
	r.on("server", srv, p2)
	r.on("server", srv, p1) // duplicate is still delivered; ACK does not move

	s1 := r.seal("server", srv, []byte("first-segment"))
	s2 := r.seal("server", srv, []byte("second-segment-longer"))
	r.on("client", cli, s2) // out of order: ACK jumps to the highest end seen
	r.on("client", cli, s1) // late segment is delivered; ACK stays put
	r.on("client", cli, s2) // duplicate is delivered; ACK stays put
	r.seal("client", cli, []byte("after"))
	return r.scenario
}

func ftScenarioSynRetransmission() ftKatScenario {
	r, cli, srv := ftNewScenario("syn-retransmission", "Client Open retransmits SYN with a new IP ID; server resends an identical SYN-ACK.")
	syn1 := r.open("client", cli)
	syn2 := r.open("client", cli)
	sa1, _ := r.on("server", srv, syn1)
	r.on("server", srv, syn2)
	ack, _ := r.on("client", cli, sa1[0])
	r.on("server", srv, ack[0])
	r.open("client", cli) // nil after established
	return r.scenario
}

func ftScenarioRstEstablished() ftKatScenario {
	r, cli, srv := ftNewScenario("rst-established-window", "RFC 5961-style RST: expected closes, in-window off-by-one ACKs, outside is ignored.")
	ftHandshake(r, cli, srv)
	hello := r.seal("client", cli, []byte("hello"))
	r.on("server", srv, hello)
	next := uint32(1001 + 5)
	for _, seq := range []uint32{3, 0, next - 1, next + (1 << 30)} {
		r.on("server", srv, ftResetPacket(cIP, sIP, 40000, 443, seq, 5001, flagRST|flagACK))
	}
	r.on("server", srv, ftResetPacket(cIP, sIP, 40000, 443, next+100, 5001, flagRST|flagACK))
	still := r.seal("client", cli, []byte("still"))
	r.on("server", srv, still)
	r.on("server", srv, ftResetPacket(cIP, sIP, 40000, 443, next+5, 5001, flagRST|flagACK))
	r.seal("server", srv, []byte("x")) // nil after close
	r.on("server", srv, still)         // not delivered after close
	r.reset("server", srv)             // Reset still yields RST+ACK
	return r.scenario
}

func ftScenarioRstSynSent() ftKatScenario {
	r, cli, _ := ftNewScenario("rst-syn-sent", "A reset closes a client waiting for SYN-ACK only if it acknowledges our SYN.")
	r.open("client", cli)
	r.on("client", cli, ftResetPacket(sIP, cIP, 443, 40000, 0, 77, flagRST|flagACK))
	r.on("client", cli, ftResetPacket(sIP, cIP, 443, 40000, 0, 1001, flagRST|flagACK))
	r.open("client", cli) // nil after close
	return r.scenario
}

func ftScenarioRstSynRcvd() ftKatScenario {
	r, cli, srv := ftNewScenario("rst-syn-rcvd", "A server waiting for the final ACK closes only on a reset at the byte after the SYN.")
	syn := r.open("client", cli)
	r.on("server", srv, syn)
	r.on("server", srv, ftResetPacket(cIP, sIP, 40000, 443, 1000+(1<<20), 0, flagRST))
	r.on("server", srv, ftResetPacket(cIP, sIP, 40000, 443, 1001, 0, flagRST))
	return r.scenario
}

func ftScenarioNoOptions() ftKatScenario {
	r, cli, srv := ftNewScenario("no-options-peer", "A peer whose SYN has no options gets only MSS back and no window scale is agreed.")
	bareSyn := buildPacket(segment{srcIP: cIP, dstIP: sIP, srcPort: 40000, dstPort: 443, seq: 1000, flags: flagSYN, window: 0xFFFF, ttl: 64})
	r.on("server", srv, bareSyn)
	bareAck := buildPacket(segment{srcIP: cIP, dstIP: sIP, srcPort: 40000, dstPort: 443, seq: 1001, ack: 5001, flags: flagACK, window: 0xFFFF, ttl: 64})
	r.on("server", srv, bareAck)
	r.seal("server", srv, []byte("x"))

	r.open("client", cli)
	bareSynAck := buildPacket(segment{srcIP: sIP, dstIP: cIP, srcPort: 443, dstPort: 40000, seq: 5000, ack: 1001, flags: flagSYN | flagACK, window: 0xFFFF, ttl: 64})
	r.on("client", cli, bareSynAck)
	r.seal("client", cli, []byte("x"))
	return r.scenario
}

func ftScenarioResetApi() ftKatScenario {
	r, cli, srv := ftNewScenario("reset-api", "Reset emits RST+ACK; the peer closes when the reset is at the byte expected next.")
	ftHandshake(r, cli, srv)
	rst := r.reset("server", srv)
	r.on("client", cli, rst)
	r.seal("client", cli, []byte("x")) // nil after close
	r.on("client", cli, rst)           // ignored once closed
	return r.scenario
}

func ftScenarioNoHandshake() ftKatScenario {
	r, cli, srv := ftNewScenario("pre-handshake-guards", "Seal before establishment and data without a SYN are ignored.")
	r.seal("client", cli, []byte("early"))
	r.open("client", cli)
	r.on("server", srv, buildPacket(segment{srcIP: cIP, dstIP: sIP, srcPort: 40000, dstPort: 443, seq: 1001, ack: 0, flags: flagACK, ttl: 64}))
	r.on("server", srv, buildPacket(segment{srcIP: cIP, dstIP: sIP, srcPort: 40000, dstPort: 443, seq: 1001, ack: 0, flags: flagPSH | flagACK, payload: []byte("data"), ttl: 64}))
	return r.scenario
}

func ftWindowVectors() []ftKatWindow {
	stages := []int{20, 120, 400}
	makeOne := func(target string, targetIsClient bool) ftKatWindow {
		cli := NewEndpoint(cIP, 40000, sIP, 443, 1000, false)
		srv := NewEndpoint(sIP, 443, cIP, 40000, 5000, true)
		// Establish without recording.
		syn := cli.Open()
		sa, _ := srv.OnPacket(syn)
		ack, _ := cli.OnPacket(sa[0])
		srv.OnPacket(ack[0])
		w := ftKatWindow{
			Name:           target + "-window-stages",
			Target:         target,
			Stages:         stages,
			PayloadSize:    1000,
			SealPayloadHex: ftHex([]byte("x")),
		}
		for _, count := range stages {
			for i := 0; i < count; i++ {
				zero := make([]byte, 1000)
				var pkt []byte
				if targetIsClient {
					pkt = srv.Seal(zero)
					cli.OnPacket(pkt)
				} else {
					pkt = cli.Seal(zero)
					srv.OnPacket(pkt)
				}
			}
			var out []byte
			if targetIsClient {
				out = cli.Seal([]byte("x"))
			} else {
				out = srv.Seal([]byte("x"))
			}
			w.SealHex = append(w.SealHex, ftHex(out))
		}
		return w
	}
	return []ftKatWindow{makeOne("client", true), makeOne("server", false)}
}

func TestGenerateFakeTcpKAT(t *testing.T) {
	outPath := os.Getenv("FAKETCP_KAT_OUT")
	if outPath == "" {
		t.Skip("set FAKETCP_KAT_OUT to write faketcp-kat.json")
	}

	file := ftKatFile{
		Schema:         1,
		Description:    "Deterministic fake-TCP vectors from the pinned upstream Go reference: wire checksums, packet fields, Endpoint transcripts and window-growth seals.",
		UpstreamModule: "github.com/AFK-in-RL/tsubasa",
		UpstreamCommit: ftKatCommit,
		Generator:      "benchmarks/oracle-upstream/faketcp/faketcp_kat_generator_test.go",
		GeneratedAtUTC: time.Now().UTC().Format(time.RFC3339),
	}

	// Internet checksum vectors.
	lengths := []int{0, 1, 2, 3, 4, 5, 7, 8, 15, 16, 17, 31, 63, 64, 65, 127, 128, 129, 255, 256, 257, 1460, 4096}
	for _, n := range lengths {
		d := ftPattern(n)
		file.Checksums = append(file.Checksums, ftKatChecksum{
			Name: fmt.Sprintf("pattern-%d", n), DataHex: ftHex(d), Checksum: int(checksum(d)),
		})
	}
	for _, n := range []int{0, 1, 2, 3, 5, 7, 17, 63, 64, 65, 255} {
		d := make([]byte, n)
		for i := range d {
			d[i] = 0xFF
		}
		file.Checksums = append(file.Checksums, ftKatChecksum{
			Name: fmt.Sprintf("ff-%d", n), DataHex: ftHex(d), Checksum: int(checksum(d)),
		})
	}

	// TCP checksum vectors: a 20-byte TCP header with checksum zero plus payload.
	tcpSrc := [4]byte{192, 0, 2, 1}
	tcpDst := [4]byte{198, 51, 100, 2}
	for _, n := range []int{0, 1, 7, 8, 17, 64, 257} {
		hdr := make([]byte, 20)
		binary.BigEndian.PutUint16(hdr[0:2], 40000)
		binary.BigEndian.PutUint16(hdr[2:4], 443)
		binary.BigEndian.PutUint32(hdr[4:8], 0x11223344)
		binary.BigEndian.PutUint32(hdr[8:12], 0x55667788)
		hdr[12] = 5 << 4
		hdr[13] = flagPSH | flagACK
		binary.BigEndian.PutUint16(hdr[14:16], 64240)
		payload := ftPattern(n)
		seg := append(append([]byte{}, hdr...), payload...)
		file.TcpChecksums = append(file.TcpChecksums, ftKatTcpChecksum{
			Name:       fmt.Sprintf("tcp-pattern-%d", n),
			SrcIP:      netip.AddrFrom4(tcpSrc).String(),
			DstIP:      netip.AddrFrom4(tcpDst).String(),
			SegmentHex: ftHex(seg),
			Checksum:   int(tcpChecksum(tcpSrc, tcpDst, hdr, payload)),
		})
	}

	// UDP checksum vectors: 8-byte header with checksum zero + payload, summed with the pseudo-header.
	for _, n := range []int{0, 1, 5, 7, 8, 17, 64, 200} {
		payload := ftPattern(n)
		dgram := make([]byte, 8+n)
		binary.BigEndian.PutUint16(dgram[0:2], 40000)
		binary.BigEndian.PutUint16(dgram[2:4], 443)
		binary.BigEndian.PutUint16(dgram[4:6], uint16(len(dgram)))
		copy(dgram[8:], payload)
		pseudo := make([]byte, 12)
		copy(pseudo[0:4], tcpSrc[:])
		copy(pseudo[4:8], tcpDst[:])
		pseudo[9] = 17
		binary.BigEndian.PutUint16(pseudo[10:12], uint16(len(dgram)))
		concat := append(append([]byte{}, pseudo...), dgram...)
		sum := checksum(concat)
		if sum == 0 {
			sum = 0xFFFF
		}
		file.UdpChecksums = append(file.UdpChecksums, ftKatUdpChecksum{
			Name:        fmt.Sprintf("udp-pattern-%d", n),
			SrcIP:       netip.AddrFrom4(tcpSrc).String(),
			DstIP:       netip.AddrFrom4(tcpDst).String(),
			DatagramHex: ftHex(dgram),
			Checksum:    int(sum),
		})
	}

	// Canonical packet field vectors.
	{
		cli := NewEndpoint(cIP, 40000, sIP, 443, 1000, false)
		srv := NewEndpoint(sIP, 443, cIP, 40000, 5000, true)
		syn := cli.Open()
		file.Packets = append(file.Packets, ftPacketRecord("clientSyn", syn))
		sa, _ := srv.OnPacket(syn)
		file.Packets = append(file.Packets, ftPacketRecord("serverSynAck", sa[0]))
		ack, _ := cli.OnPacket(sa[0])
		file.Packets = append(file.Packets, ftPacketRecord("clientAck", ack[0]))
		srv.OnPacket(ack[0])
		hello := cli.Seal([]byte("hello"))
		file.Packets = append(file.Packets, ftPacketRecord("clientDataHello", hello))
		world := srv.Seal([]byte("world!"))
		file.Packets = append(file.Packets, ftPacketRecord("serverDataWorld", world))
		file.Packets = append(file.Packets, ftPacketRecord("serverReset", srv.Reset()))
	}

	file.Scenarios = []ftKatScenario{
		ftScenarioHandshakeData(),
		ftScenarioSynRetransmission(),
		ftScenarioRstEstablished(),
		ftScenarioRstSynSent(),
		ftScenarioRstSynRcvd(),
		ftScenarioNoOptions(),
		ftScenarioResetApi(),
		ftScenarioNoHandshake(),
	}
	file.WindowVectors = ftWindowVectors()

	data, err := json.MarshalIndent(file, "", "  ")
	if err != nil {
		t.Fatalf("json.MarshalIndent: %v", err)
	}
	data = append(data, '\n')
	if err := os.WriteFile(outPath, data, 0o644); err != nil {
		t.Fatalf("write %s: %v", outPath, err)
	}
	t.Logf("wrote FakeTcp KAT: %d checksums, %d tcp checksums, %d udp checksums, %d packets, %d scenarios, %d window vectors -> %s",
		len(file.Checksums), len(file.TcpChecksums), len(file.UdpChecksums), len(file.Packets), len(file.Scenarios), len(file.WindowVectors), outPath)
}

