using TsubasaSharp.Streams;

namespace TsubasaSharp.Client.Relay;

/// <summary>Options for <see cref="RelayStreamClient"/>. All timings are measured with <see cref="TimeProvider"/>.</summary>
public sealed class RelayStreamClientOptions
{
    /// <summary>Timeout of the first handshake attempt. Defaults to 250 ms.</summary>
    public TimeSpan HandshakeInitialTimeout { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Upper bound of the per-attempt handshake timeout after exponential doubling. Defaults to 5 seconds.</summary>
    public TimeSpan HandshakeMaxTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Overall deadline for completing the v2 handshake, including all attempts. Defaults to 30 seconds.
    /// <see cref="Timeout.InfiniteTimeSpan"/> disables the overall deadline; cancellation still stops retries.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time source for handshake retry timers and the owned <see cref="StreamMux"/> timers. Defaults to <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Optional mux tuning. The client always forces <see cref="StreamMuxOptions.Role"/> to
    /// <see cref="StreamMuxRole.Client"/> and <see cref="StreamMuxOptions.TimeProvider"/> to <see cref="TimeProvider"/>.
    /// </summary>
    public StreamMuxOptions? MuxOptions { get; init; }

    /// <summary>Limits and timings for relay UDP datagram flows. Null uses the <see cref="RelayUdpOptions"/> defaults.</summary>
    public RelayUdpOptions? UdpOptions { get; init; }
}
