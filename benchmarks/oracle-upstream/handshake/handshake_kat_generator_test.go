package crypto

// Oracle-only generator for tests/TsubasaSharp.Protocol.Tests/Vectors/handshake-kat.json.
// This file is intentionally kept outside the repository copy of upstream. To run it,
// copy it into benchmarks/tmp/tsubasa-oracle/crypto/, set HANDSHAKE_KAT_OUT to the vector path,
// and run: go test ./crypto -run TestGenerateHandshakeKAT -count=1 -v
// The vectors are generated with upstream internals (handshakeKey/newGCM/putFields,
// newSession, Session.Seal and internal/frame.BuildData), then validated with the
// exported upstream Initiator/Responder where randomness permits.

import (
	"bytes"
	"crypto/ecdh"
	"crypto/hkdf"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/AFK-in-RL/tsubasa/internal/frame"
)

type handshakeKatVectors struct {
	Schema          int           `json:"schema"`
	Description     string        `json:"description"`
	UpstreamModule  string        `json:"upstreamModule"`
	GeneratedAtUTC  string        `json:"generatedAtUtc"`
	PskHex          string        `json:"pskHex"`
	Normal          handshakeKatNormal   `json:"normal"`
	Refusal         handshakeKatRefusal  `json:"refusal"`
}

type handshakeKatNormal struct {
	InitiatorPrivateKeyHex string `json:"initiatorPrivateKeyHex"`
	InitiatorPublicKeyHex  string `json:"initiatorPublicKeyHex"`
	InitNonceHex           string `json:"initNonceHex"`
	InitTimestamp          int64  `json:"initTimestamp"`
	InitLength             int    `json:"initLength"`
	InitOfferMin           uint8  `json:"initOfferMin"`
	InitOfferMax           uint8  `json:"initOfferMax"`
	InitiatorCaps          uint64 `json:"initiatorCaps"`
	ResponderCaps          uint64 `json:"responderCaps"`
	InitPacketHex          string `json:"initPacketHex"`

	ServerPrivateKeyHex string `json:"serverPrivateKeyHex"`
	ServerPublicKeyHex  string `json:"serverPublicKeyHex"`
	ResponseNonceHex    string `json:"responseNonceHex"`
	ResponseTimestamp   int64  `json:"responseTimestamp"`
	ResponseLength      int    `json:"responseLength"`
	SessionId           uint32 `json:"sessionId"`
	ChosenVersion       uint8  `json:"chosenVersion"`
	SharedCaps          uint64 `json:"sharedCaps"`
	ResponsePacketHex   string `json:"responsePacketHex"`

	ClientToServerKeyHex string `json:"clientToServerKeyHex"`
	ServerToClientKeyHex string `json:"serverToClientKeyHex"`

	C2SPayloadHex  string `json:"c2sPayloadHex"`
	C2SSeq         uint32 `json:"c2sSeq"`
	C2SPadTo       int    `json:"c2sPadTo"`
	C2SFrameHex    string `json:"c2sFrameHex"`
	C2SPacket0Hex  string `json:"c2sPacket0Hex"`
	C2SPacket1Hex  string `json:"c2sPacket1Hex"`
	S2CPayloadHex  string `json:"s2cPayloadHex"`
	S2CSeq         uint32 `json:"s2cSeq"`
	S2CPadTo       int    `json:"s2cPadTo"`
	S2CFrameHex    string `json:"s2cFrameHex"`
	S2CPacket0Hex  string `json:"s2cPacket0Hex"`
}

type handshakeKatRefusal struct {
	InitiatorPrivateKeyHex   string `json:"initiatorPrivateKeyHex"`
	InitiatorPublicKeyHex    string `json:"initiatorPublicKeyHex"`
	InitNonceHex             string `json:"initNonceHex"`
	InitTimestamp            int64  `json:"initTimestamp"`
	InitLength               int    `json:"initLength"`
	InitOfferMin             uint8  `json:"initOfferMin"`
	InitOfferMax             uint8  `json:"initOfferMax"`
	InitiatorCaps            uint64 `json:"initiatorCaps"`
	InitPacketHex            string `json:"initPacketHex"`
	ResponderMin             uint8  `json:"responderMin"`
	ResponderMax             uint8  `json:"responderMax"`
	ResponderCaps            uint64 `json:"responderCaps"`
	RefusalEphemeralPublicHex string `json:"refusalEphemeralPublicHex"`
	ResponseNonceHex         string `json:"responseNonceHex"`
	ResponseTimestamp        int64  `json:"responseTimestamp"`
	ResponseLength           int    `json:"responseLength"`
	ResponsePacketHex        string `json:"responsePacketHex"`
}

func handshakeDeterministic(b byte, n int) []byte { return bytes.Repeat([]byte{b}, n) }
func handshakeHex(b []byte) string                 { return hex.EncodeToString(b) }

func handshakePrivateKey(t *testing.T, b byte) (*ecdh.PrivateKey, []byte) {
	t.Helper()
	priv, err := ecdh.X25519().NewPrivateKey(handshakeDeterministic(b, 32))
	if err != nil {
		t.Fatalf("NewPrivateKey: %v", err)
	}
	return priv, priv.PublicKey().Bytes()
}

func handshakeSealInit(t *testing.T, psk, ephC, nonce, plaintext []byte) []byte {
	t.Helper()
	aead, err := newGCM(handshakeKey(psk, ephC))
	if err != nil {
		t.Fatalf("init newGCM: %v", err)
	}
	out := make([]byte, 0, hsInitHead+len(plaintext)+tagSize)
	out = append(out, 0, 0, 0, 0)
	out = append(out, ephC...)
	out = append(out, nonce...)
	out = aead.Seal(out, nonce, plaintext, ephC)
	return out
}

func handshakeSealResponse(t *testing.T, psk, ephC, ephS, nonce, plaintext []byte) []byte {
	t.Helper()
	bind := concat(ephC, ephS)
	aead, err := newGCM(handshakeKey(psk, bind))
	if err != nil {
		t.Fatalf("response newGCM: %v", err)
	}
	out := make([]byte, 0, hsRespHead+len(plaintext)+tagSize)
	out = append(out, ephS...)
	out = append(out, nonce...)
	out = aead.Seal(out, nonce, plaintext, ephS)
	return out
}

func handshakeBuildInitPlaintext(t *testing.T, timestamp int64, versions []byte, caps Caps, totalLength int) []byte {
	t.Helper()
	pt := make([]byte, totalLength-hsInitHead-tagSize)
	binary.BigEndian.PutUint64(pt[0:8], uint64(timestamp))
	putFields(pt[8:], versions, caps)
	return pt
}

func handshakeBuildResponsePlaintext(t *testing.T, timestamp int64, sid uint32, versions []byte, caps Caps, totalLength int) []byte {
	t.Helper()
	pt := make([]byte, totalLength-hsRespHead-tagSize)
	binary.BigEndian.PutUint64(pt[0:8], uint64(timestamp))
	binary.BigEndian.PutUint32(pt[8:12], sid)
	putFields(pt[12:], versions, caps)
	return pt
}

func handshakeOpenDataWithRawKey(t *testing.T, key, wire, expectedPlaintext []byte) {
	t.Helper()
	if len(wire) < 12+16 {
		t.Fatalf("data wire too short: %d", len(wire))
	}
	sid := binary.BigEndian.Uint32(wire[0:4])
	if sid == 0 {
		t.Fatalf("data wire has zero sid")
	}
	ctr := binary.BigEndian.Uint64(wire[4:12])
	pt, err := func() ([]byte, error) {
		gcm, err := newGCM(key)
		if err != nil {
			return nil, err
		}
		return gcm.Open(nil, nonceFor(ctr), wire[12:], wire[:12])
	}()
	if err != nil {
		t.Fatalf("raw-key Open: %v", err)
	}
	if !bytes.Equal(pt, expectedPlaintext) {
		t.Fatalf("raw-key plaintext mismatch: got %x want %x", pt, expectedPlaintext)
	}
}

func TestGenerateHandshakeKAT(t *testing.T) {
	outPath := os.Getenv("HANDSHAKE_KAT_OUT")
	if outPath == "" {
		t.Skip("set HANDSHAKE_KAT_OUT to write handshake-kat.json")
	}
	now := time.Now().Unix()
	psk := handshakeDeterministic(0x11, keySize)

	// ---- normal handshake: version 2, highest common, caps 0x19 & 0x58 = 0x18 ----
	initPriv, initPub := handshakePrivateKey(t, 0x21)
	serverPriv, serverPub := handshakePrivateKey(t, 0x22)
	serverPrivKey, err := ecdh.X25519().NewPrivateKey(handshakeDeterministic(0x22, 32))
	if err != nil {
		t.Fatalf("server NewPrivateKey: %v", err)
	}
	if !bytes.Equal(serverPriv.PublicKey().Bytes(), serverPrivKey.PublicKey().Bytes()) {
		t.Fatalf("server public key mismatch")
	}
	initNonce := handshakeDeterministic(0x31, nonceSize)
	initTimestamp := now
	const initLength = 180
	const responseLength = 220
	iCaps := Capabilities // CapPQ | CapStream | CapDatagram
	rCaps := CapStream | CapDatagram | CapHops
	initPt := handshakeBuildInitPlaintext(t, initTimestamp, []byte{Version, Version}, iCaps, initLength)
	initWire := handshakeSealInit(t, psk, initPub, initNonce, initPt)
	if len(initWire) != initLength {
		t.Fatalf("init length: got %d want %d", len(initWire), initLength)
	}

	// Upstream exported Responder accepts our deterministic init (fresh state, current timestamp).
	rAuto := NewResponder(psk)
	rAuto.Speak(Version, Version)
	rAuto.Announce(rCaps)
	autoResp, autoSess, err := rAuto.Accept(initWire)
	if err != nil || autoResp == nil || autoSess == nil {
		t.Fatalf("upstream Responder.Accept deterministic init failed: resp=%v sess=%v err=%v", autoResp != nil, autoSess != nil, err)
	}

	respNonce := handshakeDeterministic(0x32, nonceSize)
	respTimestamp := now
	const sid uint32 = 0x12345678
	chosen := uint8(Version)
	respPt := handshakeBuildResponsePlaintext(t, respTimestamp, sid, []byte{chosen}, rCaps, responseLength)
	respWire := handshakeSealResponse(t, psk, initPub, serverPub, respNonce, respPt)
	if len(respWire) != responseLength {
		t.Fatalf("response length: got %d want %d", len(respWire), responseLength)
	}

	// Upstream Initiator with the fixed private key consumes our deterministic response.
	initAuto, err := NewInitiator(psk)
	if err != nil {
		t.Fatalf("NewInitiator: %v", err)
	}
	initAuto.priv = initPriv
	initAuto.Offer(Version, Version)
	initAuto.Announce(iCaps)
	clientSess, err := initAuto.Finish(respWire)
	if err != nil {
		t.Fatalf("upstream Initiator.Finish deterministic response failed: %v", err)
	}

	dh, err := initPriv.ECDH(serverPrivKey.PublicKey())
	if err != nil {
		t.Fatalf("ECDH: %v", err)
	}
	serverSess, err := newSession(psk, dh, initPub, serverPub, sid, false, chosen, rCaps, iCaps)
	if err != nil {
		t.Fatalf("newSession(server): %v", err)
	}
	shared := iCaps & rCaps
	if shared != 0x18 {
		t.Fatalf("unexpected shared caps: %#x", uint64(shared))
	}

	prk, err := hkdf.Extract(sha256.New, dh, psk)
	if err != nil {
		t.Fatalf("hkdf.Extract: %v", err)
	}
	transcript := concat(concat(append([]byte{}, initPub...), serverPub), []byte{chosen})
	c2s, err := hkdf.Expand(sha256.New, prk, "tsubasa key c2s v0|"+string(transcript), keySize)
	if err != nil {
		t.Fatalf("hkdf.Expand c2s: %v", err)
	}
	s2c, err := hkdf.Expand(sha256.New, prk, "tsubasa key s2c v0|"+string(transcript), keySize)
	if err != nil {
		t.Fatalf("hkdf.Expand s2c: %v", err)
	}

	c2sPayload := []byte("m1-kat-hello")
	s2cPayload := []byte("m1-kat-reply")
	const c2sSeq uint32 = 0x01020304
	const s2cSeq uint32 = 0x05060708
	const padTo = 32
	cFrame, err := frame.BuildData(c2sPayload, c2sSeq, padTo)
	if err != nil {
		t.Fatalf("frame.BuildData c2s: %v", err)
	}
	sFrame, err := frame.BuildData(s2cPayload, s2cSeq, padTo)
	if err != nil {
		t.Fatalf("frame.BuildData s2c: %v", err)
	}
	cPacket0 := clientSess.Seal(cFrame)
	cPacket1 := clientSess.Seal(cFrame)
	sPacket0 := serverSess.Seal(sFrame)

	if opened, err := serverSess.Open(cPacket0); err != nil || !bytes.Equal(opened, cFrame) {
		t.Fatalf("upstream serverSess.Open(cPacket0): %v", err)
	}
	if opened, err := serverSess.Open(cPacket1); err != nil || !bytes.Equal(opened, cFrame) {
		t.Fatalf("upstream serverSess.Open(cPacket1): %v", err)
	}
	if opened, err := clientSess.Open(sPacket0); err != nil || !bytes.Equal(opened, sFrame) {
		t.Fatalf("upstream clientSess.Open(sPacket0): %v", err)
	}
	if got := binary.BigEndian.Uint64(cPacket0[4:12]); got != 0 {
		t.Fatalf("c2s packet0 counter: got %d", got)
	}
	if got := binary.BigEndian.Uint64(cPacket1[4:12]); got != 1 {
		t.Fatalf("c2s packet1 counter: got %d", got)
	}
	if got := binary.BigEndian.Uint64(sPacket0[4:12]); got != 0 {
		t.Fatalf("s2c packet0 counter: got %d", got)
	}
	handshakeOpenDataWithRawKey(t, c2s, cPacket0, cFrame)
	handshakeOpenDataWithRawKey(t, c2s, cPacket1, cFrame)
	handshakeOpenDataWithRawKey(t, s2c, sPacket0, sFrame)

	// ---- refusal: initiator offers 1..1, responder speaks 2..3; authenticated sid=0 response ----
	initPriv2, initPub2 := handshakePrivateKey(t, 0x41)
	initNonce2 := handshakeDeterministic(0x51, nonceSize)
	const refusalInitLength = 160
	const refusalResponseLength = 160
	const refusalPeerMin uint8 = 1
	const refusalPeerMax uint8 = 1
	const refusalMin uint8 = 2
	const refusalMax uint8 = 3
	refusalInitTimestamp := now
	refusalInitPt := handshakeBuildInitPlaintext(t, refusalInitTimestamp, []byte{refusalPeerMin, refusalPeerMax}, 0, refusalInitLength)
	refusalInitWire := handshakeSealInit(t, psk, initPub2, initNonce2, refusalInitPt)
	// Confirm the peer version choice is outside our range: upstream says VersionError; upstream accept emits a refusal.
	rRef := NewResponder(psk)
	rRef.Speak(refusalMin, refusalMax)
	rRef.Announce(rCaps)
	refAutoResp, refAutoSess, err := rRef.Accept(refusalInitWire)
	var versionErr *VersionError
	if refAutoResp == nil || refAutoSess != nil || !errors.As(err, &versionErr) {
		t.Fatalf("upstream refusal behavior unexpected: resp=%v sess=%v err=%v", refAutoResp != nil, refAutoSess, err)
	}
	refusalEph := handshakeDeterministic(0x61, pubSize)
	refusalRespNonce := handshakeDeterministic(0x52, nonceSize)
	refusalRespTimestamp := now
	refusalRespPt := handshakeBuildResponsePlaintext(t, refusalRespTimestamp, 0, []byte{refusalMin, refusalMax}, rCaps, refusalResponseLength)
	refusalRespWire := handshakeSealResponse(t, psk, initPub2, refusalEph, refusalRespNonce, refusalRespPt)
	if len(refusalRespWire) != refusalResponseLength {
		t.Fatalf("refusal response length: %d", len(refusalRespWire))
	}
	initRef, err := NewInitiator(psk)
	if err != nil {
		t.Fatalf("NewInitiator refusal: %v", err)
	}
	initRef.priv = initPriv2
	initRef.Offer(refusalPeerMin, refusalPeerMax)
	initRef.Announce(0)
	_, err = initRef.Finish(refusalRespWire)
	versionErr = nil
	if !errors.As(err, &versionErr) {
		t.Fatalf("upstream Finish refusal error: got %v want *VersionError", err)
	}
	if versionErr.PeerMin != refusalMin || versionErr.PeerMax != refusalMax || versionErr.Min != refusalPeerMin || versionErr.Max != refusalPeerMax {
		t.Fatalf("upstream refusal version ranges unexpected: %+v", versionErr)
	}

	vectors := handshakeKatVectors{
		Schema:         1,
		Description:    "Deterministic handshake KAT vectors generated from upstream Go oracle crypto internals. Handshake keys/fields/caps/session packets: normal version 2 with caps 0x19 & 0x58 = 0x18; refusal offer 1..1 vs responder 2..3.",
		UpstreamModule: "github.com/AFK-in-RL/tsubasa",
		GeneratedAtUTC: time.Now().UTC().Format(time.RFC3339Nano),
		PskHex:         handshakeHex(psk),
		Normal: handshakeKatNormal{
			InitiatorPrivateKeyHex: handshakeHex(handshakeDeterministic(0x21, 32)),
			InitiatorPublicKeyHex:  handshakeHex(initPub),
			InitNonceHex:           handshakeHex(initNonce),
			InitTimestamp:          initTimestamp,
			InitLength:             initLength,
			InitOfferMin:           Version,
			InitOfferMax:           Version,
			InitiatorCaps:          uint64(iCaps),
			ResponderCaps:          uint64(rCaps),
			InitPacketHex:          handshakeHex(initWire),
			ServerPrivateKeyHex:    handshakeHex(handshakeDeterministic(0x22, 32)),
			ServerPublicKeyHex:     handshakeHex(serverPub),
			ResponseNonceHex:       handshakeHex(respNonce),
			ResponseTimestamp:      respTimestamp,
			ResponseLength:         responseLength,
			SessionId:              sid,
			ChosenVersion:          chosen,
			SharedCaps:             uint64(shared),
			ResponsePacketHex:      handshakeHex(respWire),
			ClientToServerKeyHex:   handshakeHex(c2s),
			ServerToClientKeyHex:   handshakeHex(s2c),
			C2SPayloadHex:          handshakeHex(c2sPayload),
			C2SSeq:                 c2sSeq,
			C2SPadTo:               padTo,
			C2SFrameHex:            handshakeHex(cFrame),
			C2SPacket0Hex:          handshakeHex(cPacket0),
			C2SPacket1Hex:          handshakeHex(cPacket1),
			S2CPayloadHex:          handshakeHex(s2cPayload),
			S2CSeq:                 s2cSeq,
			S2CPadTo:               padTo,
			S2CFrameHex:            handshakeHex(sFrame),
			S2CPacket0Hex:          handshakeHex(sPacket0),
		},
		Refusal: handshakeKatRefusal{
			InitiatorPrivateKeyHex:    handshakeHex(handshakeDeterministic(0x41, 32)),
			InitiatorPublicKeyHex:     handshakeHex(initPub2),
			InitNonceHex:              handshakeHex(initNonce2),
			InitTimestamp:             refusalInitTimestamp,
			InitLength:                refusalInitLength,
			InitOfferMin:              refusalPeerMin,
			InitOfferMax:              refusalPeerMax,
			InitiatorCaps:             0,
			InitPacketHex:             handshakeHex(refusalInitWire),
			ResponderMin:              refusalMin,
			ResponderMax:              refusalMax,
			ResponderCaps:             uint64(rCaps),
			RefusalEphemeralPublicHex: handshakeHex(refusalEph),
			ResponseNonceHex:          handshakeHex(refusalRespNonce),
			ResponseTimestamp:         refusalRespTimestamp,
			ResponseLength:            refusalResponseLength,
			ResponsePacketHex:         handshakeHex(refusalRespWire),
		},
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
	t.Logf("wrote %s: normal init=%d response=%d c2s=%d s2c=%d; refusal response=%d", outPath, len(initWire), len(respWire), len(cPacket0), len(sPacket0), len(refusalRespWire))
	fmt.Printf("handshake KAT vectors written: %s\n", outPath)
}
