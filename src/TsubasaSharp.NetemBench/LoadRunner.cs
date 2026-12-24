using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TsubasaSharp.NetemBench;

internal static class LoadRunner
{
    private const int HeaderBytes = 17;
    private static readonly byte[] Magic = "TSNBM2B1"u8.ToArray();

    public static int Run(LoadOptions options)
    {
        long warmupTarget = (long)Math.Round(options.Pps * options.WarmupSeconds, MidpointRounding.AwayFromZero);
        long measureTarget = (long)Math.Round(options.Pps * options.DurationSeconds, MidpointRounding.AwayFromZero);
        if (measureTarget < 1) throw new ArgumentException("load: duration * pps rounded to zero");
        if (measureTarget > int.MaxValue - 1) throw new ArgumentException("load: measurement request count exceeds int32");
        if (warmupTarget > int.MaxValue - 1) throw new ArgumentException("load: warmup request count exceeds int32");

        var processStartTicks = Stopwatch.GetTimestamp();
        var processStartUtc = DateTimeOffset.UtcNow;
        var phases = new List<PhaseEvent>();
        void Phase(string name, string? detail = null)
        {
            long ns = TicksToNanoseconds(Stopwatch.GetTimestamp() - processStartTicks);
            phases.Add(new PhaseEvent(name, ns, DateTimeOffset.UtcNow));
            Console.Out.WriteLine(detail is null ? "PHASE " + name : "PHASE " + name + " " + detail);
            Console.Out.Flush();
        }

        byte[] tx = new byte[options.PayloadBytes];
        Magic.CopyTo(tx, 0);
        for (int i = HeaderBytes; i < tx.Length; i++) tx[i] = (byte)((i * 131 + 17) & 0xFF);
        byte[] bodyPattern = tx.AsSpan(HeaderBytes).ToArray();
        int runId = RandomNumberGenerator.GetInt32(1, int.MaxValue);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.ReceiveBufferSize = 4 * 1024 * 1024;
        socket.SendBufferSize = 4 * 1024 * 1024;
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        socket.Connect(options.Target);
        socket.ReceiveTimeout = 50;
        var localEndpoint = (IPEndPoint)socket.LocalEndPoint!;

        byte[] measurementSeen = new byte[(int)measureTarget];
        byte[] warmupSeen = new byte[(int)warmupTarget];
        long[] sendTicks = new long[(int)measureTarget];
        long[] rttTicks = new long[(int)measureTarget];
        var receiveState = new ReceiveState();
        var receiverControl = new ReceiverControl();
        var receiver = new Thread(() =>
        {
            try
            {
                ReceiveLoop(socket, bodyPattern, options.PayloadBytes, runId, warmupTarget, measureTarget,
                    warmupSeen, measurementSeen, sendTicks, rttTicks, receiveState, receiverControl);
            }
            catch (Exception ex)
            {
                receiverControl.Error = ex;
            }
        })
        {
            Name = "netem-load-receiver",
            IsBackground = true,
        };
        receiver.Start();

        long warmupFirst = 0, warmupLast = 0;
        long measureFirst = 0, measureLast = 0;
        bool stopped = false;
        try
        {
            Phase("warmup_begin", $"target={warmupTarget}");
            if (warmupTarget > 0)
                SendPhase(socket, tx, runId, phase: 0, warmupTarget, options.Pps, sendTicks: null, out warmupFirst, out warmupLast);
            Phase("warmup_end");
            Phase("settle_begin");
            SleepSeconds(options.SettleSeconds);
            Phase("settle_end");

            Phase("measurement_begin", $"target={measureTarget} pps={options.Pps}");
            if (options.PhaseSync)
            {
                string? go = Console.In.ReadLine();
                if (!string.Equals(go?.Trim(), "GO", StringComparison.Ordinal))
                    throw new IOException("phase sync expected GO on stdin, got " + (go is null ? "EOF" : "'" + go + "'"));
            }
            Phase("measurement_go");
            SendPhase(socket, tx, runId, phase: 1, measureTarget, options.Pps, sendTicks, out measureFirst, out measureLast);
            Phase("measurement_end", $"sent={measureTarget}");
            Phase("drain_begin");
            SleepSeconds(options.DrainSeconds);
            StopReceiver(socket, receiverControl, receiver);
            stopped = true;
            Phase("drain_end");
            if (receiverControl.Error is not null) throw new InvalidOperationException("receiver thread failed", receiverControl.Error);
        }
        finally
        {
            if (!stopped) StopReceiver(socket, receiverControl, receiver);
        }

        long[] rttSamples = ExtractRttSamples(rttTicks);
        Array.Sort(rttSamples);
        double elapsedSeconds = measureTarget > 1 && measureLast > measureFirst
            ? (measureLast - measureFirst) / (double)Stopwatch.Frequency
            : 1.0 / options.Pps;
        long echoPayloadBytes = (long)receiveState.MeasureUnique * options.PayloadBytes;
        double echoLossFraction = measureTarget > 0 ? (measureTarget - receiveState.MeasureUnique) / (double)measureTarget : 0;
        double goodputMbps = echoPayloadBytes * 8.0 / elapsedSeconds / 1_000_000.0;
        double offeredMbps = measureTarget * (double)options.PayloadBytes * 8.0 / elapsedSeconds / 1_000_000.0;
        double actualPps = measureTarget / elapsedSeconds;
        var rtt = new RttSummary(
            MinMs: rttSamples.Length > 0 ? RttMs(rttSamples[0]) : null,
            MeanMs: rttSamples.Length > 0 ? rttSamples.Average(RttMs) : null,
            P50Ms: PercentileMs(rttSamples, 0.50),
            P95Ms: PercentileMs(rttSamples, 0.95),
            P99Ms: PercentileMs(rttSamples, 0.99),
            MaxMs: rttSamples.Length > 0 ? RttMs(rttSamples[^1]) : null,
            Samples: rttSamples.Length);

        string? reportDirectory = Path.GetDirectoryName(Path.GetFullPath(options.ReportPath));
        if (!string.IsNullOrEmpty(reportDirectory)) Directory.CreateDirectory(reportDirectory);
        WriteReport(options, runId, localEndpoint, processStartUtc, warmupTarget, measureTarget,
            warmupFirst, warmupLast, measureFirst, measureLast, elapsedSeconds, actualPps, offeredMbps,
            echoPayloadBytes, echoLossFraction, goodputMbps, receiveState, rtt, phases);

        string resultLine = string.Create(CultureInfo.InvariantCulture,
            $"LOAD_RESULT label={options.Label} sent={measureTarget} unique_echoes={receiveState.MeasureUnique} " +
            $"echo_goodput_mbps={goodputMbps:F6} echo_loss_fraction={echoLossFraction:F6} " +
            $"rtt_p50_ms={(rtt.P50Ms.HasValue ? rtt.P50Ms.Value.ToString("F3", CultureInfo.InvariantCulture) : "n/a")} " +
            $"report={options.ReportPath}");
        Console.Out.WriteLine(resultLine);
        Console.Out.Flush();
        return 0;
    }

    private static void StopReceiver(Socket socket, ReceiverControl control, Thread receiver)
    {
        control.Stop = true;
        if (receiver.Join(2000)) return;
        try { socket.Dispose(); } catch (ObjectDisposedException) { }
        if (!receiver.Join(2000)) throw new TimeoutException("receiver thread did not stop after drain");
    }

    private static void ReceiveLoop(Socket socket, byte[] bodyPattern, int payloadBytes, int runId,
        long warmupTarget, long measureTarget, byte[] warmupSeen, byte[] measurementSeen,
        long[] sendTicks, long[] rttTicks, ReceiveState state, ReceiverControl control)
    {
        byte[] buffer = new byte[65536];
        while (!control.Stop)
        {
            int received;
            try
            {
                received = socket.Receive(buffer, SocketFlags.None);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
            {
                continue;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.Interrupted)
            {
                continue;
            }
            catch (SocketException) when (control.Stop)
            {
                break;
            }
            catch (ObjectDisposedException) when (control.Stop)
            {
                break;
            }
            if (received != payloadBytes)
            {
                state.InvalidLength++;
                DebugInvalid(state, buffer, received, "length");
                continue;
            }
            if (!buffer.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            {
                state.InvalidMagic++;
                DebugInvalid(state, buffer, received, "magic");
                continue;
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8)) != (uint)runId)
            {
                state.InvalidRunId++;
                DebugInvalid(state, buffer, received, "run_id");
                continue;
            }
            byte phase = buffer[12];
            int seq = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(13));
            if (!buffer.AsSpan(HeaderBytes, payloadBytes - HeaderBytes).SequenceEqual(bodyPattern))
            {
                state.InvalidBody++;
                DebugInvalid(state, buffer, received, "body");
                continue;
            }
            if (phase == 0)
            {
                if (seq >= 0 && seq < warmupTarget)
                {
                    if (warmupSeen[seq] == 0)
                    {
                        warmupSeen[seq] = 1;
                        state.WarmupUnique++;
                    }
                    else state.WarmupDuplicates++;
                }
                else
                {
                    state.InvalidPhaseOrSeq++;
                    DebugInvalid(state, buffer, received, "warmup_seq");
                }
            }
            else if (phase == 1)
            {
                if (seq >= 0 && seq < measureTarget)
                {
                    if (measurementSeen[seq] == 0)
                    {
                        measurementSeen[seq] = 1;
                        state.MeasureUnique++;
                        long sent = Volatile.Read(ref sendTicks[seq]);
                        if (sent > 0) rttTicks[seq] = Stopwatch.GetTimestamp() - sent;
                    }
                    else state.MeasureDuplicates++;
                }
                else
                {
                    state.InvalidPhaseOrSeq++;
                    DebugInvalid(state, buffer, received, "measurement_seq");
                }
            }
            else
            {
                state.InvalidPhaseOrSeq++;
                DebugInvalid(state, buffer, received, "phase");
            }
        }
    }

    private static void SendPhase(Socket socket, byte[] tx, int runId, byte phase, long count, int pps,
        long[]? sendTicks, out long firstSendTicks, out long lastSendTicks)
    {
        firstSendTicks = 0;
        lastSendTicks = 0;
        if (count <= 0) return;
        int batchSize = pps >= 1000 ? Math.Max(1, (int)Math.Round(pps / 1000.0, MidpointRounding.AwayFromZero)) : 1;
        long totalBatches = (count + batchSize - 1) / batchSize;
        double batchPeriodTicks = Stopwatch.Frequency * (double)batchSize / pps;
        long start = Stopwatch.GetTimestamp();
        long nextBatch = 0;
        long sent = 0;
        while (sent < count)
        {
            long dueBatches = Math.Min(totalBatches, (long)((Stopwatch.GetTimestamp() - start) / batchPeriodTicks) + 1);
            while (nextBatch < dueBatches && sent < count)
            {
                int inBatch = (int)Math.Min(batchSize, count - sent);
                for (int j = 0; j < inBatch; j++)
                {
                    int seq = (int)sent;
                    BinaryPrimitives.WriteUInt32LittleEndian(tx.AsSpan(8), (uint)runId);
                    tx[12] = phase;
                    BinaryPrimitives.WriteInt32LittleEndian(tx.AsSpan(13), seq);
                    if (sendTicks is not null) Volatile.Write(ref sendTicks[seq], Stopwatch.GetTimestamp());
                    long beforeSend = Stopwatch.GetTimestamp();
                    if (firstSendTicks == 0) firstSendTicks = beforeSend;
                    socket.Send(tx, SocketFlags.None);
                    lastSendTicks = Stopwatch.GetTimestamp();
                    sent++;
                }
                nextBatch++;
            }
            if (sent >= count) break;
            long nextDue = start + (long)Math.Ceiling(nextBatch * batchPeriodTicks);
            double remainMs = (nextDue - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remainMs > 2.0) Thread.Sleep((int)Math.Floor(remainMs - 1.0));
            else if (remainMs >= 0.45) Thread.Sleep(1);
            else if (remainMs > 0.05) Thread.Sleep(0);
            else Thread.Yield();
        }
    }

    private static void SleepSeconds(double seconds)
    {
        if (seconds <= 0) return;
        double ms = seconds * 1000.0;
        while (ms > 0)
        {
            int slice = (int)Math.Min(ms, 1000.0);
            if (slice < 1) slice = 1;
            Thread.Sleep(slice);
            ms -= slice;
        }
    }

    private static long[] ExtractRttSamples(long[] rttTicks)
    {
        int count = 0;
        for (int i = 0; i < rttTicks.Length; i++) if (rttTicks[i] > 0) count++;
        long[] samples = new long[count];
        int at = 0;
        for (int i = 0; i < rttTicks.Length; i++) if (rttTicks[i] > 0) samples[at++] = rttTicks[i];
        return samples;
    }

    private static double RttMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static double? PercentileMs(long[] sortedTicks, double percentile)
    {
        if (sortedTicks.Length == 0) return null;
        int index = (int)Math.Ceiling(percentile * sortedTicks.Length) - 1;
        index = Math.Clamp(index, 0, sortedTicks.Length - 1);
        return RttMs(sortedTicks[index]);
    }

    private static long TicksToNanoseconds(long ticks) =>
        (long)(ticks * (1_000_000_000.0 / Stopwatch.Frequency));

    private static void WriteReport(LoadOptions options, int runId, IPEndPoint localEndpoint, DateTimeOffset processStartUtc,
        long warmupTarget, long measureTarget, long warmupFirst, long warmupLast, long measureFirst, long measureLast,
        double elapsedSeconds, double actualPps, double offeredMbps, long echoPayloadBytes, double echoLossFraction,
        double goodputMbps, ReceiveState state, RttSummary rtt, List<PhaseEvent> phases)
    {
        using var stream = new FileStream(options.ReportPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("schema", "tsubasa-netem-load/1");
        writer.WriteString("label", options.Label);
        writer.WriteNumber("run_id", runId);
        writer.WriteString("target", options.Target.ToString());
        writer.WriteString("local_endpoint", localEndpoint.ToString());
        writer.WriteNumber("process_id", Environment.ProcessId);
        writer.WriteString("framework", RuntimeInformation.FrameworkDescription);
        writer.WriteString("runtime_identifier", RuntimeInformation.RuntimeIdentifier);
        writer.WriteString("process_start_utc", Iso(processStartUtc));
        writer.WriteNumber("payload_bytes", options.PayloadBytes);
        writer.WriteNumber("requested_pps", options.Pps);
        writer.WriteNumber("warmup_seconds", options.WarmupSeconds);
        writer.WriteNumber("settle_seconds", options.SettleSeconds);
        writer.WriteNumber("duration_seconds", options.DurationSeconds);
        writer.WriteNumber("drain_seconds", options.DrainSeconds);
        writer.WriteBoolean("phase_sync", options.PhaseSync);

        writer.WriteStartObject("warmup");
        writer.WriteNumber("target", warmupTarget);
        writer.WriteNumber("sent", warmupTarget);
        writer.WriteNumber("unique_echoes", state.WarmupUnique);
        writer.WriteNumber("duplicate_echoes", state.WarmupDuplicates);
        if (warmupLast > warmupFirst && warmupFirst > 0)
            writer.WriteNumber("elapsed_seconds", (warmupLast - warmupFirst) / (double)Stopwatch.Frequency);
        else writer.WriteNull("elapsed_seconds");
        writer.WriteEndObject();

        writer.WriteStartObject("measurement");
        writer.WriteNumber("target", measureTarget);
        writer.WriteNumber("sent", measureTarget);
        writer.WriteNumber("unique_echoes", state.MeasureUnique);
        writer.WriteNumber("missing_echoes", measureTarget - state.MeasureUnique);
        writer.WriteNumber("duplicate_echoes", state.MeasureDuplicates);
        writer.WriteNumber("invalid_replies", state.InvalidReplies);
        writer.WriteStartObject("invalid_replies_by_reason");
        writer.WriteNumber("length", state.InvalidLength);
        writer.WriteNumber("magic", state.InvalidMagic);
        writer.WriteNumber("run_id", state.InvalidRunId);
        writer.WriteNumber("body", state.InvalidBody);
        writer.WriteNumber("phase_or_seq", state.InvalidPhaseOrSeq);
        writer.WriteEndObject();
        writer.WriteNumber("echo_loss_fraction", echoLossFraction);
        writer.WriteNumber("elapsed_seconds", elapsedSeconds);
        writer.WriteNumber("actual_pps", actualPps);
        writer.WriteNumber("offered_mbps", offeredMbps);
        writer.WriteNumber("echo_payload_bytes", echoPayloadBytes);
        writer.WriteNumber("echo_payload_gb", echoPayloadBytes / 1_000_000_000.0);
        writer.WriteNumber("echo_goodput_mbps", goodputMbps);
        writer.WriteNumber("echo_goodput_mb_s", echoPayloadBytes / 1_000_000.0 / elapsedSeconds);
        writer.WriteStartObject("rtt_ms");
        WriteNullableNumber(writer, "min", rtt.MinMs);
        WriteNullableNumber(writer, "mean", rtt.MeanMs);
        WriteNullableNumber(writer, "p50", rtt.P50Ms);
        WriteNullableNumber(writer, "p95", rtt.P95Ms);
        WriteNullableNumber(writer, "p99", rtt.P99Ms);
        WriteNullableNumber(writer, "max", rtt.MaxMs);
        writer.WriteNumber("samples", rtt.Samples);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WriteStartArray("phases");
        foreach (PhaseEvent phase in phases)
        {
            writer.WriteStartObject();
            writer.WriteString("name", phase.Name);
            writer.WriteNumber("monotonic_ns", phase.MonotonicNs);
            writer.WriteString("utc", Iso(phase.Utc));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, double? value)
    {
        if (value.HasValue) writer.WriteNumber(name, value.Value);
        else writer.WriteNull(name);
    }

    private static string Iso(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private sealed class ReceiveState
    {
        public long WarmupUnique;
        public long WarmupDuplicates;
        public long MeasureUnique;
        public long MeasureDuplicates;
        public long InvalidLength;
        public long InvalidMagic;
        public long InvalidRunId;
        public long InvalidBody;
        public long InvalidPhaseOrSeq;
        public long InvalidReplies => InvalidLength + InvalidMagic + InvalidRunId + InvalidBody + InvalidPhaseOrSeq;
        private int _debugPrinted;
        private static readonly bool DebugEnabled = Environment.GetEnvironmentVariable("TSNBM_DEBUG_RECV") == "1";

        public void DebugOnce(byte[] buffer, int received, string reason)
        {
            if (!DebugEnabled || Interlocked.Exchange(ref _debugPrinted, 1) != 0) return;
            string preview = Convert.ToHexString(buffer.AsSpan(0, Math.Min(received, 32)));
            Console.Error.WriteLine($"netem-bench recv-invalid reason={reason} received={received} phase={buffer[12]} seq={BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(13))} hex={preview}");
        }
    }

    private static void DebugInvalid(ReceiveState state, byte[] buffer, int received, string reason) =>
        state.DebugOnce(buffer, received, reason);

    private sealed class ReceiverControl
    {
        public volatile bool Stop;
        public Exception? Error;
    }

    private readonly record struct PhaseEvent(string Name, long MonotonicNs, DateTimeOffset Utc);

    private readonly record struct RttSummary(double? MinMs, double? MeanMs, double? P50Ms, double? P95Ms, double? P99Ms, double? MaxMs, int Samples);
}

