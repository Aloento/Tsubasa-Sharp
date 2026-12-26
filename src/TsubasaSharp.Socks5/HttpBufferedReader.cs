using System.Buffers;
using System.Globalization;

namespace TsubasaSharp.Socks5;

/// <summary>Buffered reads with per-operation idle deadlines and raw HTTP chunked-framing validation.</summary>
internal sealed class HttpBufferedReader
{
    private const int ReadBufferSize = 16 * 1024;
    private readonly ISocks5Connection _connection;
    private readonly TimeSpan _idleTimeout;
    private readonly CancellationToken _lifetimeToken;
    private readonly byte[] _buffer = new byte[ReadBufferSize];
    private int _start;
    private int _end;

    internal HttpBufferedReader(ISocks5Connection connection, TimeSpan idleTimeout, CancellationToken lifetimeToken)
    {
        _connection = connection;
        _idleTimeout = idleTimeout;
        _lifetimeToken = lifetimeToken;
    }

    internal int BufferedCount => _end - _start;

    internal byte[] DetachBuffered()
    {
        int count = _end - _start;
        if (count == 0)
        {
            _start = _end = 0;
            return [];
        }

        byte[] result = _buffer.AsSpan(_start, count).ToArray();
        _start = _end = 0;
        return result;
    }

    internal async ValueTask<HttpHeadRead> ReadHeadAsync(int maxHeaderBytes, CancellationToken ct)
    {
        if (maxHeaderBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHeaderBytes));
        }

        var writer = new ArrayBufferWriter<byte>(Math.Min(maxHeaderBytes, 1024));
        int matched = 0;
        try
        {
            while (writer.WrittenCount < maxHeaderBytes)
            {
                int b = await ReadByteAsync(ct).ConfigureAwait(false);
                if (b < 0)
                {
                    return writer.WrittenCount == 0
                        ? new HttpHeadRead(HttpHeadReadStatus.Eof, [])
                        : new HttpHeadRead(HttpHeadReadStatus.Malformed, []);
                }

                writer.GetSpan(1)[0] = (byte)b;
                writer.Advance(1);

                if (b == '\r')
                {
                    matched = matched == 2 ? 3 : 1;
                }
                else if (b == '\n')
                {
                    if (matched == 1)
                    {
                        matched = 2;
                    }
                    else if (matched == 3)
                    {
                        matched = 4;
                        break;
                    }
                    else
                    {
                        matched = 0;
                    }
                }
                else
                {
                    matched = 0;
                }
            }

            return matched == 4
                ? new HttpHeadRead(HttpHeadReadStatus.Ok, writer.WrittenSpan.ToArray())
                : new HttpHeadRead(HttpHeadReadStatus.TooLarge, []);
        }
        catch (TimeoutException)
        {
            return new HttpHeadRead(HttpHeadReadStatus.Timeout, writer.WrittenSpan.ToArray());
        }
    }

    internal async ValueTask<byte[]> ReadLineAsync(int maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        var writer = new ArrayBufferWriter<byte>(64);
        while (true)
        {
            int b = await ReadByteAsync(ct).ConfigureAwait(false);
            if (b < 0)
            {
                throw new EndOfStreamException("The HTTP message ended inside a line.");
            }

            if (b == '\n')
            {
                if (writer.WrittenCount == 0 || writer.WrittenSpan[^1] != '\r')
                {
                    throw new InvalidDataException("HTTP line endings must be CRLF.");
                }

                byte[] line = writer.WrittenSpan[..^1].ToArray();
                for (int i = 0; i < line.Length; i++)
                {
                    byte value = line[i];
                    if (value == '\r' || value == '\n' || (value < 0x20 && value != '\t') || value == 0x7F)
                    {
                        throw new InvalidDataException("The HTTP chunk line contains invalid octets.");
                    }
                }

                return line;
            }

            if (writer.WrittenCount >= maxBytes)
            {
                throw new InvalidDataException("The HTTP chunk line exceeded the configured limit.");
            }

            writer.GetSpan(1)[0] = (byte)b;
            writer.Advance(1);
        }
    }

    internal async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
    {
        if (destination.Length == 0)
        {
            return 0;
        }

        if (_start == _end && !await FillAsync(ct).ConfigureAwait(false))
        {
            return 0;
        }

        int count = Math.Min(destination.Length, _end - _start);
        _buffer.AsSpan(_start, count).CopyTo(destination.Span);
        _start += count;
        if (_start == _end)
        {
            _start = _end = 0;
        }

        return count;
    }

    internal async ValueTask ReadExactAsync(Memory<byte> destination, CancellationToken ct)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            int read = await ReadAsync(destination[offset..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The HTTP message ended before its declared body length.");
            }

            offset += read;
        }
    }

    internal async ValueTask CopyExactAsync(
        long length,
        ISocks5Connection destination,
        TimeSpan writeTimeout,
        CancellationToken lifetimeToken,
        CancellationToken ct,
        Action<int>? onWritten = null)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                int wanted = (int)Math.Min(buffer.Length, remaining);
                int read = await ReadAsync(buffer.AsMemory(0, wanted), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The HTTP message ended before its declared body length.");
                }

                await HttpProxyIo.WriteAsync(destination, buffer.AsMemory(0, read), writeTimeout, lifetimeToken, ct).ConfigureAwait(false);
                onWritten?.Invoke(read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal async ValueTask CopyToEofAsync(
        ISocks5Connection destination,
        TimeSpan writeTimeout,
        CancellationToken lifetimeToken,
        CancellationToken ct,
        Action<int>? onWritten = null)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int read = await ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                await HttpProxyIo.WriteAsync(destination, buffer.AsMemory(0, read), writeTimeout, lifetimeToken, ct).ConfigureAwait(false);
                onWritten?.Invoke(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal async ValueTask CopyChunkedAsync(
        ISocks5Connection destination,
        TimeSpan writeTimeout,
        CancellationToken lifetimeToken,
        CancellationToken ct,
        Action<int>? onWritten = null)
    {
        while (true)
        {
            byte[] sizeLine = await ReadLineAsync(HttpProxyProtocol.DefaultChunkLineBytes, ct).ConfigureAwait(false);
            long size = ParseChunkSize(sizeLine);
            await WriteLineAsync(destination, sizeLine, writeTimeout, lifetimeToken, ct, onWritten).ConfigureAwait(false);

            if (size == 0)
            {
                while (true)
                {
                    byte[] trailer = await ReadLineAsync(HttpProxyProtocol.DefaultChunkLineBytes, ct).ConfigureAwait(false);
                    if (trailer.Length > 0)
                    {
                        ValidateTrailerLine(trailer);
                    }

                    await WriteLineAsync(destination, trailer, writeTimeout, lifetimeToken, ct, onWritten).ConfigureAwait(false);
                    if (trailer.Length == 0)
                    {
                        return;
                    }
                }
            }

            await CopyExactAsync(size, destination, writeTimeout, lifetimeToken, ct, onWritten).ConfigureAwait(false);
            byte[] terminator = new byte[2];
            await ReadExactAsync(terminator, ct).ConfigureAwait(false);
            if (terminator[0] != '\r' || terminator[1] != '\n')
            {
                throw new InvalidDataException("The HTTP chunk data is not followed by CRLF.");
            }

            await HttpProxyIo.WriteAsync(destination, terminator, writeTimeout, lifetimeToken, ct).ConfigureAwait(false);
            onWritten?.Invoke(2);
        }
    }

    private static async ValueTask WriteLineAsync(
        ISocks5Connection destination,
        byte[] line,
        TimeSpan writeTimeout,
        CancellationToken lifetimeToken,
        CancellationToken ct,
        Action<int>? onWritten)
    {
        byte[] raw = new byte[line.Length + 2];
        line.CopyTo(raw, 0);
        raw[^2] = (byte)'\r';
        raw[^1] = (byte)'\n';
        await HttpProxyIo.WriteAsync(destination, raw, writeTimeout, lifetimeToken, ct).ConfigureAwait(false);
        onWritten?.Invoke(raw.Length);
    }

    private static long ParseChunkSize(byte[] line)
    {
        int extension = Array.IndexOf(line, (byte)';');
        int end = extension >= 0 ? extension : line.Length;
        while (end > 0 && (line[end - 1] == ' ' || line[end - 1] == '\t'))
        {
            end--;
        }

        if (end is <= 0 or > 16)
        {
            throw new InvalidDataException("The HTTP chunk size is invalid.");
        }

        long size = 0;
        for (int i = 0; i < end; i++)
        {
            int digit = HexValue(line[i]);
            if (digit < 0)
            {
                throw new InvalidDataException("The HTTP chunk size is invalid.");
            }

            size = checked((size * 16) + digit);
        }

        return size;
    }

    private static int HexValue(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => -1,
    };

    private static void ValidateTrailerLine(byte[] line)
    {
        int colon = Array.IndexOf(line, (byte)':');
        if (colon <= 0)
        {
            throw new InvalidDataException("The HTTP chunk trailer is malformed.");
        }

        string name = System.Text.Encoding.Latin1.GetString(line, 0, colon);
        if (!HttpProxyProtocol.IsToken(name))
        {
            throw new InvalidDataException("The HTTP chunk trailer name is invalid.");
        }

        if (name.Equals("content-length", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("host", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("connection", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("trailer", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("upgrade", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("proxy-connection", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("keep-alive", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The HTTP chunk trailer contains a forbidden field.");
        }

        for (int i = colon + 1; i < line.Length; i++)
        {
            byte value = line[i];
            if ((value < 0x20 && value != '\t') || value == 0x7F)
            {
                throw new InvalidDataException("The HTTP chunk trailer value is invalid.");
            }
        }
    }

    private async ValueTask<int> ReadByteAsync(CancellationToken ct)
    {
        if (_start == _end && !await FillAsync(ct).ConfigureAwait(false))
        {
            return -1;
        }

        return _buffer[_start++];
    }

    private async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        _start = _end = 0;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
        timeoutCts.CancelAfter(_idleTimeout);
        int read;
        try
        {
            read = await _connection.ReadAsync(_buffer.AsMemory(0, _buffer.Length), timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_lifetimeToken.IsCancellationRequested)
        {
            throw new TimeoutException("The HTTP connection was idle beyond the configured limit.");
        }

        if (read < 0 || read > _buffer.Length)
        {
            throw new IOException("The proxy connection returned an invalid byte count.");
        }

        _end = read;
        return read > 0;
    }
}

/// <summary>Write operations that bound each individual write with a timeout.</summary>
internal static class HttpProxyIo
{
    internal static async ValueTask WriteAsync(
        ISocks5Connection destination,
        ReadOnlyMemory<byte> data,
        TimeSpan timeout,
        CancellationToken lifetimeToken,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await destination.WriteAsync(data, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !lifetimeToken.IsCancellationRequested)
        {
            throw new TimeoutException("The HTTP write was idle beyond the configured limit.");
        }
    }

    internal static async ValueTask CompleteWritesAsync(
        ISocks5Connection destination,
        TimeSpan timeout,
        CancellationToken lifetimeToken,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await destination.CompleteWritesAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !lifetimeToken.IsCancellationRequested)
        {
            throw new TimeoutException("The HTTP half-close was idle beyond the configured limit.");
        }
    }
}
