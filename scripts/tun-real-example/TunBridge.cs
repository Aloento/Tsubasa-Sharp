using VpnHood.Net.Packets;
using VpnHood.Net.Packets.Extensions;
using VpnHood.Net.TcpStack.Abstractions;
using VpnHood.Net.Toolkit.Net;

namespace TunRealExample;

/// <summary>
/// Bridges real TUN packets and VpnHood.Net.TcpStack: read -> PacketBuilder.Parse -> ProcessIncoming,
/// and OnPacketSend -> validate/log -> write to the TUN fd. OnPacketSend may be called concurrently,
/// so writes and their logs are serialized.
/// </summary>
internal sealed class TunBridge
{
    private readonly LinuxTun _tun;
    private readonly ITcpStack _stack;
    private readonly Log _log;
    private readonly object _writeGate = new();
    private long _tunReadPackets, _tunReadBytes, _tunWritePackets, _tunWriteBytes;
    private long _inTcp, _inNonTcp, _outTcp, _outCallbacks, _outSequence;
    private long _inBadChecksum, _outBadChecksum, _readErrors, _writeErrors;

    public Exception? ReadLoopFailure { get; private set; }

    public long TunReadPackets => Interlocked.Read(ref _tunReadPackets);
    public long TunReadBytes => Interlocked.Read(ref _tunReadBytes);
    public long TunWritePackets => Interlocked.Read(ref _tunWritePackets);
    public long TunWriteBytes => Interlocked.Read(ref _tunWriteBytes);
    public long InTcp => Interlocked.Read(ref _inTcp);
    public long InNonTcp => Interlocked.Read(ref _inNonTcp);
    public long OutTcp => Interlocked.Read(ref _outTcp);
    public long OutCallbacks => Interlocked.Read(ref _outCallbacks);
    public long InBadChecksums => Interlocked.Read(ref _inBadChecksum);
    public long OutBadChecksums => Interlocked.Read(ref _outBadChecksum);
    public long ReadErrors => Interlocked.Read(ref _readErrors);
    public long WriteErrors => Interlocked.Read(ref _writeErrors);

    public TunBridge(LinuxTun tun, ITcpStack stack, Log log)
    {
        _tun = tun;
        _stack = stack;
        _log = log;
        _stack.OnPacketSend = OnStackPacket;
    }

    public void ReadLoop(CancellationToken ct)
    {
        var buffer = new byte[65536];
        _log.Line($"TUN-READ loop started fd={_tun.Fd} buffer={buffer.Length}");
        try {
            while (!ct.IsCancellationRequested) {
                if (!_tun.PollReadable(100))
                    continue; // poll timeout, cancellation is checked at the loop head
                var n = _tun.Read(buffer, out var errno);
                if (n < 0) {
                    if (errno == 11) continue; // EAGAIN
                    if (ct.IsCancellationRequested) break;
                    Interlocked.Increment(ref _readErrors);
                    _log.Line($"TUN-READ ERROR errno={errno}");
                    break;
                }
                if (n == 0) {
                    _log.Line("TUN-READ EOF (0 bytes)");
                    break;
                }

                var readIndex = Interlocked.Increment(ref _tunReadPackets);
                Interlocked.Add(ref _tunReadBytes, n);
                IpPacket packet;
                try {
                    packet = PacketBuilder.Parse(buffer.AsSpan(0, n));
                }
                catch (Exception ex) {
                    Interlocked.Increment(ref _readErrors);
                    _log.Line($"TUN->STACK #{readIndex} PARSE-ERROR len={n}: {ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                using (packet) {
                    var (ipOk, tcpOk, detail) = Inspect(packet);
                    if (packet.Protocol == IpProtocol.Tcp) Interlocked.Increment(ref _inTcp);
                    else Interlocked.Increment(ref _inNonTcp);
                    if (ipOk == false || tcpOk == false) {
                        Interlocked.Increment(ref _inBadChecksum);
                        _log.Line($"TUN->STACK #{readIndex} CHECKSUM-INVALID ipOk={Show(ipOk)} tcpOk={Show(tcpOk)} {detail}");
                    }
                    _log.Line($"TUN->STACK #{readIndex} READ len={n} {detail} ipck={Show(ipOk)} tcpck={Show(tcpOk)}");
                    // ProcessIncoming copies what it keeps; this using still owns and disposes the input packet.
                    _stack.ProcessIncoming(packet);
                }
            }
        }
        catch (Exception ex) {
            ReadLoopFailure = ex;
            Interlocked.Increment(ref _readErrors);
            _log.Line($"TUN-READ FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally {
            _log.Line("TUN-READ loop stopped");
        }
    }

    private void OnStackPacket(IpPacket packet)
    {
        try {
            var (ipOk, tcpOk, detail) = Inspect(packet);
            lock (_writeGate) {
                var seq = Interlocked.Increment(ref _outSequence);
                var len = packet.Buffer.Length;
                _log.Line($"STACK->TUN #{seq} WRITE len={len} {detail} ipck={Show(ipOk)} tcpck={Show(tcpOk)}");
                if (ipOk == false || tcpOk == false)
                    Interlocked.Increment(ref _outBadChecksum);
                try {
                    _tun.Write(packet.Buffer.Span);
                    Interlocked.Increment(ref _tunWritePackets);
                    Interlocked.Add(ref _tunWriteBytes, len);
                    _log.Line($"STACK->TUN #{seq} WRITTEN {len} bytes");
                }
                catch (Exception ex) {
                    Interlocked.Increment(ref _writeErrors);
                    _log.Line($"STACK->TUN #{seq} WRITE-ERROR: {ex.GetType().Name}: {ex.Message}");
                }
            }
            Interlocked.Increment(ref _outCallbacks);
            if (packet.Protocol == IpProtocol.Tcp)
                Interlocked.Increment(ref _outTcp);
        }
        finally {
            // The callback owns the packet; dispose it even when a log/write failed.
            packet.Dispose();
        }
    }

    private static (bool? IpOk, bool? TcpOk, string Detail) Inspect(IpPacket packet)
    {
        bool? ipOk = packet is IpV4Packet ipv4 ? ipv4.IsHeaderChecksumValid() : null;
        bool? tcpOk = null;
        string detail;
        if (packet.Protocol == IpProtocol.Tcp) {
            var tcp = packet.ExtractTcp();
            tcpOk = tcp.IsChecksumValid(packet.SourceAddressSpan, packet.DestinationAddressSpan);
            var options = tcp.Options.Length == 0 ? "-" : Convert.ToHexString(tcp.Options.Span);
            detail = $"{packet.SourceAddress}:{tcp.SourcePort} -> {packet.DestinationAddress}:{tcp.DestinationPort} " +
                     $"flags={Flags(tcp)} seq={tcp.SequenceNumber} ack={tcp.AcknowledgmentNumber} win={tcp.WindowSize} " +
                     $"tcpPayload={tcp.Payload.Length} tcpOptions={options}";
        }
        else {
            detail = $"{packet.SourceAddress} -> {packet.DestinationAddress} proto={packet.Protocol} payload={packet.Payload.Length}";
        }
        return (ipOk, tcpOk, detail);
    }

    private static string Flags(TcpPacket tcp)
    {
        Span<char> flags = stackalloc char[5];
        var n = 0;
        if (tcp.Synchronize) flags[n++] = 'S';
        if (tcp.Acknowledgment) flags[n++] = 'A';
        if (tcp.Finish) flags[n++] = 'F';
        if (tcp.Push) flags[n++] = 'P';
        if (tcp.Reset) flags[n++] = 'R';
        return n == 0 ? "-" : new string(flags[..n]);
    }

    private static string Show(bool? value) => value switch { true => "ok", false => "BAD", null => "n/a" };
}
