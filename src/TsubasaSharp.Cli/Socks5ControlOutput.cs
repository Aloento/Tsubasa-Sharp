using System.Net;
using System.Text;
using System.Text.Json;
using System.Globalization;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Cli;

/// <summary>
/// Writes the newline-delimited JSON control stream for the local proxy commands' <c>--control</c> option.
/// This is the only type that touches stdout for that command; human-readable logs stay on stderr.
/// The version 1 event contract is:
///   ready:  v=1, event=ready, command=socks5|http, listen=actual bound endpoint, server=relay endpoint
///   stats:  v=1, event=stats, timestampMs, activeConnections, totalConnections, bytesUp, bytesDown
///   health: v=1, event=health, peerReachable (true|false) — a control peer answered a reserved probe stream;
///           stats alone do not prove that the relay is still responding
///   connection: v=1, event=connection, id (positive monotonic per process), protocol (socks5|http-connect|
///           http-plain|unknown), targetHost (or null), targetPort (or null), connectedAtMs, closedAtMs (or null),
///           bytesUp, bytesDown, state (open|closed|failed|rejected), error (sanitized reason or null).
///           Emitted additively at the stats cadence for rows changed since the last flush (coalesced),
///           plus once for final rows before the last stats on shutdown. Targets are present only once parsed,
///           and no request lines, paths, headers, payloads, or credentials are included.
///   stopped: v=1, event=stopped (sent once after the best-effort final stats when shutdown follows ready)
/// Every object is written as one line and flushed immediately. The wire format is unchanged by the
/// mixed SOCKS5/HTTP listener: connection and byte counters cover both protocols.
/// </summary>
internal sealed class Socks5ControlOutput : IAsyncDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private bool _failed;
    private bool _disposed;

    public Socks5ControlOutput(Stream stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        _writer = new StreamWriter(stdout, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
    }

    public static Socks5ControlOutput OpenStandardOutput() => new(Console.OpenStandardOutput());

    public void WriteReady(IPEndPoint listen, IPEndPoint server, string command = "socks5")
    {
        // JsonEncodedText is AOT-safe and returns a JSON string body without surrounding quotes.
        string commandJson = JsonEncodedText.Encode(string.IsNullOrEmpty(command) ? "socks5" : command).ToString();
        string listenJson = JsonEncodedText.Encode(listen.ToString()).ToString();
        string serverJson = JsonEncodedText.Encode(server.ToString()).ToString();
        WriteLine(string.Concat(
            "{\"v\":1,\"event\":\"ready\",\"command\":\"",
            commandJson,
            "\",\"listen\":",
            "\"",
            listenJson,
            "\",\"server\":\"",
            serverJson,
            "\"}"));
    }

    public void WriteStats(Socks5Statistics statistics)
    {
        long timestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        WriteLine(FormattableString.Invariant(
            $"{{\"v\":1,\"event\":\"stats\",\"timestampMs\":{timestampMs},\"activeConnections\":{statistics.ActiveConnections},\"totalConnections\":{statistics.TotalConnections},\"bytesUp\":{statistics.BytesUp},\"bytesDown\":{statistics.BytesDown}}}"));
    }

    public void WriteHealth(bool peerReachable)
    {
        WriteLine(peerReachable
            ? "{\"v\":1,\"event\":\"health\",\"peerReachable\":true}"
            : "{\"v\":1,\"event\":\"health\",\"peerReachable\":false}");
    }

    public void WriteConnection(ProxyConnectionInfo connection)
    {
        string protocol = connection.Protocol switch
        {
            ProxyConnectionProtocol.Socks5 => "socks5",
            ProxyConnectionProtocol.HttpConnect => "http-connect",
            ProxyConnectionProtocol.HttpPlain => "http-plain",
            _ => "unknown",
        };
        string state = connection.State switch
        {
            ProxyConnectionState.Closed => "closed",
            ProxyConnectionState.Failed => "failed",
            ProxyConnectionState.Rejected => "rejected",
            _ => "open",
        };
        string host = connection.TargetHost is null
            ? "null"
            : "\"" + JsonEncodedText.Encode(connection.TargetHost).ToString() + "\"";
        string port = connection.TargetPort.HasValue
            ? connection.TargetPort.Value.ToString(CultureInfo.InvariantCulture)
            : "null";
        string closed = connection.ClosedAtMs.HasValue
            ? connection.ClosedAtMs.Value.ToString(CultureInfo.InvariantCulture)
            : "null";
        string error = connection.Error is null
            ? "null"
            : "\"" + JsonEncodedText.Encode(connection.Error).ToString() + "\"";
        WriteLine(string.Concat(
            FormattableString.Invariant(
                $"{{\"v\":1,\"event\":\"connection\",\"id\":{connection.Id},\"protocol\":\"{protocol}\",\"targetHost\":"),
            host,
            ",\"targetPort\":",
            port,
            ",\"connectedAtMs\":",
            connection.ConnectedAtMs.ToString(CultureInfo.InvariantCulture),
            ",\"closedAtMs\":",
            closed,
            ",\"bytesUp\":",
            connection.BytesUp.ToString(CultureInfo.InvariantCulture),
            ",\"bytesDown\":",
            connection.BytesDown.ToString(CultureInfo.InvariantCulture),
            ",\"state\":\"",
            state,
            "\",\"error\":",
            error,
            "}"));
    }

    public void WriteStopped() => WriteLine("{\"v\":1,\"event\":\"stopped\"}");

    private void WriteLine(string line)
    {
        lock (_gate)
        {
            if (_disposed || _failed) return;
            try
            {
                _writer.WriteLine(line);
                // AutoFlush already flushes after each WriteLine; keep the explicit flush alongside
                // the single WriteLine so every JSON object is visible to a reader immediately.
                _writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The proxy must survive a closed or broken control stream; report once on stderr.
                _failed = true;
                CliLog.Error("socks5", $"control stream write failed: {ex.Message}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        try
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// Coalesces per-flow observer callbacks into the latest row per id with a hard capacity. Callbacks only
/// take a short in-memory lock; a slow control stream delays only the stats loop and never the proxy data path.
/// </summary>
internal sealed class ConnectionTelemetryBuffer : IProxyConnectionObserver
{
    internal const int DefaultCapacity = 500;
    private readonly object _gate = new();
    private readonly Dictionary<long, ProxyConnectionInfo> _latest = new();
    private readonly HashSet<long> _dirty = [];
    private readonly int _capacity;

    internal ConnectionTelemetryBuffer(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

        public void OnConnectionChanged(ProxyConnectionInfo connection)
        {
            lock (_gate)
            {
                if (!_latest.ContainsKey(connection.Id) && _latest.Count >= _capacity)
            {
                long oldest = long.MaxValue;
                foreach (long existing in _latest.Keys)
                {
                    if (existing < oldest) oldest = existing;
                }

                _latest.Remove(oldest);
                _dirty.Remove(oldest);
            }

            _latest[connection.Id] = connection;
                _dirty.Add(connection.Id);
            }
        }

        internal int Count
        {
            get
            {
                lock (_gate) return _latest.Count;
            }
        }

        internal ProxyConnectionInfo[] Drain()
    {
        lock (_gate)
        {
            if (_dirty.Count == 0) return [];
            long[] ids = [.. _dirty];
            Array.Sort(ids);
            var result = new ProxyConnectionInfo[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                result[i] = _latest[ids[i]];
            }

            _dirty.Clear();
            return result;
        }
    }
}
