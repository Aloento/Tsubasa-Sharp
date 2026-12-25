namespace TsubasaSharp.Client.Relay;

/// <summary>Limits and timings for relay UDP datagram flows. All timings use the client <see cref="RelayStreamClientOptions.TimeProvider"/>.</summary>
public sealed class RelayUdpOptions
{
    /// <summary>Maximum concurrent UDP flows per client. Defaults to 256.</summary>
    public int MaxFlows { get; init; } = 256;

    /// <summary>Maximum received datagrams queued per flow before new datagrams are dropped (the client counts drops). Defaults to 64.</summary>
    public int MaxQueuedDatagrams { get; init; } = 64;

    /// <summary>Deadline for the relay to acknowledge an OPEN; retries are sent every <see cref="OpenRetryInterval"/>. Defaults to 5 seconds; <see cref="Timeout.InfiniteTimeSpan"/> disables the deadline.</summary>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Interval between duplicate OPEN frames while waiting for OPEN_ACK. Defaults to 250 ms.</summary>
    public TimeSpan OpenRetryInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    internal void Validate()
    {
        if (MaxFlows is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(MaxFlows), MaxFlows, "MaxFlows must be between 1 and 65535.");
        if (MaxQueuedDatagrams is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(MaxQueuedDatagrams), MaxQueuedDatagrams, "MaxQueuedDatagrams must be between 1 and 65535.");
        if (OpenTimeout != Timeout.InfiniteTimeSpan && (OpenTimeout <= TimeSpan.Zero || OpenTimeout.TotalMilliseconds > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(OpenTimeout), OpenTimeout, "OpenTimeout must be positive or Timeout.InfiniteTimeSpan.");
        if (OpenRetryInterval <= TimeSpan.Zero || OpenRetryInterval.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(OpenRetryInterval), OpenRetryInterval, "OpenRetryInterval must be positive and at most int.MaxValue milliseconds.");
    }
}
