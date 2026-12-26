using System.Globalization;
using System.Text.Json;

namespace TsubasaSharp.Cli;

/// <summary>
/// Writes the newline-delimited JSON control stream for <c>tun --control</c>. Human-readable logs stay on
/// stderr. Version 1 events are: <c>ready</c> (command=tun, interface, netstack, ipv6, ipv6Mode, mtu, l3,
/// backend, server); <c>stats</c> (timestampMs, activeConnections, totalConnections, bytesUp, bytesDown —
/// aggregate counters from the active data plane, where bytes are IP packet bytes); and <c>stopped</c>.
/// <c>ipv6</c> is the negotiated result, <c>ipv6Mode</c> is off/auto/require, <c>mtu</c> is the negotiated
/// MTU, <c>l3</c> is true when the server-side Layer 3 gateway is carrying raw IP packets and
/// <c>backend</c> is the active backend (l3-datagram, legacy-l3-stream or local-termination). No payload,
/// rule text, key or credential is ever written. Each event is one flushed line.
/// </summary>
internal sealed class TunControlStream : IDisposable
{
    private readonly TextWriter _writer;
    private readonly object _gate = new();
    private bool _failed;
    private bool _disposed;

    public TunControlStream(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
    }

    public void WriteReady(string interfaceName, string netstack, bool ipv6, string server, bool l3, string? backend, string ipv6Mode, int mtu)
    {
        WriteLine(string.Concat(
            "{\"v\":1,\"event\":\"ready\",\"command\":\"tun\",\"interface\":\"",
            JsonEncodedText.Encode(interfaceName).ToString(),
            "\",\"ipv6\":",
            ipv6 ? "true" : "false",
            ",\"ipv6Mode\":\"",
            JsonEncodedText.Encode(ipv6Mode).ToString(),
            "\",\"mtu\":",
            mtu.ToString(CultureInfo.InvariantCulture),
            ",\"l3\":",
            l3 ? "true" : "false",
            ",\"backend\":\"",
            JsonEncodedText.Encode(backend ?? string.Empty).ToString(),
            "\",\"server\":\"",
            JsonEncodedText.Encode(server).ToString(),
            "\"}"));
    }

    public void WriteStats(long timestampMs, long activeConnections, long totalConnections, long bytesUp, long bytesDown)
    {
        WriteLine(FormattableString.Invariant(
            $"{{\"v\":1,\"event\":\"stats\",\"timestampMs\":{timestampMs},\"activeConnections\":{activeConnections},\"totalConnections\":{totalConnections},\"bytesUp\":{bytesUp},\"bytesDown\":{bytesDown}}}"));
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
                _writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _failed = true;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }
}
