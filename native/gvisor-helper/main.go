// Command gvisor-helper terminates IPv4/IPv6 TCP flows from a TUN device with the gVisor
// netstack and hands each accepted flow to the Tsubasa flow bridge. It is a stdio filter:
// stdin and stdout carry [uint16 big-endian length][raw IP packet] frames; diagnostics go
// to stderr or --log, never to stdout. The helper never opens the TUN device, changes OS
// routes or forwards UDP: the Tsubasa host owns those and decides routing through the bridge.
package main

import (
	"bufio"
	"context"
	"encoding/binary"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"strings"
	"sync"
	"time"

	"gvisor.dev/gvisor/pkg/buffer"
	"gvisor.dev/gvisor/pkg/tcpip"
	"gvisor.dev/gvisor/pkg/tcpip/adapters/gonet"
	"gvisor.dev/gvisor/pkg/tcpip/header"
	"gvisor.dev/gvisor/pkg/tcpip/link/channel"
	"gvisor.dev/gvisor/pkg/tcpip/network/ipv4"
	"gvisor.dev/gvisor/pkg/tcpip/network/ipv6"
	"gvisor.dev/gvisor/pkg/tcpip/stack"
	"gvisor.dev/gvisor/pkg/tcpip/transport/tcp"
	"gvisor.dev/gvisor/pkg/waiter"
)

const (
	maxFrame = 0xffff
	minMTU   = 576
	maxMTU   = 65535
)

var (
	bridgeAddr = flag.String("bridge", "", "loopback TCP address of the Tsubasa flow bridge (host:port)")
	bridgeTok  = flag.String("token", "", "flow bridge authentication token")
	mtu        = flag.Uint("mtu", 1500, "TUN MTU (576-65535)")
	logPath    = flag.String("log", "", "optional file for diagnostic logs (stdout carries IP packets only)")
)

// outMu serializes framed writes to stdout. Packet order is decided by the netstack; the
// lock only protects the two writes of one frame.
var outMu sync.Mutex

func main() {
	flag.Parse()
	if *bridgeAddr == "" || *bridgeTok == "" {
		fmt.Fprintln(os.Stderr, "gvisor-helper: --bridge and --token are required")
		os.Exit(2)
	}
	if *mtu < minMTU || *mtu > maxMTU {
		fmt.Fprintf(os.Stderr, "gvisor-helper: --mtu must be between %d and %d\n", minMTU, maxMTU)
		os.Exit(2)
	}
	if err := validateBridge(*bridgeAddr); err != nil {
		fmt.Fprintf(os.Stderr, "gvisor-helper: %v\n", err)
		os.Exit(2)
	}
	if *logPath != "" {
		f, err := os.OpenFile(*logPath, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0o600)
		if err != nil {
			fmt.Fprintf(os.Stderr, "gvisor-helper: open log: %v\n", err)
			os.Exit(2)
		}
		defer f.Close()
		log.SetOutput(f)
	} else {
		log.SetOutput(os.Stderr)
	}
	log.SetFlags(log.LstdFlags | log.Lmicroseconds)
	log.SetPrefix("gvisor-helper: ")

	linkEP := channel.New(1024, uint32(*mtu), "")
	s := stack.New(stack.Options{
		NetworkProtocols:   []stack.NetworkProtocolFactory{ipv4.NewProtocol, ipv6.NewProtocol},
		TransportProtocols: []stack.TransportProtocolFactory{tcp.NewProtocol},
	})
	mustFatal("CreateNIC", s.CreateNIC(1, linkEP))
	mustFatal("SetPromiscuousMode", s.SetPromiscuousMode(1, true))
	// The TUN device delivers packets addressed to arbitrary destinations; the stack accepts
	// them on the single NIC and lets the forwarder and the Tsubasa bridge decide their fate.
	mustFatal("SetSpoofing", s.SetSpoofing(1, true))
	s.SetRouteTable([]tcpip.Route{
		{Destination: header.IPv4EmptySubnet, NIC: 1},
		{Destination: header.IPv6EmptySubnet, NIC: 1},
	})

	fwd := tcp.NewForwarder(s, 0, 4096, func(r *tcp.ForwarderRequest) {
		go handleTCP(r)
	})
	s.SetTransportProtocolHandler(tcp.ProtocolNumber, fwd.HandlePacket)

	go writePackets(linkEP)
	readPackets(linkEP)
}

func mustFatal(what string, err tcpip.Error) {
	if err != nil {
		log.Fatalf("%s: %s", what, err)
	}
}

func validateBridge(addr string) error {
	host, _, err := net.SplitHostPort(addr)
	if err != nil {
		return fmt.Errorf("--bridge must be host:port: %w", err)
	}
	ip := net.ParseIP(host)
	if ip == nil || !ip.IsLoopback() {
		return errors.New("--bridge must be a literal loopback IP address (127.0.0.1 or ::1)")
	}
	return nil
}

// handleTCP turns one accepted gVisor TCP flow into a byte stream. The flow is handed to
// the bridge before the endpoint is created so a rejected flow results in a clean TCP reset.
func handleTCP(r *tcp.ForwarderRequest) {
	defer func() {
		if v := recover(); v != nil {
			log.Printf("panic while handling TCP flow: %v", v)
			go r.Complete(true)
		}
	}()
	id := r.ID()
	conn, err := dialBridge(id)
	if err != nil {
		log.Printf("bridge dial %v->%v: %v", id.RemoteAddress, id.LocalAddress, err)
		r.Complete(true)
		return
	}
	var wq waiter.Queue
	ep, terr := r.CreateEndpoint(&wq)
	if terr != nil {
		log.Printf("CreateEndpoint %v->%v: %s", id.RemoteAddress, id.LocalAddress, terr)
		_ = conn.Close()
		r.Complete(true)
		return
	}
	r.Complete(false)
	app := gonet.NewTCPConn(&wq, ep)
	defer app.Close()
	defer conn.Close()
	done := make(chan struct{}, 2)
	go func() {
		_, _ = io.Copy(app, conn)
		_ = app.CloseWrite()
		done <- struct{}{}
	}()
	go func() {
		_, _ = io.Copy(conn, app)
		if cw, ok := conn.(*net.TCPConn); ok {
			_ = cw.CloseWrite()
		}
		done <- struct{}{}
	}()
	<-done
	<-done
}

// dialBridge sends the authenticated flow header and waits for the host verdict. The
// returned connection keeps the bufio.Reader so bytes already read past the verdict line
// (none are expected before OK, but the host may pipeline them) are not lost.
func dialBridge(id stack.TransportEndpointID) (net.Conn, error) {
	conn, err := net.DialTimeout("tcp", *bridgeAddr, 5*time.Second)
	if err != nil {
		return nil, err
	}
	line := fmt.Sprintf("%s TCP %s %d %s %d\n", *bridgeTok, id.RemoteAddress, id.RemotePort, id.LocalAddress, id.LocalPort)
	if _, err := io.WriteString(conn, line); err != nil {
		_ = conn.Close()
		return nil, err
	}
	br := bufio.NewReader(conn)
	_ = conn.SetReadDeadline(time.Now().Add(10 * time.Second))
	resp, err := br.ReadString('\n')
	if err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("bridge verdict: %w", err)
	}
	if resp != "OK\n" {
		_ = conn.Close()
		return nil, fmt.Errorf("bridge rejected: %q", strings.TrimSpace(resp))
	}
	_ = conn.SetReadDeadline(time.Time{})
	return &bufferedConn{Conn: conn, r: br}, nil
}

type bufferedConn struct {
	net.Conn
	r *bufio.Reader
}

func (c *bufferedConn) Read(p []byte) (int, error) { return c.r.Read(p) }

// readPackets is the only reader of stdin. Unknown IP versions and empty frames are dropped
// without entering the stack; a closed stdin ends the helper.
func readPackets(linkEP *channel.Endpoint) {
	r := bufio.NewReaderSize(os.Stdin, 1<<16)
	head := make([]byte, 2)
	for {
		if _, err := io.ReadFull(r, head); err != nil {
			return
		}
		n := int(binary.BigEndian.Uint16(head))
		if n == 0 {
			continue
		}
		pkt := make([]byte, n)
		if _, err := io.ReadFull(r, pkt); err != nil {
			return
		}
		var proto tcpip.NetworkProtocolNumber
		switch pkt[0] >> 4 {
		case 4:
			proto = ipv4.ProtocolNumber
		case 6:
			proto = ipv6.ProtocolNumber
		default:
			continue
		}
		pb := stack.NewPacketBuffer(stack.PacketBufferOptions{Payload: buffer.MakeWithData(pkt)})
		linkEP.InjectInbound(proto, pb)
	}
}

// writePackets is the only writer of stdout. Frames larger than 65535 bytes are dropped;
// zero-length frames have no meaning and are never emitted.
func writePackets(linkEP *channel.Endpoint) {
	w := bufio.NewWriterSize(os.Stdout, 1<<16)
	var head [2]byte
	for {
		// ReadContext is the blocking read: Read is non-blocking and returns nil when the
		// queue is merely empty, which would end this goroutine after the very first call.
		pkt := linkEP.ReadContext(context.Background())
		if pkt == nil {
			return
		}
		v := pkt.ToView()
		data := v.ToSlice()
		pkt.DecRef()
		if len(data) == 0 || len(data) > maxFrame {
			continue
		}
		outMu.Lock()
		binary.BigEndian.PutUint16(head[:], uint16(len(data)))
		_, err := w.Write(head[:])
		if err == nil {
			_, err = w.Write(data)
		}
		if err == nil {
			err = w.Flush()
		}
		outMu.Unlock()
		if err != nil {
			log.Printf("stdout write: %v", err)
			return
		}
	}
}
