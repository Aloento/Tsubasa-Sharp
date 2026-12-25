# TsubasaSharp.Client.Relay

Reusable UDP relay **stream client** extracted from the CLI relay runtime. The library owns one
connected UDP socket to a relay, authenticates it with the v2 handshake, negotiates the STREAM
capability, and multiplexes TCP streams over provisional TSMS/1 packets carried in STREAM (0x0F)
tunnel frames. Optional outer obfuscation uses `TsubasaSharp.Obfs.ObfsCodec`.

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
    public IPEndPoint RemoteEndPoint { get; }   // defensive copy
    public bool IsAlive { get; }
    public Task Completion { get; }
    public Exception? FaultException { get; }
    public event Action<Exception?>? Faulted;

    public ValueTask<MuxStream> OpenTcpAsync(string host, int port, CancellationToken ct = default);
    public ValueTask DisposeAsync();
}

public sealed class RelayStreamClientOptions
{
    public TimeSpan HandshakeInitialTimeout { get; init; } = 250 ms;
    public TimeSpan HandshakeMaxTimeout { get; init; }     = 5 s;
    public TimeSpan HandshakeTimeout { get; init; }        = 30 s;
    public TimeProvider TimeProvider { get; init; }        = TimeProvider.System;
    public StreamMuxOptions? MuxOptions { get; init; }
}
```

`OpenTcpAsync` returns a `TsubasaSharp.Streams.MuxStream` (a `Stream`) owned by the caller.
`ConnectAsync` exposes the negotiated session id and capabilities and the relay's UDP endpoint.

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

The target host is placed verbatim in the TSMS OPEN request. **The client never resolves it locally**;
the relay resolves and connects. Hosts must be 1..255 UTF-8 bytes of valid text without whitespace
or control characters; ports must be 1..65535. Invalid arguments throw `ArgumentNullException`,
`ArgumentException`, or `ArgumentOutOfRangeException` before anything is sent.

## Handshake, frames and errors

- The client offers v2 with `ProtocolV2.CapStream`. A handshake response that refuses the version
  throws `InvalidOperationException`; so does a successful handshake whose negotiated capabilities
  lack STREAM (the message contains the negotiated value). A successful client always reports
  `NegotiatedCapabilities & CapStream != 0`.
- The client sends TSMS/1 packets inside outer STREAM (0x0F) tunnel frames, sealed by the v2
  `Session` (`Session.Send`), optionally wrapped by the caller's `ObfsCodec`.
- On receive it unwraps obfuscation, opens the session, parses the outer tunnel frame, and feeds
  **only** STREAM payloads to `StreamMux.ReceivePacket`. Invalid obfs envelopes, malformed frames,
  packets that fail session authentication, non-STREAM outer frames and duplicate/replayed session
  packets are silently skipped; unexpected payloads are never forwarded to a stream.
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

- **Client owns** the connected UDP socket, the v2 `Session`, the `StreamMux`, and its receive
  loop/task. Disposing the client stops the receive loop, fails all live streams, sends best-effort
  RESET frames for them, closes the socket and session, and completes `Completion` successfully.
  `DisposeAsync` is idempotent and safe to call concurrently; concurrent calls share one shutdown.
- **Caller owns** the optional `ObfsCodec`: it must remain alive and undisposed until the client is
  disposed (dispose it afterwards). It is never disposed by the client. If the codec is disposed
  early, the resulting send/receive failure is reported as a client fault.
- **Caller owns** each `MuxStream`. Dispose a stream to reset it; call `CompleteWritesAsync` for a
  clean half-close. Complete a stream's writes and read its response to completion before disposing
  it, so it can finish with both FIN directions instead of a reset. Disposing the client fails all
  streams and their pending operations.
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

- Multiple threads may call `OpenTcpAsync` concurrently. The mux serializes OPEN and per-stream
  state transitions.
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
- **TCP streams only.** There is no UDP datagram forwarding, datagram framing, or relay control
  channel in this client. UDP is used only as the transport to the relay.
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
`HandshakeResponder`, server-role `StreamMux`, and a real ephemeral loopback UDP socket. Tests
cover handshake negotiation/refusal/missing capability, wrong-PSK retry with backoff and timeout,
silent-relay cancellation, invalid target arguments, echo payloads across mux chunk boundaries,
concurrent independent streams, request half-close with continued response reading, concurrent
writer buffer integrity, obfuscated handshake/echo with invalid and non-STREAM packet injection,
idempotent disposal/draining, send-fault terminal state/event, and relay disappearance surfacing
as a bounded-open failure. They use no real public network, fixed ports, or CLI process.

Run:

```bash
dotnet test tests/TsubasaSharp.Client.Relay.Tests/TsubasaSharp.Client.Relay.Tests.csproj -c Release
```
