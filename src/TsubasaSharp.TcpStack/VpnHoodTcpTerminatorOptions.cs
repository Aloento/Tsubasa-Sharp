namespace TsubasaSharp.TcpStack;

/// <summary>Resource limits for <see cref="VpnHoodTcpTerminator"/>.</summary>
public sealed class VpnHoodTcpTerminatorOptions
{
    /// <summary>Maximum flows executing or waiting for their handler at once. Default 256.</summary>
    public int MaxConcurrentConnections { get; init; } = 256;

    /// <summary>Maximum emitted packets held by the adapter waiting for the sink, including the packet being written. Default 512.</summary>
    public int MaxEmittedPackets { get; init; } = 512;

    /// <summary>Maximum total emitted bytes held by the adapter, including the packet being written. Default 2 MiB.</summary>
    public int MaxEmittedBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>Size of each relay buffer, one per direction and flow. Default 16 KiB.</summary>
    public int RelayBufferSize { get; init; } = 16 * 1024;

    /// <summary>How long the handler may take to return the upstream stream. Default 30 seconds.</summary>
    public TimeSpan HandlerTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        if (MaxConcurrentConnections is < 1 or > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentConnections), MaxConcurrentConnections, "Must be between 1 and 65536.");
        }

        if (MaxEmittedPackets is < 1 or > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEmittedPackets), MaxEmittedPackets, "Must be between 1 and 65536.");
        }

        if (MaxEmittedBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEmittedBytes), MaxEmittedBytes, "Must be positive.");
        }

        if (RelayBufferSize is < 256 or > 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(RelayBufferSize), RelayBufferSize, "Must be between 256 bytes and 1 MiB.");
        }

        if (HandlerTimeout <= TimeSpan.Zero || HandlerTimeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(HandlerTimeout), HandlerTimeout, "Must be positive and fit a timer duration.");
        }
    }
}

