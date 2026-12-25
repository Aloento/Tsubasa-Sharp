# TsubasaSharp.Client.Relay

Reusable authenticated relay **client** extracted from the CLI relay runtime. The library owns one
connected UDP socket to a relay, authenticates it with the v2 handshake, negotiates the STREAM
capability, and multiplexes TCP streams over provisional TSMS/1 packets carried in STREAM (0x0F)
tunnel frames. When both peers also negotiate the UDP datagram extension, the same session carries
associated UDP flows in DATAGRAM (0x10) frames. Optional outer obfuscation uses
`TsubasaSharp.Obfs.ObfsCodec`.

The project references only `TsubasaSharp.Protocol`, `TsubasaSharp.Crypto`,
`TsubasaSharp.Streams` and `TsubasaSharp.Obfs`; it has no CLI dependency. AOT/trim analyzers and
nullable checks are enabled. This is a library slice; CLI/UI wiring is intentionally out of scope.

## Public API

```csharp
namespace TsubasaSharp.Client.Relay;

public sealed class RelayStreamClient : IAsyncDisposable
{
    public static ValueTask<RelayStreamClient> ConnectAsync(
        IPEndPoint server,
        ReadOnlyMemory<byte> psk,
        ObfsCodec? obfs = null,
        RelayStreamClientOptions? options = null,
        CancellationToken ct = default);

    public uint SessionId { get; }
    public ulong NegotiatedCapabilities { get; }
    public bool SupportsRelayDatagram { get; }  // negotiated UDP extension (0x100)
    public IPEndPoint RemoteEndPoint { get; }   // defensive copy
    public bool IsAlive { get; }
    public Task Completion { get; }
    public Exception? FaultException { get; }
    public event Action<Exception?>? Faulted;

    public ValueTask<MuxStream> OpenTcpAsync(string host, int port, CancellationToken ct = default);
    public ValueTask<RelayUdpFlow> OpenUdpAsync(string host, int port, CancellationToken ct = default);
    public ValueTask DisposeAsync();
}

public sealed class RelayStreamClientOptions
{
    public TimeSpan HandshakeInitialTimeout { get; init; } = 250 ms;
    public TimeSpan HandshakeMaxTimeout { get; init; }     = 5 s;
    public TimeSpan HandshakeTimeout { get; init; }        = 30 s;
    public TimeProvider TimeProvider { get; init; }        = TimeProvider.System;
    public StreamMuxOptions? MuxOptions { get; init; }
    public RelayUdpOptions? UdpOptions { get; init; }      // null = defaults
}

public sealed class RelayUdpOptions
{
    public int MaxFlows { get; init; } = 256;
    public int MaxQueuedDatagrams { get; init; } = 64;
    public TimeSpan OpenTimeout { get; init; } = 5 s;
    public TimeSpan OpenRetryInterval { get; init; } = 250 ms;
}

public sealed class RelayUdpFlow : IAsyncDisposable
{
    public const int MaxDatagramPayload = 65000;
    public uint FlowId { get; }
    public string TargetHost { get; }
    public int TargetPort { get; }
    public bool IsClosed { get; }
    public bool IsDisposed { get; }
    public long SentDatagrams { get; }
    public long ReceivedDatagrams { get; }
    public long DroppedDatagrams { get; }
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default);
    public ValueTask<RelayUdpDatagram?> ReceiveAsync(CancellationToken ct = default);
    public ValueTask<RelayUdpDatagram?> ReceiveAsync(TimeSpan timeout, CancellationToken ct = default);
    public ValueTask DisposeAsync();
}

public readonly struct RelayUdpDatagram { public ReadOnlyMemory<byte> Payload { get; } public int Length { get; } }
public sealed class RelayUdpOpenException : Exception { public uint FlowId { get; } public string TargetHost { get; } public int TargetPort { get; } public RelayDatagramOpenError Error { get; } }
```

`OpenTcpAsync` returns a `TsubasaSharp.Streams.MuxStream` (a `Stream`) owned by the caller.
`OpenUdpAsync` returns a `RelayUdpFlow` owned by the caller: an association to one fixed relay-side
target, with datagram boundaries preserved. `ConnectAsync` exposes the negotiated session id, the
capabilities (including whether the UDP extension was negotiated) and the relay's UDP endpoint.

## Usage

```csharp
byte[] psk = ...; // exactly 32 bytes; supplied by the application, never stored by the client

await using RelayStreamClient client =
    await RelayStreamClient.ConnectAsync(relayUdpEndPoint, psk, obfsCodec, options, ct);

await using MuxStream stream =
    await client.OpenTcpAsync("example.invalid", 443, ct);

await stream.WriteAsync(requestBytes, ct);
await stream.CompleteWritesAsync(ct);       // half-close the request direction
byte[] response = await ReadToEndAsync(stream, ct); // still readable after CompleteWritesAsync

// Disposing the client fails remaining streams and tears down the UDP session.
```

```csharp
if (client.SupportsRelayDatagram)
{
    await using RelayUdpFlow flow = await client.OpenUdpAsync("192.0.2.10", 53, ct);
    await flow.SendAsync(query, ct);
    RelayUdpDatagram? reply = await flow.ReceiveAsync(TimeSpan.FromSeconds(2), ct);
    if (reply is { } datagram) Use(datagram.Payload);
}
```

The target host is placed verbatim in the TSMS OPEN request. **The client never resolves it locally**;
the relay resolves and connects. Hosts must be 1..255 UTF-8 bytes of valid text without whitespace
or control characters; ports must be 1..65535. Invalid arguments throw `ArgumentNullException`,
`ArgumentException`, or `ArgumentOutOfRangeException` before anything is sent.

## Handshake, frames and errors

- The client offers v2 with `ProtocolV2.CapStream | RelayDatagramProtocol.Capability` (0x100). A
  handshake response that refuses the version throws `InvalidOperationException`; so does a
  successful handshake whose negotiated capabilities lack STREAM (the message contains the
  negotiated value). A successful client always reports `NegotiatedCapabilities & CapStream != 0`;
  `SupportsRelayDatagram` additionally requires `NegotiatedCapabilities & 0x100 != 0`.
- The client sends TSMS/1 packets inside outer STREAM (0x0F) tunnel frames, sealed by the v2
  `Session` (`Session.Send`), optionally wrapped by the caller's `ObfsCodec`.
- On receive it unwraps obfuscation, opens the session, parses the outer tunnel frame, and feeds
  **only** STREAM payloads to `StreamMux.ReceivePacket`, or DATAGRAM frames to the UDP flow table
  when the extension was negotiated. Invalid obfs envelopes, malformed frames, packets that fail
  session authentication, unnegotiated or unknown flow DATAGRAM frames, other non-STREAM outer
  frames and duplicate/replayed session packets are silently skipped; unexpected payloads are
  never forwarded to a stream.
- UDP `ConnectionReset`/`ConnectionRefused` indications (ICMP errors) are treated as transient on
  the send and receive paths; TSMS retransmission and the per-attempt handshake timer handle them.
- Transient ICMP errors during the handshake wait are consumed; the attempt timeout is the bound.
  A wrong PSK or silent relay therefore produces no terminal error until the overall handshake
  deadline (or caller cancellation).
- Data-plane exceptions from the underlying mux pass through: `StreamOpenRejectedException`,
  `StreamOpenTimeoutException`, `StreamLimitException`, `StreamResetException`,
  `StreamMuxException`, plus the usual `OperationCanceledException`/`ObjectDisposedException`.
  `OpenTcpAsync` after a client fault or disposal fails immediately with
  `InvalidOperationException` (fault) or `ObjectDisposedException` (disposed).

### UDP datagram extension (capability 0x100)

- The handshake offers `ProtocolV2.CapStream | RelayDatagramProtocol.Capability`. `Capability` is
  bit 8 (`0x100`, extension v1, DATAGRAM outer frame type `0x10`, inner version 1). A relay that
  only returns `CapStream` remains supported: TCP works, `SupportsRelayDatagram` is false, no
  DATAGRAM frame is sent and `OpenUdpAsync` throws `InvalidOperationException`.
- `OpenUdpAsync(host, port)` sends an authenticated `OPEN` (packet type 1) with the verbatim host
  and port on a new non-zero flow id, retrying every `OpenRetryInterval` until `OPEN_ACK` (type 2),
  for at most `OpenTimeout` (then throws `TimeoutException`). An explicit `OPEN_ERROR` (type 3)
  throws `RelayUdpOpenException` with `Error` set to the relay's `RelayDatagramOpenError`
  (Refused, HostUnreachable, TargetNotAllowed, Unsupported, TooManyFlows, ProtocolError,
  InternalError). Target validation matches `OpenTcpAsync`; no datagrams are sent before OPEN_ACK.
  Caller cancellation aborts the wait and removes the flow.
- `SendAsync` seals one `DATA` packet (type 4) per datagram; payloads are 0..65,000 bytes and
  oversize payloads throw `ArgumentException` before anything is sent. `ReceiveAsync` preserves
  datagram boundaries and returns `null` after a local dispose, a normal or idle-timeout relay
  `CLOSE` (type 5), or a clean session end. A relay `CLOSE` with reason Error surfaces as
  `IOException`; a client fault surfaces as `InvalidOperationException`. `ReceiveAsync(TimeSpan)`
  throws `TimeoutException` when no datagram arrives before the deadline without consuming a later
  datagram.
- Each flow queues at most `MaxQueuedDatagrams` received datagrams (default 64). When the queue is
  full, new datagrams are dropped and counted in `DroppedDatagrams`; `ReceivedDatagrams` counts
  enqueued datagrams. `MaxFlows` (default 256) bounds concurrent open flows; exceeding it fails the
  open. Sends are not queued separately: `SendAsync` seals and transmits one frame.
- `DisposeAsync` closes the flow locally, sends a best-effort `CLOSE` with reason Normal, and makes
  later sends throw `ObjectDisposedException`; pending and later receives return `null`. Disposing
  the client closes all flows. Flow ids are allocated per session and a frame for an unknown or
  already-closed flow is ignored by the client.
- Wire format: outer frame type `0x10` with the 7-byte header (type u8, length u16 big-endian,
  token u32 big-endian = 0), sealed by the same v2 `Session` AEAD as STREAM; inner header is 6
  bytes (version u8 = 1, packet type u8, flow id u32 big-endian, non-zero). `OPEN` body = port u16
  big-endian + host length u8 (1..255) + UTF-8 host; `OPEN_ACK` has no body; `OPEN_ERROR` = error
  u8; `DATA` = payload; `CLOSE` = reason u8. Maximum DATAGRAM payload is 65,000 bytes. DATAGRAM
  frames are dispatched only when the capability was negotiated and are never fed to the stream mux.

### Handshake retries and timeouts

- PSK must be exactly 32 bytes (`ProtocolConstants.KeySize`); it is copied for the handshake and
  zeroed; the returned client does not retain it.
- Every attempt uses a fresh `HandshakeInitiator`; init is sent once per attempt.
- Per-attempt response timeout starts at `HandshakeInitialTimeout` (default 250 ms) and doubles
  up to `HandshakeMaxTimeout` (default 5 s). There is no fixed attempt count.
- `HandshakeTimeout` (default 30 s) bounds the whole handshake, including all attempts. On expiry
  `ConnectAsync` throws `TimeoutException`; `Timeout.InfiniteTimeSpan` disables this deadline.
- Caller cancellation stops immediately with `OperationCanceledException`.
- All timers use the configured `TimeProvider`. `MuxOptions` is copied with `Role` forced to
  `StreamMuxRole.Client` and `TimeProvider` forced to the same time source.
- A relay connection/port change, handshake refusal, cancellation, timeout, or protocol error
  leaves no socket or session behind.

## Ownership and lifetime

- **Client owns** the connected UDP socket, the v2 `Session`, the `StreamMux`, its UDP flow table,
  and its receive loop/task. Disposing the client stops the receive loop, closes all UDP flows
  (best-effort CLOSE), fails all live streams, sends best-effort RESET frames for them, closes the
  socket and session, and completes `Completion` successfully.
  `DisposeAsync` is idempotent and safe to call concurrently; concurrent calls share one shutdown.
- **Caller owns** the optional `ObfsCodec`: it must remain alive and undisposed until the client is
  disposed (dispose it afterwards). It is never disposed by the client. If the codec is disposed
  early, the resulting send/receive failure is reported as a client fault.
- **Caller owns** each `MuxStream`. Dispose a stream to reset it; call `CompleteWritesAsync` for a
  clean half-close. Complete a stream's writes and read its response to completion before disposing
  it, so it can finish with both FIN directions instead of a reset. Disposing the client fails all
  streams and their pending operations.
- **Caller owns** each `RelayUdpFlow`. Dispose it to release the relay association (best-effort
  CLOSE) or let client disposal close it. Flow objects hold no socket of their own: all flows share
  the client's authenticated session and connected UDP socket.
- PSK bytes and obfuscated/encrypted payloads are never logged by the library; it does not log
  target content or credentials. Error messages include only endpoint/state/versions/negotiated
  capability values, never the PSK.

### Completion, faults, and events

- `Completion` completes when the receive loop exits: successfully after a clean disposal, or
  faulted with the terminal exception after a send/receive/obfs fault. Observe `Completion` or
  subscribe to `Faulted`.
- `Faulted` is raised once from the receive loop, with the terminal exception or `null` for a
  clean disposal. Handler exceptions are swallowed. `FaultException` exposes the same terminal
  exception while faulted (it stays `null` for a clean disposal and while alive).
- A send-path exception marks the client faulted, cancels the receive loop, wakes/closes the
  socket, and fails pending operations. After `IsAlive` becomes `false`, `OpenTcpAsync` fails
  immediately; `DisposeAsync` remains safe and idempotent.
- The client has **no heartbeat or presence protocol**. If the relay silently disappears, the
  receive loop has nothing to observe and stays alive (UDP ICMP errors are transient); pending
  stream opens fail with `StreamOpenTimeoutException` at the configured
  `StreamMuxOptions.OpenTimeout` and established streams fail on mux retransmission/reset limits.
  Callers that need a faster liveness signal should dispose the client or layer their own
  heartbeat over streams.

## Thread safety

- Multiple threads may call `OpenTcpAsync` and `OpenUdpAsync` concurrently. The mux serializes OPEN
  and per-stream state transitions; the datagram client serializes flow allocation/removal.
- A `RelayUdpFlow` allows one outstanding receive waiter at a time (a second concurrent receive
  waits for the first to finish); concurrent `SendAsync` calls are serialized by the client's send
  gate. `ReceiveAsync` on a disposed or closed flow is safe.
- All client sends (handshake retries and `StreamMux` callbacks) are serialized; each TSMS packet
  fits one UDP datagram and `Session.Send` is thread-safe. `MuxStream` serializes writes per
  stream (whole buffers per call) and serializes reads; separate streams progress independently.
- `DisposeAsync` can race with `OpenTcpAsync`, sends, and other disposals: opens fail with
  `ObjectDisposedException` (or are normalized to it if removal raced), streams fail, and shutdown
  completes once. `IsAlive`, `FaultException`, `Completion`, and the event are safe to observe
  from any thread.
- `ObfsCodec` is thread-safe per its own contract; do not dispose it while the client uses it.

## Limitations

- **TSMS/1 is provisional and local to TsubasaSharp.** It is not upstream-compatible; the outer
  STREAM frame and TSMS multiplexer layout are subject to change.
- **Relay UDP flows are associated request/reply sockets, not a NAT or listener.** Each flow is
  fixed to one host/port resolved/validated by the relay; there is no local listener, address
  learning, source spoofing, or per-packet target selection. The relay decides which targets are
  allowed (for example it may reject loopback/link-local targets).
- **Datagrams are best effort.** The client sends one `DATA` frame per datagram and never
  retransmits or reorders at the datagram layer; UDP loss/duplication remains the application's
  responsibility. Flow `CLOSE` is best-effort, and per-flow reply queues are bounded and drop on
  overflow (counted in `DroppedDatagrams`).
- **Single relay, single connected UDP endpoint.** No connection migration, roaming, multi-relay
  failover, proxy chaining, or happy-eyeballs at this layer.
- **No per-user/multi-tenant auth or replay cache management in the client.** Authentication is the
  v2 handshake with one PSK; the relay side is out of scope here.
- No local DNS resolution, no target filtering/allow-list, and no split-tunnel policy: callers
  decide targets and the relay is trusted to connect them.
- Obfuscation is an optional outer codec supplied by the caller; this library does not choose a
  prefix style or claim that obfuscation replaces the session's authenticated encryption.
- `OpenTcpAsync` success means the relay accepted the stream; it does not imply application-layer
  readiness or that data written later cannot fail. Stream writes/reads can still time out or be
  reset by the relay or network.
- Timers (handshake and mux) rely on `TimeProvider`. A custom/manual provider must be advanced by
  the caller for timeouts, retransmissions, and mux maintenance to run.
- No CI/AOT publish or whole-solution validation is included in this slice; tests use loopback UDP
  and in-process false/echo peers only, not a real remote relay or OS network namespace.

## Tests

`tests/TsubasaSharp.Client.Relay.Tests` contains an in-process relay built from the real
`HandshakeResponder`, server-role `StreamMux`, `RelayDatagramServerSession`, and a real ephemeral
loopback UDP socket. Tests cover handshake negotiation/refusal/missing capability, wrong-PSK retry
with backoff and timeout, silent-relay cancellation, invalid target arguments, echo payloads across
mux chunk boundaries, concurrent independent streams, request half-close with continued response
reading, concurrent writer buffer integrity, obfuscated handshake/echo with invalid and non-STREAM
packet injection, idempotent disposal/draining, send-fault terminal state/event, and relay
disappearance surfacing as a bounded-open failure. UDP tests use a real loopback UDP echo target
and cover bidirectional datagrams, multiple flows/targets, oversize payloads, unknown flow ids,
open refusal/timeout/retry, bounded receive-queue drops, per-flow close and session teardown, and
TCP coexistence in the same session. The suite has 43 tests (27 stream/regression and 16 UDP).
They use no real public network, fixed ports, or CLI process.

Run:

```bash
dotnet test tests/TsubasaSharp.Client.Relay.Tests/TsubasaSharp.Client.Relay.Tests.csproj -c Release
```
