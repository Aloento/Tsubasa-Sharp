using System.Net;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Cli;

/// <summary>
/// Writes the newline-delimited JSON control stream for <c>socks5 --control</c>.
/// This is the only type that touches stdout for that command; human-readable logs stay on stderr.
/// The version 1 event contract is:
///   ready:  v=1, event=ready, command=socks5, listen=actual bound endpoint (mixed SOCKS5 + HTTP proxy), server=relay endpoint
///   stats:  v=1, event=stats, timestampMs, activeConnections, totalConnections, bytesUp, bytesDown
///   health: v=1, event=health, peerReachable (true|false) — a control peer answered a reserved probe stream;
///           stats alone do not prove that the relay is still responding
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

    public void WriteReady(IPEndPoint listen, IPEndPoint server)
    {
        // JsonEncodedText is AOT-safe and returns a JSON string body without surrounding quotes.
        string listenJson = JsonEncodedText.Encode(listen.ToString()).ToString();
        string serverJson = JsonEncodedText.Encode(server.ToString()).ToString();
        WriteLine(string.Concat(
            "{\"v\":1,\"event\":\"ready\",\"command\":\"socks5\",\"listen\":",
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
