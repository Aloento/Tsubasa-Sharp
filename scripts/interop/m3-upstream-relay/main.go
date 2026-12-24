// Test-only interop harness: starts an upstream relay with streams enabled and a
// local TCP echo server. It is not product code and is not imported by TsubasaSharp.
package main

import (
	"context"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"time"

	"github.com/AFK-in-RL/tsubasa/relay"
	"github.com/AFK-in-RL/tsubasa/sizing"
)

func main() {
	life := flag.Duration("life", 120*time.Second, "maximum harness lifetime")
	flag.Parse()

	ctx, cancel := context.WithTimeout(context.Background(), *life)
	defer cancel()

	// Fixed 32-byte test PSK, shared with the C# harness (which passes it to HandshakeInitiator).
	psk := make([]byte, 32)
	for i := range psk {
		psk[i] = byte(i + 1)
	}

	echo, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		fmt.Fprintf(os.Stderr, "echo listen: %v\n", err)
		os.Exit(2)
	}
	defer echo.Close()
	go acceptEcho(echo)

	wire, err := relay.ListenPorts("127.0.0.1:0", false)
	if err != nil {
		fmt.Fprintf(os.Stderr, "relay listen: %v\n", err)
		os.Exit(2)
	}
	defer wire.Close()

	dialer := &net.Dialer{Timeout: 5 * time.Second}
	cfg := relay.Config{
		PSK:       psk,
		Win:       sizing.Window{},
		MaxWire:   1452,
		Policy:    sizing.Auto,
		Transport: "udp",
		Streams:   true,
		Dial: func(ctx context.Context, network, addr string) (net.Conn, error) {
			return dialer.DialContext(ctx, network, addr)
		},
		Logger: log.New(os.Stderr, "m3-upstream-relay ", log.Lmsgprefix),
	}
	if err := cfg.Validate(); err != nil {
		fmt.Fprintf(os.Stderr, "relay config: %v\n", err)
		os.Exit(2)
	}
	srv := relay.NewServer(wire, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 9}, cfg)
	runDone := make(chan error, 1)
	go func() { runDone <- srv.Run(ctx) }()

	fmt.Printf("READY udp=%s echo=%s\n", wire.LocalAddr().String(), echo.Addr().String())

	stdinDone := make(chan struct{})
	go func() {
		_, _ = io.Copy(io.Discard, os.Stdin)
		close(stdinDone)
	}()

	select {
	case <-ctx.Done():
	case <-stdinDone:
	case err := <-runDone:
		if err != nil && ctx.Err() == nil {
			fmt.Fprintf(os.Stderr, "relay run: %v\n", err)
			os.Exit(2)
		}
	}
	cancel()
	select {
	case <-runDone:
	case <-time.After(2 * time.Second):
	}
}

func acceptEcho(ln net.Listener) {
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
}
