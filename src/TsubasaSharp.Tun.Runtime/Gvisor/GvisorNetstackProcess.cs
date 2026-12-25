using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// Owns one gVisor helper process. stdin/stdout carry framed raw IP packets (2-byte big-endian
/// length prefix); stderr is drained into a bounded diagnostic buffer and never mixed with packets.
/// The helper is a child process: it inherits no TUN handle and is asked to exit by closing stdin.
/// </summary>
internal sealed class GvisorNetstackProcess : IAsyncDisposable
{
    internal const int FrameHeaderLength = 2;
    private const int MaxFrameLength = 0xffff;

    private readonly Process _process;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly StringBuilder _diagnostics = new();
    private readonly object _diagnosticsGate = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _stderrPump;
    private readonly int _maxDiagnosticsChars;
    private int _disposed;

    private GvisorNetstackProcess(Process process, int maxDiagnosticsChars)
    {
        _process = process;
        _maxDiagnosticsChars = maxDiagnosticsChars;
        _input = process.StandardInput.BaseStream;
        _output = process.StandardOutput.BaseStream;
        _stderrPump = PumpDiagnosticsAsync(process.StandardError, maxDiagnosticsChars);
    }

    /// <summary>Starts the helper connected to <paramref name="bridgeEndPoint"/> with the shared secret.</summary>
    public static GvisorNetstackProcess Start(GvisorNetstackOptions options, IPEndPoint bridgeEndPoint, string token)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(bridgeEndPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        options.Validate();

        string helperPath = GvisorHelperLocator.ResolveRequired(options.HelperPath);
        var startInfo = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        startInfo.ArgumentList.Add("--bridge");
        startInfo.ArgumentList.Add(bridgeEndPoint.ToString());
        startInfo.ArgumentList.Add("--token");
        startInfo.ArgumentList.Add(token);
        startInfo.ArgumentList.Add("--mtu");
        startInfo.ArgumentList.Add(options.Mtu.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(options.LogPath))
        {
            startInfo.ArgumentList.Add("--log");
            startInfo.ArgumentList.Add(options.LogPath);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new GvisorHelperUnavailableException($"The gVisor helper '{helperPath}' did not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new GvisorHelperUnavailableException($"The gVisor helper '{helperPath}' could not be started: {ex.Message}", ex);
        }

        return new GvisorNetstackProcess(process, options.MaxDiagnosticsChars);
    }

    /// <summary>Bounded helper stderr (diagnostics only; never packet data).</summary>
    public string Diagnostics
    {
        get
        {
            lock (_diagnosticsGate)
                return _diagnostics.ToString();
        }
    }

    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }

    public int ExitCode
    {
        get
        {
            try { return _process.HasExited ? _process.ExitCode : int.MinValue; }
            catch (InvalidOperationException) { return int.MinValue; }
        }
    }

    /// <summary>Describes an unexpected helper exit with its bounded stderr tail.</summary>
    public GvisorHelperFailedException CreateFailure(string context)
    {
        int code = ExitCode;
        string diagnostics = Diagnostics.Trim();
        const int tailLimit = 1024;
        if (diagnostics.Length > tailLimit)
            diagnostics = diagnostics[^tailLimit..];
        string suffix = diagnostics.Length == 0 ? string.Empty : " Helper diagnostics: " + diagnostics;
        return new GvisorHelperFailedException(
            string.Create(CultureInfo.InvariantCulture, $"{context}: the gVisor helper exited (code {(code == int.MinValue ? -1 : code)}).{suffix}"),
            diagnostics);
    }

    /// <summary>Queues one raw IP packet to the helper. Frames are length-prefixed and written atomically per frame.</summary>
    public async ValueTask SendPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (packet.Length is <= 0 or > MaxFrameLength)
            throw new ArgumentOutOfRangeException(nameof(packet), packet.Length, "An IP packet must be 1..65535 bytes.");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!HasExited)
            {
                byte[] frame = new byte[packet.Length + FrameHeaderLength];
                BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)packet.Length);
                packet.Span.CopyTo(frame.AsSpan(FrameHeaderLength));
                try
                {
                    await _input.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                    await _input.FlushAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }
            throw CreateFailure("Failed to send a packet to the gVisor helper");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Reads one framed raw IP packet; null means the helper closed stdout at a frame boundary.</summary>
    public async ValueTask<byte[]?> ReadPacketAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        byte[] header = new byte[FrameHeaderLength];
        try
        {
            int first = await _output.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (first == 0) return null;
            await _output.ReadExactlyAsync(header.AsMemory(1), cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return null;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(header);
        if (length == 0) return [];
        byte[] packet = new byte[length];
        try
        {
            await _output.ReadExactlyAsync(packet, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return null;
        }
        return packet;
    }

    private async Task PumpDiagnosticsAsync(StreamReader reader, int maxChars)
    {
        char[] buffer = new char[512];
        try
        {
            while (true)
            {
                int read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0) return;
                lock (_diagnosticsGate)
                {
                    _diagnostics.Append(buffer, 0, read);
                    if (_diagnostics.Length > maxChars)
                    {
                        int remove = _diagnostics.Length - maxChars;
                        _diagnostics.Remove(0, remove);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>Closes stdin so the helper stops, waits briefly for a clean exit, then kills the process tree.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _input.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { _process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            try { await _process.WaitForExitAsync().ConfigureAwait(false); } catch (InvalidOperationException) { }
        }
        try { await _stderrPump.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch (TimeoutException) { } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _process.Dispose();
        _writeLock.Dispose();
    }
}
