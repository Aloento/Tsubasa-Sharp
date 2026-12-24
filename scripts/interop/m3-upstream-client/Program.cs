using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Protocol;
using TsubasaSharp.UpstreamStreams;

namespace M3UpstreamInterop;

/// <summary>
/// Test-only harness: a C# streams client (this repository's UpstreamStreams slice) against an
/// upstream relay process built from C:/CaChe/tsubasa-ref, with a TCP echo target behind it.
/// It is not product code and is not referenced by the solution.
/// </summary>
internal static class Program
{
    private const uint StreamToken = 0x4D335553;
    private static readonly bool Verbose = Environment.GetEnvironmentVariable("M3_INTEROP_VERBOSE") == "1";

    public static async Task<int> Main(string[] args)
    {
        string? relayExe = null;
        int payloadSize = 131072;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--relay-exe" && i + 1 < args.Length) relayExe = args[++i];
            else if (args[i] == "--size" && i + 1 < args.Length) payloadSize = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else
            {
                Console.Error.WriteLine($"unknown argument: {args[i]}");
                return 2;
            }
        }
        if (relayExe is null || !File.Exists(relayExe))
        {
            Console.Error.WriteLine("usage: M3UpstreamInterop --relay-exe <path> [--size N]");
            return 2;
        }
        try
        {
            return await RunAsync(relayExe, payloadSize).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"INTEROP FAIL: {ex}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string relayExe, int payloadSize)
    {
        var relayInfo = new ProcessStartInfo
        {
            FileName = relayExe,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        relayInfo.ArgumentList.Add("-life");
        relayInfo.ArgumentList.Add("120s");
        using Process relay = new() { StartInfo = relayInfo };
        if (!relay.Start()) throw new InvalidOperationException("could not start the Go relay harness");
        try
        {
            string readyLine = (await Task.Run(() => relay.StandardOutput.ReadLine()).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false))
                ?? throw new InvalidOperationException("Go relay harness closed stdout before READY");
            Console.WriteLine($"relay ready: {readyLine}");
            if (!TryParseReady(readyLine, out IPEndPoint? relayEndPoint, out IPEndPoint? echoEndPoint))
                throw new InvalidOperationException($"unexpected READY line: {readyLine}");

            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            socket.Connect(relayEndPoint!);
            socket.ReceiveTimeout = 250;
            socket.SendTimeout = 2000;

            // Fixed test PSK shared with scripts/interop/m3-upstream-relay/main.go.
            byte[] psk = new byte[32];
            for (int i = 0; i < psk.Length; i++) psk[i] = (byte)(i + 1);
            Session session = await HandshakeAsync(socket, psk).ConfigureAwait(false);
            try
            {
                Console.WriteLine($"handshake ok: version={session.Version} negotiated=0x{session.NegotiatedCapabilities:x}");
                if (!session.Has(StreamProtocol.CapStream))
                    throw new InvalidOperationException($"relay did not negotiate CapStream (0x{session.NegotiatedCapabilities:x})");

                var sendGate = new object();
                var reports = new LinkReports();
                var connection = new StreamConnection(
                    new StreamConnectionOptions { IsClient = true, MaxPacketSize = 1200, SendBuffer = 16384 },
                    packet =>
                    {
                        byte[] outer = OuterStreamFrame.Encode(StreamToken, packet.Span);
                        byte[] fields = reports.BuildFields();
                        byte[] plaintext = fields.Length == 0 ? outer : TunnelFrameCodec.JoinFields(outer, fields);
                        if (Verbose) Console.WriteLine($"send: packet={packet.Length} frame={outer.Length} fields={fields.Length} head={Head(packet.Span)}");
                        lock (sendGate)
                        {
                            byte[] wire = session.Send(plaintext);
                            socket.Send(wire);
                        }
                    });

                using var cts = new CancellationTokenSource();
                Exception? receiveFailure = null;
                Task receiveTask = Task.Run(() =>
                {
                    try { ReceiveLoop(socket, session, connection, reports, cts.Token); }
                    catch (Exception ex) { receiveFailure = ex; }
                });
                Task tickTask = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        try { await Task.Delay(50, cts.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        try { connection.Tick(); }
                        catch (Exception) when (cts.IsCancellationRequested) { break; }
                    }
                });
                try
                {
                    StreamChannel channel = connection.Open(echoEndPoint!.ToString());
                    Console.WriteLine($"open: stream={channel.Id} target={echoEndPoint} payload_bytes={payloadSize}");
                    byte[] payload = new byte[payloadSize];
                    for (int i = 0; i < payload.Length; i++)
                        payload[i] = (byte)((i * 31 + (i >> 8) * 17 + 0x5A) & 0xFF);
                    var elapsed = Stopwatch.StartNew();
                    for (int offset = 0; offset < payload.Length;)
                    {
                        int count = Math.Min(8192, payload.Length - offset);
                        await channel.WriteAsync(payload.AsMemory(offset, count)).ConfigureAwait(false);
                        offset += count;
                    }
                    channel.CompleteWrites();

                    using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    byte[] readBuffer = new byte[8192];
                    using var received = new MemoryStream();
                    while (true)
                    {
                        int n = await channel.ReadAsync(readBuffer, readCts.Token).ConfigureAwait(false);
                        if (n == 0) break;
                        received.Write(readBuffer, 0, n);
                    }
                    elapsed.Stop();
                    if (receiveFailure is not null)
                        throw new InvalidOperationException("receive loop failed", receiveFailure);
                    byte[] echoed = received.ToArray();
                    bool equal = echoed.Length == payload.Length && CryptographicOperations.FixedTimeEquals(echoed, payload);
                    string hash = Convert.ToHexString(SHA256.HashData(echoed)).ToLowerInvariant();
                    Console.WriteLine($"RESULT stream_id={channel.Id} target={echoEndPoint} payload_bytes={payload.Length} echoed_bytes={echoed.Length} sha256={hash} equal={equal} elapsed_ms={elapsed.ElapsedMilliseconds}");
                    if (!equal) throw new InvalidOperationException($"echo mismatch: expected {payload.Length} bytes, got {echoed.Length}");
                    Console.WriteLine("INTEROP PASS (C# UpstreamStreams <-> upstream relay streams <-> TCP echo)");
                    return 0;
                }
                finally
                {
                    cts.Cancel();
                    try { socket.Close(); } catch (Exception) { }
                    try { await Task.WhenAll(receiveTask, tickTask).ConfigureAwait(false); } catch (Exception) { }
                    connection.Close();
                }
            }
            finally
            {
                session.Dispose();
            }
        }
        finally
        {
            try { relay.StandardInput.Close(); } catch (Exception) { }
            try
            {
                using var waitCts = new CancellationTokenSource(3000);
                await relay.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                try { relay.Kill(entireProcessTree: true); } catch (Exception) { }
            }
        }
    }

    private static bool TryParseReady(string line, out IPEndPoint? relay, out IPEndPoint? echo)
    {
        relay = null;
        echo = null;
        if (!line.StartsWith("READY ", StringComparison.Ordinal)) return false;
        foreach (string part in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("udp=", StringComparison.Ordinal)) relay = ParseEndpoint(part[4..]);
            else if (part.StartsWith("echo=", StringComparison.Ordinal)) echo = ParseEndpoint(part[5..]);
        }
        return relay is not null && echo is not null;
    }

    private static IPEndPoint ParseEndpoint(string text)
    {
        int colon = text.LastIndexOf(':');
        if (colon <= 0) throw new FormatException($"bad host:port: {text}");
        return new IPEndPoint(IPAddress.Parse(text[..colon]), int.Parse(text[(colon + 1)..], CultureInfo.InvariantCulture));
    }

    private static async Task<Session> HandshakeAsync(Socket socket, byte[] psk)
    {
        byte[] buffer = new byte[65535];
        var overall = Stopwatch.StartNew();
        while (overall.Elapsed < TimeSpan.FromSeconds(10))
        {
            var initiator = new HandshakeInitiator(psk, ProtocolConstants.Version, ProtocolConstants.Version, StreamProtocol.CapStream);
            byte[] init = initiator.CreateInit();
            socket.Send(init);
            var attempt = Stopwatch.StartNew();
            while (attempt.Elapsed < TimeSpan.FromMilliseconds(1500))
            {
                int n;
                try { n = socket.Receive(buffer); }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset) { continue; }
                if (n <= 0) continue;
                HandshakeInitiatorResult result = initiator.Finish(buffer.AsSpan(0, n));
                if (result.Succeeded && result.Session is not null) return result.Session;
                if (result.IsRefusal)
                    throw new InvalidOperationException($"handshake refused: peer versions {result.PeerMinVersion}..{result.PeerMaxVersion}");
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        throw new TimeoutException("handshake did not succeed within 10s");
    }

    private static void ReceiveLoop(Socket socket, Session session, StreamConnection connection, LinkReports reports, CancellationToken ct)
    {
        byte[] buffer = new byte[65535];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = socket.Receive(buffer); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { continue; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }
            if (n <= 0) continue;
            SessionOpenResult opened = session.Open(buffer.AsSpan(0, n));
            if (Verbose) Console.WriteLine($"recv: datagram={n} open={opened.Status} plaintext={opened.Plaintext?.Length ?? 0}");
            if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) continue;
            reports.Received(opened.Header, n);
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
            if (Verbose) Console.WriteLine($"recv: plaintext={opened.Plaintext.Length} error={parsed.Error} frameType=0x{(parsed.Split is null ? 0 : parsed.Split.FrameBytes[0]):x2} frameBytes={parsed.Split?.FrameBytes.Length ?? 0}");
            if (parsed.Error != FrameParseError.None || parsed.Split is null) continue;
            if (!OuterStreamFrame.TryDecode(parsed.Split.FrameBytes, out uint token, out ReadOnlySpan<byte> packet)) continue;
            if (Verbose) Console.WriteLine($"recv: token=0x{token:x8} packet={packet.Length} head={Head(packet)}");
            if (Verbose && token == StreamToken)
            {
                try
                {
                    StreamPacket decoded = StreamPacket.Parse(packet);
                    Console.WriteLine($"  parsed: pn={decoded.PacketNumber} below={decoded.Below} reports=[{string.Join("; ", decoded.ReportFrames)}] frames=[{string.Join("; ", decoded.Frames)}]");
                }
                catch (Exception ex) { Console.WriteLine($"  parse error: {ex.GetType().Name}: {ex.Message} head={Head(packet, 80)}"); }
            }
            if (token != StreamToken) continue;
            connection.ReceivePacket(packet);
        }
    }

    private static string Head(ReadOnlySpan<byte> bytes, int max = 24) => Convert.ToHexString(bytes[..Math.Min(bytes.Length, max)]);

    /// <summary>
    /// Builds upstream tunnel FieldReport (tag 0x01, 37-byte value) from wire packets admitted by the
    /// session. The upstream link's path estimator needs these link-level delivery reports to grow its
    /// send window; the stream layer's TALLY reports are separate and do not replace them.
    /// Wire value: path u8 | ctr u64 | packets u64 | bytes u64 | recvAt u64 | hold u32 (all BE).
    /// </summary>
    private sealed class LinkReports
    {
        private sealed class PathState
        {
            public bool Any;
            public ulong HighNumber;
            public ulong HighCounter;
            public long HighAtMicroseconds;
            public ulong Packets;
            public ulong Bytes;
        }

        private readonly object _gate = new();
        private readonly long _epoch = Stopwatch.GetTimestamp();
        private readonly Dictionary<byte, PathState> _paths = new();

        private long NowMicroseconds() => Stopwatch.GetElapsedTime(_epoch).Ticks / 10;

        public void Received(DataPacketHeader header, int wireBytes)
        {
            long now = NowMicroseconds();
            lock (_gate)
            {
                if (!_paths.TryGetValue(header.Path, out PathState? path))
                {
                    path = new PathState();
                    _paths.Add(header.Path, path);
                }
                path.Packets++;
                path.Bytes += (ulong)wireBytes;
                if (!path.Any || header.Number > path.HighNumber)
                {
                    path.Any = true;
                    path.HighNumber = header.Number;
                    path.HighCounter = header.ToCounter();
                    path.HighAtMicroseconds = now;
                }
            }
        }

        public byte[] BuildFields()
        {
            lock (_gate)
            {
                if (_paths.Count == 0) return Array.Empty<byte>();
                var fields = new List<byte>();
                long now = NowMicroseconds();
                foreach ((byte pathIndex, PathState path) in _paths)
                {
                    if (!path.Any) continue;
                    byte[] field = new byte[2 + 37];
                    field[0] = 0x01; // FieldReport
                    field[1] = 37;
                    field[2] = pathIndex;
                    BinaryPrimitives.WriteUInt64BigEndian(field.AsSpan(3), path.HighCounter);
                    BinaryPrimitives.WriteUInt64BigEndian(field.AsSpan(11), path.Packets);
                    BinaryPrimitives.WriteUInt64BigEndian(field.AsSpan(19), path.Bytes);
                    BinaryPrimitives.WriteUInt64BigEndian(field.AsSpan(27), (ulong)Math.Max(0, path.HighAtMicroseconds));
                    uint held = (uint)Math.Clamp(now - path.HighAtMicroseconds, 0, uint.MaxValue);
                    BinaryPrimitives.WriteUInt32BigEndian(field.AsSpan(35), held);
                    fields.AddRange(field);
                }
                return fields.ToArray();
            }
        }
    }
}
