// Test-only harness: the pinned upstream relay.Client opens a CapStream stream to a relay
// (normally Tsubasa-Sharp's `relay` command) and echoes bytes through a local TCP echo server.
// This is our own interoperability driver; it is not product code and links the pinned
// upstream module only in the build output under the harness work directory.
package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"time"

	"github.com/AFK-in-RL/tsubasa/crypto"
	"github.com/AFK-in-RL/tsubasa/relay"
	"github.com/AFK-in-RL/tsubasa/sizing"
)

func main() {
	server := flag.String("server", "", "relay UDP address host:port")
	password := flag.String("password", "", "shared password")
	size := flag.Int("size", 131072, "payload bytes")
	timeout := flag.Duration("timeout", 40*time.Second, "overall timeout")
	flag.Parse()
	if *server == "" || *password == "" || *size <= 0 {
		fmt.Fprintln(os.Stderr, "usage: upstream-stream-client -server host:port -password PW [-size N] [-timeout D]")
		os.Exit(2)
	}
	if err := run(*server, *password, *size, *timeout); err != nil {
		fmt.Fprintln(os.Stderr, "INTEROP FAIL:", err)
		os.Exit(1)
	}
}

func tcpEcho() (net.Listener, func()) {
	ln, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		panic(err)
	}
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func(c net.Conn) {
				defer c.Close()
				_, _ = io.Copy(c, c)
				if tc, ok := c.(*net.TCPConn); ok {
					_ = tc.CloseWrite()
				}
			}(c)
		}
	}()
	return ln, func() { _ = ln.Close() }
}

func payloadOf(n int) []byte {
	b := make([]byte, n)
	for i := range b {
		b[i] = byte((i*31 + (i>>8)*17 + 0x5A) & 0xFF)
	}
	return b
}

func run(server, password string, size int, timeout time.Duration) error {
	psk := crypto.DerivePSK(password)
	if len(psk) != crypto.PSKSize {
		return fmt.Errorf("derived PSK has length %d", len(psk))
	}
	serverAddr, err := net.ResolveUDPAddr("udp4", server)
	if err != nil {
		return fmt.Errorf("resolve server: %w", err)
	}
	local, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 0})
	if err != nil {
		return fmt.Errorf("local app socket: %w", err)
	}
	defer local.Close()
	ln, closeEcho := tcpEcho()
	defer closeEcho()
	target := ln.Addr().String()
	logf := log.New(os.Stderr, "upstream-client ", log.Lmsgprefix)
	cfg := relay.Config{
		PSK: psk, MaxWire: 1452, Policy: sizing.Auto, Transport: "udp", Streams: true, Logger: logf,
	}
	ctx, cancel := context.WithTimeout(context.Background(), timeout)
	defer cancel()
	c := relay.NewClient(local, serverAddr, cfg, 0)
	start := time.Now()
	if err := c.Start(ctx); err != nil {
		return fmt.Errorf("start upstream client: %w", err)
	}
	fmt.Printf("upstream client started in %d ms; streams=%v\n", time.Since(start).Milliseconds(), c.StreamsAvailable())
	if !c.StreamsAvailable() {
		return errors.New("server did not negotiate CapStream with the upstream client")
	}
	conn, err := c.OpenStream(target)
	if err != nil {
		return fmt.Errorf("open stream: %w", err)
	}
	defer conn.Close()
	payload := payloadOf(size)
	began := time.Now()
	if _, err := conn.Write(payload); err != nil {
		return fmt.Errorf("write payload: %w", err)
	}
	half, ok := conn.(interface{ CloseWrite() error })
	if !ok {
		return errors.New("upstream stream has no CloseWrite")
	}
	if err := half.CloseWrite(); err != nil {
		return fmt.Errorf("close write: %w", err)
	}
	if err := conn.SetReadDeadline(time.Now().Add(20 * time.Second)); err != nil {
		return err
	}
	echoed, err := io.ReadAll(conn)
	if err != nil {
		return fmt.Errorf("read echo: %w", err)
	}
	if !bytes.Equal(echoed, payload) {
		return fmt.Errorf("echo mismatch: got %d bytes, want %d", len(echoed), len(payload))
	}
	sum := sha256.Sum256(echoed)
	fmt.Printf("RESULT target=%s payload_bytes=%d echoed_bytes=%d sha256=%s equal=true elapsed_ms=%d\n", target, len(payload), len(echoed), hex.EncodeToString(sum[:]), time.Since(began).Milliseconds())
	fmt.Println("INTEROP PASS (upstream relay.Client CapStream <-> relay streams <-> TCP echo)")
	return nil
}
