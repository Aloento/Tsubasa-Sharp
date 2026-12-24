using System.Net.Sockets;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

/// <summary>
/// Opt-in packet-size discovery for the basic (plain, unframed) tunnel path.
/// Each side asks its peer for a sweep of PROBE frames at fixed wire sizes, counts
/// which sizes arrive, and sends the peer a SIZES declaration asking it to keep
/// its egress below the largest completely safe probed size. Both ends run the
/// same logic, so both directions of the path are measured. No application data
/// is carried in PROBEs; the wire format is the upstream-compatible PROBE frame.
/// </summary>
internal sealed class PathSizeCalibrator
{
    public const int MaxWire = TunnelDatagramSender.MaxWireDatagram;
    private const int Overhead = ProtocolConstants.DataOverhead;
    private const int RepeatPerSize = 12;
    private static readonly ushort[] ProbeSizes = [256, 384, 512, 640, 768, 832, 896, 928, 960, 992, 1024, 1056, 1088, 1120, 1152, 1184, 1200];
    private readonly TunnelDatagramSender _sender;
    private readonly string _role;
    private readonly object _gate = new();
    private readonly Dictionary<ushort, int> _arrivals = new();
    private uint _generation;
    private int _expected;
    private bool _measuring;
    private long _lastSafe;
    private SizeWindow _peerRequestedWindow;

    public PathSizeCalibrator(TunnelDatagramSender sender, string role)
    {
        _sender = sender;
        _role = role;
    }

    public void Attach(TunnelDatagramReceiver receiver)
    {
        receiver.ProbeRequestReceived += RespondToProbeRequest;
        receiver.ProbeReceived += ObserveProbe;
        receiver.ShapeReceived += ApplyPeerShape;
    }

    /// <summary>Runs an initial calibration shortly after the session is ready, then periodically.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try { await Task.Delay(150, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await CalibrateOnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { CliLog.Error(_role, $"size calibration failed: {ex.Message}"); }
            try { await Task.Delay(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task CalibrateOnceAsync(CancellationToken ct)
    {
        uint gen = ++_generation;
        var specs = new SizeProbeSpec[ProbeSizes.Length];
        for (int i = 0; i < specs.Length; i++) specs[i] = new SizeProbeSpec(ProbeSizes[i], RepeatPerSize);
        lock (_gate)
        {
            _arrivals.Clear();
            _expected = specs.Length * RepeatPerSize;
            _measuring = true;
        }
        _sender.SendRawControl(SizeProbeCodec.BuildProbeRequest(gen, specs));
        long deadline = Environment.TickCount64 + 2500;
        while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
        {
            int got;
            lock (_gate)
            {
                got = 0;
                foreach (int n in _arrivals.Values) got += n;
            }
            if (got >= _expected) break;
            await Task.Delay(10, ct).ConfigureAwait(false);
        }
        int safeMax = 0;
        int worstObserved = 0;
        bool anyMissing = false;
        lock (_gate)
        {
            _measuring = false;
            foreach (ushort size in ProbeSizes)
            {
                int got = _arrivals.TryGetValue(size, out int n) ? n : 0;
                int safeNeed = (RepeatPerSize * 9 + 9) / 10;
                if (got >= safeNeed && !anyMissing) safeMax = size;
                else
                {
                    anyMissing = true;
                    worstObserved = got;
                }
            }
        }
        SizeWindow requested;
        if (anyMissing && safeMax >= Overhead + TunnelFrameCodec.FragHeaderSize + 64)
            requested = new SizeWindow(safeMax + 1, MaxWire);
        else
            requested = default;
        var shape = new SizeShapeField((ushort)_generation, requested, (ushort)MaxWire);
        byte[] shapeField = SizeProbeCodec.EncodeShapeField(shape);
        byte[] shapeFrame = TunnelFrameCodec.JoinFields([(byte)TunnelFrameType.None], shapeField);
        _sender.SendRawControl(shapeFrame);
        lock (_gate)
        {
            _lastSafe = safeMax;
            _peerRequestedWindow = requested;
        }
        if (requested.IsActive)
            CliLog.Info(_role, $"size calibration gen={gen} safeWire={safeMax} declaredWindow=[{requested.Lo},{requested.Hi}] maxWire={MaxWire} probeSample={worstObserved}/{RepeatPerSize}");
        else
            CliLog.Info(_role, $"size calibration gen={gen} safeWire={(anyMissing ? safeMax : MaxWire)} no drop window; declaredWindow=none");
    }

    private void RespondToProbeRequest(uint generation, SizeProbeSpec[] specs)
    {
        // Receiver callbacks run under its receive gate. Never send a response
        // synchronously from there: the peer may be doing the same, and two
        // crossed callbacks would each wait for the other receiver's gate.
        _ = Task.Run(() =>
        {
            try
            {
                foreach (SizeProbeSpec spec in specs)
                {
                    int padTo = spec.Size - Overhead;
                    if (padTo < SizeProbeCodec.ProbeHeaderSize || spec.Size > MaxWire) continue;
                    byte[] probe = SizeProbeCodec.BuildProbe(generation, spec.Size, padTo);
                    // Keep each per-size group small (12 datagrams), then pause
                    // between sizes: a 200-datagram burst can overflow the receive
                    // buffer and look like path loss. On Windows a 4 ms sleep may
                    // round up to the 15.6 ms timer tick, so pause per group only.
                    for (int i = 0; i < spec.Count; i++) _sender.SendRawControl(probe);
                    Thread.Sleep(4);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or ArgumentException)
            {
                CliLog.Error(_role, $"probe response failed: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    private void ObserveProbe(uint generation, ushort size)
    {
        lock (_gate)
        {
            if (!_measuring || generation != _generation) return;
            _arrivals[size] = (_arrivals.TryGetValue(size, out int n) ? n : 0) + 1;
        }
    }

    private void ApplyPeerShape(SizeShapeField field)
    {
        _sender.ApplyShape(field.Window, field.MaxWire);
        CliLog.Info(_role, $"size shape from peer version={field.Version} window={field.Window} maxWire={field.MaxWire}");
    }
}
