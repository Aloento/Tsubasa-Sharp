using System.Globalization;
using System.Text.Json;

namespace TsubasaSharp.Cli;

/// <summary>
/// Writes the newline-delimited JSON control stream for <c>tun --control</c>. Human-readable logs stay on
/// stderr. Version 1 events are: <c>ready</c> (command=tun, interface, netstack, ipv6, server); <c>stats</c>
/// (timestampMs, activeConnections, totalConnections, bytesUp, bytesDown — aggregate counters from the TUN
/// data plane, where bytes are IP packet bytes); and <c>stopped</c>. No payload, rule text, key or
/// credential is ever written. Each event is one flushed line.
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

    public void WriteReady(string interfaceName, string netstack, bool ipv6, string server)
    {
        WriteLine(string.Concat(
            "{\"v\":1,\"event\":\"ready\",\"command\":\"tun\",\"interface\":\"",
            JsonEncodedText.Encode(interfaceName).ToString(),
            "\",\"netstack\":\"",
            JsonEncodedText.Encode(netstack).ToString(),
            "\",\"ipv6\":",
            ipv6 ? "true" : "false",
            ",\"server\":\"",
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
