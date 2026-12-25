# TsubasaSharp.TcpStack

Production adapter from `VpnHood.Net.TcpStack` 9.1.908 (`LocalTcpStack`) to the existing `TsubasaSharp.Client.Net.ITcpTerminator` boundary. The namespace is `TsubasaSharp.TcpStack`.

This directory is self-contained and has not been added to `TsubasaSharp.slnx` by this change: a consumer must reference `src/TsubasaSharp.TcpStack/TsubasaSharp.TcpStack.csproj`. It uses the existing `TsubasaSharp.Client.Net` project and pins the VpnHood package in its own csproj; it adds no other NuGet dependency. The conditional adoption in [the TUN stack ADR](../../docs/dev/adr/tun-stack.md) remains conditional, see [Limitations and validation](#limitations-and-validation).

## Public API

All public types are in namespace `TsubasaSharp.TcpStack`.

- `VpnHoodTcpTerminator : ITcpTerminator, IAsyncDisposable`
  - `VpnHoodTcpTerminator(ITcpConnectionHandler handler, VpnHoodTcpTerminatorOptions? options = null, LocalTcpStackOptions? stackOptions = null)` creates and owns a real `LocalTcpStack`.
  - `VpnHoodTcpTerminator(ITcpConnectionHandler handler, ITcpPacketSink sink, VpnHoodTcpTerminatorOptions? options = null, LocalTcpStackOptions? stackOptions = null)` also attaches the borrowed sink immediately.
  - `VpnHoodTcpTerminator(ITcpConnectionHandler handler, ITcpStack stack, ITcpPacketSink? sink, VpnHoodTcpTerminatorOptions? options = null)` injects a stack (tests or a custom stack). The terminator takes ownership of it.
  - `AttachSink(ITcpPacketSink sink)` attaches the one borrowed sink. Re-attaching the same instance is a no-op; a different instance throws `InvalidOperationException`; attaching null or after disposal starts throws. Attach before feeding TCP traffic.
  - `HandlePacketAsync(TcpPacketInfo packet, CancellationToken cancellationToken = default)` parses and feeds `packet.RawPacket` to the stack. It normally returns `TcpTerminationResult.Empty` because replies arrive through `OnPacketSend`; after disposal it returns `TcpTerminationResult.Reject` without touching the stack. A cancellation request throws `OperationCanceledException`.
  - `GetStatistics()` returns a `TcpTerminatorStatistics` snapshot.
  - `DisposeAsync()` is idempotent and safe to call concurrently.
- `ITcpConnectionHandler.HandleAsync(TcpFlowContext context, CancellationToken cancellationToken) -> ValueTask<Stream>` is the injected, caller-supplied routing decision for each accepted flow.
- `TcpFlowContext(long FlowId, IPEndPoint Destination, IPEndPoint Source, Stream ClientStream, CancellationToken CancellationToken)` describes one accepted flow. `Destination` is `client.LocalEndPoint` (the address and port the peer connected to); `Source` is `client.RemoteEndPoint`; `ClientStream` is the duplex stream from VpnHood. `FlowId` is monotonic for the terminator lifetime.
- `IHalfCloseableStream.CompleteWritingAsync(CancellationToken)` is the optional write-side half-close capability recognized on client and upstream streams.
- `TcpTerminatorStatistics` exposes `AcceptedConnections`, `ActiveConnections`, `CompletedConnections`, `FailedConnections`, `RejectedConnections`, `BytesClientToUpstream`, `BytesUpstreamToClient`, `EmittedPacketsQueued`, `EmittedPacketsWritten`, `EmittedPacketsDropped`, `EmittedOverflowDrops`, `EmittedPacketsDroppedAfterStop`, `EmittedWriteFailures`, `EmitWriterErrors`, `AcceptLoopErrors`, `HandlerExceptions`, `HandlerTimeouts`, `RelayErrors`, `TcpPacketsProcessed`, `NonTcpPacketsIgnored`, `InvalidPacketsIgnored`, `StackProcessingErrors`, and `PacketsAfterDispose`.

`VpnHoodTcpTerminatorOptions` controls the limits:

| Option | Default | Validation and meaning |
|---|---|---|
| `MaxConcurrentConnections` | 256 | 1..65536. Flows holding a slot: waiting for the handler, about to relay, or relaying. |
| `MaxEmittedPackets` | 512 | 1..65536. Emitted packets held by the adapter, including the packet currently being written to the sink. |
| `MaxEmittedBytes` | 2 MiB | Positive. Total copied packet bytes held by the adapter, including the in-flight write. |
| `RelayBufferSize` | 16 KiB | 256 bytes..1 MiB. One rented buffer per direction per active relay. |
| `HandlerTimeout` | 30 s | Positive and representable by `CancellationTokenSource.CancelAfter`. Limits how long the handler may take to return the upstream stream; it is not a lifetime limit for the relay. |

Invalid options throw `ArgumentOutOfRangeException` from the constructor.

## Ownership and emit contract

- The terminator owns its VpnHood stack, listener, accepted `ITcpClient` objects, client streams and the upstream streams returned by the handler. It disposes each client and upstream stream once on every flow exit. The handler must not dispose or keep using `context.ClientStream`, and must not return it.
- The attached `ITcpPacketSink` is borrowed: the terminator never disposes it and expects it to outlive the terminator. `AttachSink` is one-shot. `TunPipeline` is the intended sink.
- `TcpPacketInfo.RawPacket` belongs to the caller and is valid only for the `HandlePacketAsync` call. VpnHood's `PacketBuilder.Parse` copies the bytes into an owned `IpPacket`; the adapter passes that packet to `ProcessIncoming` and disposes it in a `finally` block, including when parsing or the stack throws. The adapter never disposes the caller's buffer.
- `ITcpStack.OnPacketSend` may run inline or concurrently on any thread, and ownership of each emitted `IpPacket` transfers to the callback. The callback copies `packet.Buffer` into a right-sized array, enqueues the copy with a non-blocking `TryWrite`, and disposes the VpnHood packet in a `finally` block. It never awaits the sink.
- A single background writer task drains the FIFO queue and calls `sink.WritePacketAsync` sequentially, so there is at most one sink writer and callback order is preserved. Queue limits count queued packets, queued bytes and the in-flight sink write. Full queues, an absent sink, shutdown, and sink failures are deliberate policy drops; they never grow memory or block the stack.
- `EmittedPacketsQueued` counts accepted queue entries; `EmittedPacketsWritten` counts successful sink writes; `EmittedPacketsDropped` is the total disposed without a successful write. `EmittedOverflowDrops` is the packet or byte limit, `EmittedPacketsDroppedAfterStop` is stopping/disposed callback, `EmittedWriteFailures` is a sink exception, and `EmitWriterErrors` counts an unexpected writer-task failure. Packets emitted without a sink are counted in `EmittedPacketsDropped` (and reported by the writer) but not in `EmittedOverflowDrops` or `EmittedPacketsDroppedAfterStop`.
- After disposal starts, an `OnPacketSend` callback still disposes the packet and does nothing else. Calling `HandlePacketAsync` after disposal returns `Reject` and increments `PacketsAfterDispose`.

## Accepted flows, handler and relay

The terminator starts one accept loop over `ListenAny().AcceptAllAsync(stopToken)`. Each accepted `ITcpClient` becomes an application flow: `Destination = client.LocalEndPoint`, `Source = client.RemoteEndPoint`. A flow is admitted while the active count is below `MaxConcurrentConnections`; an excess client is disposed immediately, increments `RejectedConnections` (and was already counted in `AcceptedConnections`), and never calls the handler. The accept loop continues. A slot is released in the flow's `finally` block, after client and upstream cleanup.

The adapter's chosen handler model is **return a duplex upstream stream and let the adapter relay bytes both ways**. The handler may create a socket, proxy stream, `MemoryStream`, pipe stream or any other `Stream`; the adapter does not open sockets, dial endpoints, or perform DNS resolution. A handler exception, null return, returning `ClientStream`, or failure to return within `HandlerTimeout` counts (`HandlerExceptions` or `HandlerTimeouts`), closes only that flow, and does not stop the accept loop. The handler token is linked to flow lifetime and is cancelled by the timeout or disposal. Late handler results are observed and their streams are disposed; handlers should still honor cancellation to stop background work promptly.

The relay uses two bounded buffers per flow and starts a read pump in each direction:

- Client EOF calls `CompleteWritingAsync` when the upstream implements `IHalfCloseableStream`, or `Socket.Shutdown(SocketShutdown.Send)` for a `NetworkStream`. The reverse pump stays alive, so a response can still be read after the client half-closes. For any other `Stream` only `FlushAsync` is possible; there is no portable EOF signal, and the upstream may not observe EOF until it is later disposed.
- Upstream EOF half-closes the client write side when the client stream supports `IHalfCloseableStream` or `NetworkStream`, leaving client-to-upstream writes possible. If the client stream is a plain `Stream`, the adapter flushes it, cancels the relay and disposes the client, ending the whole flow.
- Relay read/write/flush failures cancel both pumps and count `RelayErrors`; the flow is counted as failed. `BytesClientToUpstream` and `BytesUpstreamToClient` count payload bytes after successful writes in that direction.
- Flow cancellation (disposal) disposes the client and upstream streams to unblock pumps. There is no total relay-duration timeout.

## TunPipeline integration and the routing boundary

`TunPipeline` already implements `ITcpPacketSink` and exposes the `TcpTerminator` property. Wire the terminator explicitly:

```csharp
await using TunPipeline pipeline = new(device, router, pipelineOptions);
var terminator = new VpnHoodTcpTerminator(handler, new VpnHoodTcpTerminatorOptions
{
    MaxConcurrentConnections = 256,
    MaxEmittedPackets = 512,
    MaxEmittedBytes = 2 * 1024 * 1024,
});
try
{
    pipeline.TcpTerminator = terminator;
    terminator.AttachSink(pipeline);
    await pipeline.RunAsync(cancellationToken);
}
finally
{
    // Stop TCP first: it emits through the pipeline while flows are being cleaned up.
    await terminator.DisposeAsync();
}
// Exiting the scope disposes the pipeline and the TUN device it owns.
```

`TunPipeline.DisposeAsync` does not dispose its TCP terminator. Dispose the terminator before the pipeline so stopping flows and the stack cannot write through a disposed pipeline. Conversely, the terminator never disposes the pipeline or TUN device.

Routing and DNS are not bypassed here. The pipeline intercepts DNS UDP and routes non-TCP UDP through `IFlowRouter`; TCP reaching this terminator is handed to the caller-supplied `ITcpConnectionHandler`, which makes the routing decision. The adapter itself never opens a socket, never resolves a name, and has no default direct-connect handler. TCP port 53 reaches the handler like any other destination port; there is no implicit DNS shortcut. Protected-destination and packet-validation gates remain in `TunPipeline` before the TCP boundary. Integrating actual TCP routing/proxying into the application's policy (including DNS resolution and protected destinations for handler-owned sockets) is the caller's handler responsibility and is outside this adapter.

## Limitations and validation

- **No real OS TUN device, live network or external upstream was exercised.** The smoke test uses the real `VpnHood.Net.TcpStack.LocalTcpStack` and real `TunPipeline` over an in-memory `FakeTunDevice`: IPv4 SYN -> SYN-ACK emitted by the stack through the adapter writer and pipeline -> ACK -> `ListenAny` handler invoked -> request payload reaches the handler's upstream stream -> response returns through the stack and pipeline to the fake TUN device. This is not validation on a Windows/Linux TUN adapter and implies no decision-gate pass. Real retransmission under loss, high-throughput/long-lived flows, IPv6 with the real stack, DNS-over-TCP, and proxy/direct TCP routing are not covered.
- Half-close depends on `IHalfCloseableStream` or `NetworkStream`; plain streams degrade as described above. The handler is expected to return a stream with working async reads and writes. The handler timeout covers obtaining the stream, not the relay; handlers that ignore cancellation can outlive their flow until their task finishes, at which point a late returned stream is disposed.
- Emitted-packet backpressure is loss-based, not a wait: a slow sink fills the bounded queue and the adapter drops and counts new packets. Attach the sink before traffic. Disposal waits for the single writer task; a sink that ignores its cancellation token can delay disposal. `TunPipeline` forwards the token to its TUN device, whose implementation must honor it for prompt shutdown.
- The single writer serializes all emitted packets from all flows. The adapter makes no packet-reordering or quality-of-service guarantee beyond queue insertion order; flows are still processed concurrently.
- The library is not added to the solution by this change. Consumers must reference its csproj and dispose resources in the order shown above.

### Tests

From the repository root, run the project directly (28 tests):

```text
dotnet build src/TsubasaSharp.TcpStack/TsubasaSharp.TcpStack.csproj -c Release
dotnet test tests/TsubasaSharp.TcpStack.Tests/TsubasaSharp.TcpStack.Tests.csproj -c Release
```

The suite covers packet copying/ownership, ordered single-writer emission, queue packet-byte and count overflow, slow-sink non-blocking behavior, sink failures, attach/dispose lifecycle, idempotent concurrent disposal, accept-loop stop, handler context, memory and duplex upstreams, bidirectional data integrity, both half-close directions, plain-stream fallback, handler errors/timeouts, concurrency rejection and slot reuse, accurate counters, and the real-stack in-memory smoke described above. These tests are evidence for this adapter slice only, not a full real-TUN gate.

