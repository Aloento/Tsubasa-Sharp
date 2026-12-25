using System.Net;

namespace TsubasaSharp.TcpStack;

/// <summary>
/// Routes an accepted application TCP flow. The handler decides where (or whether) the
/// flow goes; the terminator itself never opens sockets or performs DNS resolution.
/// </summary>
public interface ITcpConnectionHandler
{
    /// <summary>
    /// Handles one accepted flow and returns the upstream stream to relay to and from the
    /// client. The terminator owns and disposes the returned stream. Throwing or returning
    /// <see langword="null"/> fails only this flow. The client stream itself is owned by the
    /// terminator and must not be returned.
    /// </summary>
    ValueTask<Stream> HandleAsync(TcpFlowContext context, CancellationToken cancellationToken);
}

/// <summary>Description of one accepted TCP flow.</summary>
/// <param name="FlowId">Monotonic identifier, unique for the lifetime of the terminator.</param>
/// <param name="Destination">The local endpoint the peer connected to.</param>
/// <param name="Source">The peer endpoint.</param>
/// <param name="ClientStream">The duplex client byte stream. Do not dispose it.</param>
/// <param name="CancellationToken">Cancels on handler timeout, flow cleanup, or terminator disposal.</param>
public sealed record TcpFlowContext(
    long FlowId,
    IPEndPoint Destination,
    IPEndPoint Source,
    Stream ClientStream,
    CancellationToken CancellationToken);

/// <summary>
/// Optional write-side half-close support for streams returned by an
/// <see cref="ITcpConnectionHandler"/> or supplied by an injected client.
/// </summary>
public interface IHalfCloseableStream
{
    /// <summary>Completes the writing side while leaving the reading side usable.</summary>
    ValueTask CompleteWritingAsync(CancellationToken cancellationToken = default);
}

