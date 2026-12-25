using System.Diagnostics;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Core;

/// <summary>Outcome of one direct TCP connect probe.</summary>
public enum NodeLatencyState
{
    /// <summary>The TCP handshake completed before the timeout.</summary>
    Success,
    /// <summary>The configured timeout elapsed before the TCP handshake completed.</summary>
    Timeout,
    /// <summary>The connection attempt failed (DNS, refused, socket, or other connector error).</summary>
    Failed,
    /// <summary>The caller cancelled the probe.</summary>
    Cancelled,
}

/// <summary>
/// Result of a node latency probe. <see cref="Elapsed"/> is populated only for
/// <see cref="NodeLatencyState.Success"/> so timeouts and failures never render as "0 ms".
/// </summary>
public sealed record NodeLatencyResult
{
    /// <summary>Outcome discriminator.</summary>
    public required NodeLatencyState State { get; init; }

    /// <summary>TCP connect elapsed time; null unless <see cref="State"/> is <see cref="NodeLatencyState.Success"/>.</summary>
    public TimeSpan? Elapsed { get; init; }

    /// <summary>Safe, bounded error description; null only for a successful probe.</summary>
    public string? Error { get; init; }

    /// <summary>True when the TCP handshake completed and <see cref="Elapsed"/> is available.</summary>
    public bool IsSuccess => State == NodeLatencyState.Success;

    internal static NodeLatencyResult Succeeded(TimeSpan elapsed) => new()
    {
        State = NodeLatencyState.Success,
        Elapsed = elapsed,
    };

    internal static NodeLatencyResult TimedOut() => new()
    {
        State = NodeLatencyState.Timeout,
        Error = "The TCP connect attempt timed out.",
    };

    internal static NodeLatencyResult Cancelled() => new()
    {
        State = NodeLatencyState.Cancelled,
        Error = "The probe was cancelled.",
    };

    internal static NodeLatencyResult Failed(string error) => new()
    {
        State = NodeLatencyState.Failed,
        Error = BoundError(error),
    };

    internal static string BoundError(string message) =>
        message.Length <= NodeLatencyProbe.MaxErrorLength
            ? message
            : message[..(NodeLatencyProbe.MaxErrorLength - 3)] + "...";
}

/// <summary>
/// Establishes a TCP connection to <paramref name="host"/>:<paramref name="port"/> and disposes it before completion.
/// The default implementation uses <see cref="TcpClient.ConnectAsync(string, int, CancellationToken)"/>.
/// </summary>
public delegate Task NodeTcpConnector(string host, int port, CancellationToken cancellationToken);

/// <summary>
/// Bounded, direct TCP connect latency probe for a node endpoint.
/// </summary>
/// <remarks>
/// <para>
/// This probe only opens and closes a TCP connection to <c>ServerHost:ServerPort</c>. It sends no payload and
/// performs no echo, handshake, proxy protocol exchange, or tunnelling. It does not use an application proxy and
/// does not read or mutate any engine/controller state, so it is safe to call while connected. The measured
/// value is the direct TCP handshake time to the node endpoint, not tunneled round-trip latency through Tsubasa.
/// </para>
/// <para>
/// Hostname resolution, IPv4/IPv6 selection, and happy-eyeballs behavior are delegated to
/// <see cref="TcpClient"/>. No DNS result is cached or assumed. The default connector cancels its socket attempt
/// with the linked token, and <see cref="Task.WaitAsync(CancellationToken)"/> enforces the timeout and caller
/// cancellation even when an injected connector ignores its token.
/// </para>
/// <para>
/// <see cref="ProbeAsync(ClientProfile, TimeSpan, CancellationToken)"/> and
/// <see cref="ProbeAsync(string, int, TimeSpan, CancellationToken)"/> return a
/// <see cref="NodeLatencyState.Cancelled"/> result for caller cancellation. Invalid arguments and invalid
/// profiles throw typed argument/validation exceptions. <see cref="ProbeManyAsync"/> instead propagates caller
/// cancellation as <see cref="OperationCanceledException"/> and turns per-profile failures into result items.
/// </para>
/// <para>
/// Instances hold only an immutable connector delegate and are safe for concurrent calls. Error text is built
/// from fixed descriptions or public socket/exception type names and is capped at <see cref="MaxErrorLength"/>
/// characters; raw exception messages, host names, and exception data are never exposed.
/// </para>
/// </remarks>
public sealed class NodeLatencyProbe
{
    /// <summary>Default maximum number of probes in flight for <see cref="ProbeManyAsync"/>.</summary>
    public const int DefaultMaxConcurrency = 4;

    /// <summary>Maximum length of <see cref="NodeLatencyResult.Error"/> text in characters.</summary>
    public const int MaxErrorLength = 160;

    /// <summary>Largest timeout accepted by a probe.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(5);

    private readonly NodeTcpConnector _connector;

    /// <summary>Creates a probe using <see cref="TcpClient"/> TCP connects.</summary>
    public NodeLatencyProbe()
        : this(DefaultConnectAsync)
    {
    }

    /// <summary>Creates a probe with an injectable TCP connect operation.</summary>
    /// <param name="connector">Connects to host:port and completes once connected; must dispose its socket.</param>
    public NodeLatencyProbe(NodeTcpConnector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        _connector = connector;
    }

    /// <summary>Probes the node endpoint described by <paramref name="profile"/> (host and port only).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="ClientProfileValidationException"><paramref name="profile"/> is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive or exceeds <see cref="MaxTimeout"/>.</exception>
    public async Task<NodeLatencyResult> ProbeAsync(ClientProfile profile, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateTimeout(timeout);
        profile.Validate();
        return await ProbeCoreAsync(profile.ServerHost, profile.ServerPort, timeout, ct).ConfigureAwait(false);
    }

    /// <summary>Probes a host and port directly without constructing a profile.</summary>
    /// <exception cref="ArgumentException"><paramref name="host"/> is empty or contains whitespace/control characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="port"/> is outside 1..65535 or <paramref name="timeout"/> is invalid.</exception>
    public Task<NodeLatencyResult> ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        ValidateEndpoint(host, port);
        ValidateTimeout(timeout);
        return ProbeCoreAsync(host, port, timeout, ct);
    }

    /// <summary>
    /// Probes many profiles with at most <paramref name="maxConcurrency"/> probes in flight. Results preserve the
    /// input order. Individual failures, timeouts, and invalid profiles become result items and do not throw;
    /// caller cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="profiles"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConcurrency"/> is less than 1, or <paramref name="timeout"/> is invalid.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<IReadOnlyList<NodeLatencyResult>> ProbeManyAsync(
        IEnumerable<ClientProfile> profiles,
        TimeSpan timeout,
        int maxConcurrency = DefaultMaxConcurrency,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ValidateTimeout(timeout);
        if (maxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "Max concurrency must be at least 1.");
        }

        ClientProfile[] items = profiles.ToArray();
        ct.ThrowIfCancellationRequested();

        var results = new NodeLatencyResult[items.Length];
        if (items.Length == 0)
        {
            return Array.AsReadOnly(results);
        }

        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var tasks = new Task[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            int index = i;
            ClientProfile? profile = items[i];
            tasks[i] = RunOneAsync(profile, index);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Array.AsReadOnly(results);

        async Task RunOneAsync(ClientProfile? profile, int index)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                results[index] = await ProbeOneIsolatedAsync(profile, timeout, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private async Task<NodeLatencyResult> ProbeOneIsolatedAsync(ClientProfile? profile, TimeSpan timeout, CancellationToken ct)
    {
        if (profile is null)
        {
            return NodeLatencyResult.Failed("The profile is null.");
        }

        try
        {
            return await ProbeAsync(profile, timeout, ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return NodeLatencyResult.Failed("The profile is invalid: " + ex.Message);
        }
    }

    private async Task<NodeLatencyResult> ProbeCoreAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return NodeLatencyResult.Cancelled();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        CancellationToken linked = timeoutCts.Token;

        long startedAt = Stopwatch.GetTimestamp();
        Task connectTask;
        try
        {
            connectTask = _connector(host, port, linked);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    return NodeLatencyResult.Cancelled();
                }

                if (timeoutCts.IsCancellationRequested)
                {
                    return NodeLatencyResult.TimedOut();
                }
            }

            if (ex is TimeoutException)
            {
                return NodeLatencyResult.TimedOut();
            }

            return NodeLatencyResult.Failed(SafeError(ex));
        }

        if (connectTask is null)
        {
            return NodeLatencyResult.Failed("Connection failed: the connector returned no operation.");
        }

        try
        {
            await connectTask.WaitAsync(linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ObserveAbandoned(connectTask);
            return NodeLatencyResult.Cancelled();
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            ObserveAbandoned(connectTask);
            return NodeLatencyResult.TimedOut();
        }
        catch (TimeoutException)
        {
            return NodeLatencyResult.TimedOut();
        }
        catch (Exception ex)
        {
            return NodeLatencyResult.Failed(SafeError(ex));
        }

        return NodeLatencyResult.Succeeded(Stopwatch.GetElapsedTime(startedAt));
    }

    private static void ObserveAbandoned(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed =>
            {
                _ = completed.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static string SafeError(Exception exception)
    {
        string message = exception switch
        {
            SocketException socketException => "Connection failed: " + socketException.SocketErrorCode + ".",
            ArgumentException => "Connection failed: the server host or port is not valid.",
            ObjectDisposedException => "Connection failed: the socket was closed before the connection completed.",
            IOException => "Connection failed: the socket reported an I/O error.",
            _ => "Connection failed: " + exception.GetType().Name + ".",
        };
        return NodeLatencyResult.BoundError(message);
    }

    private static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaxTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                $"Timeout must be greater than zero and at most {MaxTimeout}.");
        }
    }

    private static void ValidateEndpoint(string host, int port)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Length == 0 || host.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ArgumentException(
                "Server host must be non-empty and contain no whitespace or control characters.",
                nameof(host));
        }

        if (port is < ClientProfile.MinServerPort or > ClientProfile.MaxServerPort)
        {
            throw new ArgumentOutOfRangeException(
                nameof(port),
                port,
                $"Port must be in {ClientProfile.MinServerPort}..{ClientProfile.MaxServerPort}.");
        }
    }

    private static async Task DefaultConnectAsync(string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
    }
}
