using TsubasaSharp.Cli;
using TsubasaSharp.Crypto;
using TsubasaSharp.Crypto.Fec;

namespace TsubasaSharp.Protocol.Tests;

public class OuterFecHarqTests
{
    private static byte[] Psk() => TestData.Fill(0x5A, ProtocolConstants.KeySize);

    private static TunnelFrame ParseFrame(byte[] plaintext)
    {
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        Assert.True(parsed.Success);
        return parsed.Frame!;
    }

    private static byte[] Inner(int index, int payloadLength = 48)
    {
        byte[] payload = new byte[payloadLength];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(index * 29 + i * 11 + 5);
        return TunnelFrameCodec.BuildData(payload, (uint)index);
    }

    private static string[] SortedHex(IEnumerable<byte[]> values) =>
        values.Select(v => Convert.ToHexString(v)).Order().ToArray();

    private static NackPolicy ImmediatePolicy() => new()
    {
        Settle = TimeSpan.Zero,
        CopyGap = TimeSpan.Zero,
        RetryWait = TimeSpan.Zero,
        Deadline = TimeSpan.FromSeconds(30),
        CopiesPerTry = 1,
        MaxTries = 3,
    };

    [Fact]
    public void Requester_UnknownKShortfall_NacksAfterSettle_AndScalesRetriesAfterRepair()
    {
        var policy = new NackPolicy
        {
            Settle = TimeSpan.FromMilliseconds(50),
            CopyGap = TimeSpan.FromMilliseconds(20),
            RetryWait = TimeSpan.FromMilliseconds(100),
            Deadline = TimeSpan.FromMilliseconds(400),
            CopiesPerTry = 2,
            MaxTries = 2,
        };
        var requester = new OuterFecHarqRequester(policy, maxGenerations: 4);
        TimeSpan t0 = TimeSpan.Zero;
        TunnelFrame source0 = ParseFrame(TunnelFrameCodec.BuildFecData(7, 0, new byte[] { 1 }));
        TunnelFrame source2 = ParseFrame(TunnelFrameCodec.BuildFecData(7, 2, new byte[] { 2 }));
        TunnelFrame repair = ParseFrame(TunnelFrameCodec.BuildFecRepair(7, 4, 9, 1234, new byte[9]));

        Assert.True(requester.Observe(source0, t0));
        Assert.True(requester.Observe(source2, t0));
        Assert.True(requester.Observe(source0, t0));
        // Unknown k is still a shortfall (the sender knows k and answers from Have),
        // but the newest generation is held back until it has been quiet for Settle.
        Assert.Equal(1, requester.ShortfallGenerations);
        Assert.Equal(0, requester.MissingSourceCount(7));
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(49)));
        NackEntry beforeK = Assert.Single(requester.CollectDue(TimeSpan.FromMilliseconds(50)));
        Assert.Equal(new NackEntry(7, 2, 0), beforeK);

        Assert.True(requester.Observe(repair, TimeSpan.FromMilliseconds(50)));
        Assert.False(requester.Observe(repair, TimeSpan.FromMilliseconds(50)));
        Assert.True(requester.Observe(source0, TimeSpan.FromMilliseconds(50))); // duplicate source does not increase Have
        Assert.Equal(2, requester.MissingSourceCount(7));
        Assert.Equal(1, requester.ShortfallGenerations);

        // The newest generation must be quiet for Settle again after new evidence.
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(70)));
        Assert.Equal(new NackEntry(7, 3, 0), Assert.Single(requester.CollectDue(TimeSpan.FromMilliseconds(100))));
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(199)));
        Assert.Equal(new NackEntry(7, 3, 1), Assert.Single(requester.CollectDue(TimeSpan.FromMilliseconds(200))));
        Assert.Equal(new NackEntry(7, 3, 1), Assert.Single(requester.CollectDue(TimeSpan.FromMilliseconds(240))));
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(350))); // MaxTries reached
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(1000))); // Deadline passed
    }

    [Fact]
    public void Requester_TailGenerationsWaitForSettle_ThenOlderShortfallIsEligible()
    {
        var policy = new NackPolicy { Settle = TimeSpan.FromMilliseconds(50), CopyGap = TimeSpan.FromMilliseconds(20), RetryWait = TimeSpan.FromMilliseconds(100), CopiesPerTry = 2 };
        var requester = new OuterFecHarqRequester(policy, maxGenerations: 4);
        TimeSpan t0 = TimeSpan.Zero;
        TunnelFrame gen1Source = ParseFrame(TunnelFrameCodec.BuildFecData(1, 0, new byte[] { 9 }));
        TunnelFrame gen1Repair = ParseFrame(TunnelFrameCodec.BuildFecRepair(1, 2, 4, 77, new byte[4]));
        TunnelFrame gen2Source = ParseFrame(TunnelFrameCodec.BuildFecData(2, 0, new byte[] { 8 }));
        Assert.True(requester.Observe(gen1Source, t0));
        Assert.True(requester.Observe(gen1Repair, t0));
        Assert.True(requester.Observe(gen2Source, t0));
        // Both generations are among the newest two and have just shown evidence;
        // upstream holds them back until they have been quiet for Settle.
        Assert.Empty(requester.CollectDue(t0));
        IReadOnlyList<NackEntry> entries = requester.CollectDue(TimeSpan.FromMilliseconds(50));
        Assert.Equal(2, entries.Count);
        Assert.Contains(new NackEntry(1, 2, 0), entries);
        Assert.Contains(new NackEntry(2, 1, 0), entries);
        requester.MarkSolved(1);
        Assert.Equal(1, requester.ShortfallGenerations); // gen 2 is still open
        Assert.Equal(0, requester.MissingSourceCount(1));
        Assert.Equal(new NackEntry(2, 1, 0), Assert.Single(requester.CollectDue(TimeSpan.FromMilliseconds(70)))); // second copy
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(100))); // waits 2x RTT floor (60ms) after the pair
    }

    [Fact]
    public void Sender_AnswersNackWithFreshSeedRepair_AndRecoversTwoMissingSources()
    {
        var sender = new OuterFecSender(generationSources: 4, repairCount: 1, harq: OuterFecHarqOptions.Default);
        var policy = new NackPolicy { Settle = TimeSpan.FromMilliseconds(50), CopyGap = TimeSpan.FromMilliseconds(20), RetryWait = TimeSpan.FromMilliseconds(100) };
        var receiver = new OuterFecReceiver(32, harq: true, policy);
        TimeSpan t0 = TimeSpan.Zero;
        var sources = new TunnelFrame[4];
        var expected = new List<byte[]>();
        TunnelFrame? staticRepair = null;
        for (int i = 0; i < 4; i++)
        {
            byte[] inner = Inner(i);
            expected.Add(inner);
            foreach (byte[] outer in sender.Wrap(inner, t0))
            {
                TunnelFrame frame = ParseFrame(outer);
                if (frame.Type == (byte)TunnelFrameType.FecData) sources[frame.FecIdx] = frame;
                else if (frame.Type == (byte)TunnelFrameType.FecRepair) staticRepair = frame;
                else Assert.Fail($"unexpected outer frame type {frame.Type}");
            }
        }
        TunnelFrame repairFrame = staticRepair ?? throw new InvalidOperationException("static repair not emitted");
        Assert.Equal(4, sources.Length);
        Assert.Equal((byte)TunnelFrameType.FecRepair, repairFrame.Type);
        Assert.Equal(4, repairFrame.FecK);
        Assert.Equal(FecStripeEncoder.RepairSeed(0, 0), repairFrame.FecSeed);

        var delivered = new List<byte[]>();
        // Sources 1 and 2 are lost. One static repair is not enough for two erasures.
        delivered.AddRange(receiver.Accept(sources[0], t0));
        delivered.AddRange(receiver.Accept(sources[3], t0));
        delivered.AddRange(receiver.Accept(repairFrame, t0));
        Assert.Equal(2, delivered.Count);
        Assert.Equal(0, receiver.RecoveredSymbols);
        Assert.Equal(1, receiver.ShortfallGenerations);
        Assert.Empty(receiver.CollectDueNacks(TimeSpan.FromMilliseconds(49)));
        NackEntry nack = Assert.Single(receiver.CollectDueNacks(TimeSpan.FromMilliseconds(50)));
        Assert.Equal(new NackEntry(0, 3, 0), nack);

        TimeSpan answerAt = TimeSpan.FromMilliseconds(50);
        IReadOnlyList<byte[]> answerPlaintext = sender.AnswerNack(new[] { nack }, answerAt);
        TunnelFrame answer = ParseFrame(Assert.Single(answerPlaintext));
        Assert.Equal((byte)TunnelFrameType.FecRepair, answer.Type);
        Assert.Equal(0u, answer.FecGen);
        Assert.Equal(repairFrame.FecK, answer.FecK);
        Assert.Equal(repairFrame.FecE, answer.FecE);
        Assert.Equal(FecStripeEncoder.RepairSeed(0, 1), answer.FecSeed);
        Assert.NotEqual(repairFrame.FecSeed, answer.FecSeed);
        Assert.Equal(1, sender.RepairsAnswered);
        Assert.Equal(1, sender.RetainedGenerations);
        Assert.Equal(expected.Sum(v => (long)v.Length), sender.RetainedBytes);

        delivered.AddRange(receiver.Accept(answer, TimeSpan.FromMilliseconds(51)));
        Assert.Equal(4, delivered.Count);
        Assert.Equal(SortedHex(expected), SortedHex(delivered));
        Assert.Equal(2, receiver.RecoveredSymbols);
        Assert.Equal(0, receiver.ShortfallGenerations);
        Assert.Empty(receiver.CollectDueNacks(TimeSpan.FromMilliseconds(1000)));
    }

    [Fact]
    public void Sender_IgnoresDuplicateStaleUnknownAndEvictedNacks()
    {
        var options = new OuterFecHarqOptions { MaxRetainedGenerations = 1, Retention = TimeSpan.FromSeconds(5) };
        var sender = new OuterFecSender(generationSources: 4, repairCount: 1, harq: options);
        TimeSpan t0 = TimeSpan.Zero;
        for (int i = 0; i < 4; i++) _ = sender.Wrap(Inner(i), t0);
        Assert.Equal(1, sender.RetainedGenerations);

        TunnelFrame first = ParseFrame(Assert.Single(sender.AnswerNack(new[] { new NackEntry(0, 3, 0) }, t0)));
        Assert.Equal(FecStripeEncoder.RepairSeed(0, 1), first.FecSeed);
        Assert.Equal(1, sender.RepairsAnswered);
        int ignoredBefore = sender.NackEntriesIgnored;

        // Duplicate of the same Try and any lower Try are ignored without a new repair.
        Assert.Empty(sender.AnswerNack(new[] { new NackEntry(0, 3, 0), new NackEntry(0, 3, 0) }, t0));
        Assert.Equal(1, sender.RepairsAnswered);
        Assert.Equal(ignoredBefore + 2, sender.NackEntriesIgnored);

        // A retry with a higher Try may ask again; Try=1 adds the upstream spare.
        IReadOnlyList<byte[]> retry = sender.AnswerNack(new[] { new NackEntry(0, 3, 1) }, t0);
        Assert.Equal(2, retry.Count);
        uint[] retrySeeds = retry.Select(f => ParseFrame(f).FecSeed).ToArray();
        Assert.Equal(new[] { FecStripeEncoder.RepairSeed(0, 2), FecStripeEncoder.RepairSeed(0, 3) }, retrySeeds);
        Assert.Equal(3, sender.RepairsAnswered);
        Assert.Empty(sender.AnswerNack(new[] { new NackEntry(0, 3, 1) }, t0));

        // Unknown generations, an unsealed generation, and extreme Have/Try values do not throw.
        Assert.Empty(sender.AnswerNack(new[]
        {
            new NackEntry(99, 1, 0),
            new NackEntry(uint.MaxValue, ushort.MaxValue, byte.MaxValue),
            new NackEntry(0, ushort.MaxValue, 0), // stale Try below 2
        }, t0));
        Assert.True(sender.NackEntriesIgnored >= ignoredBefore + 5);

        // Seal a second generation; the first is evicted by the retention bound.
        for (int i = 0; i < 4; i++) _ = sender.Wrap(Inner(100 + i), t0);
        Assert.Equal(1, sender.RetainedGenerations);
        Assert.Empty(sender.AnswerNack(new[] { new NackEntry(0, 3, 2), new NackEntry(0, 0, 0) }, t0));
        IReadOnlyList<byte[]> gen1Answers = sender.AnswerNack(new[] { new NackEntry(1, 2, 0) }, t0);
        Assert.Equal(2, gen1Answers.Count);
        TunnelFrame gen1 = ParseFrame(gen1Answers[0]);
        Assert.Equal(1u, gen1.FecGen);
        Assert.Equal(FecStripeEncoder.RepairSeed(1, 1), gen1.FecSeed);
        Assert.Equal(FecStripeEncoder.RepairSeed(1, 2), ParseFrame(gen1Answers[1]).FecSeed);
    }

    [Fact]
    public void Retention_EnforcesGenerationCountAndByteBounds()
    {
        TimeSpan t0 = TimeSpan.Zero;
        var byCount = new OuterFecSender(generationSources: 2, repairCount: 1, harq: new OuterFecHarqOptions { MaxRetainedGenerations = 2 });
        for (int i = 0; i < 3; i++)
        {
            _ = byCount.Wrap(Inner(i * 2), t0);
            _ = byCount.Wrap(Inner(i * 2 + 1), t0);
        }
        Assert.Equal(2, byCount.RetainedGenerations);
        Assert.Empty(byCount.AnswerNack(new[] { new NackEntry(0, 1, 0) }, t0));
        _ = Assert.Single(byCount.AnswerNack(new[] { new NackEntry(1, 1, 0) }, t0));
        _ = Assert.Single(byCount.AnswerNack(new[] { new NackEntry(2, 1, 0) }, t0));

        const int innerLength = 100;
        var byBytes = new OuterFecSender(generationSources: 2, repairCount: 1, harq: new OuterFecHarqOptions { MaxRetainedGenerations = 64, MaxRetainedBytes = 500 });
        for (int i = 0; i < 3; i++)
        {
            _ = byBytes.Wrap(new byte[innerLength], t0);
            _ = byBytes.Wrap(new byte[innerLength], t0);
        }
        Assert.Equal(2, byBytes.RetainedGenerations);
        Assert.Equal(400, byBytes.RetainedBytes);
        Assert.Empty(byBytes.AnswerNack(new[] { new NackEntry(0, 1, 0) }, t0));
        Assert.True(byBytes.AnswerNack(new[] { new NackEntry(2, 1, 0) }, t0).Count > 0);
    }

    [Fact]
    public void Retention_ExpiresByAge_AndExpiredNackIsIgnoredSafely()
    {
        var sender = new OuterFecSender(generationSources: 2, repairCount: 1, harq: new OuterFecHarqOptions { Retention = TimeSpan.FromMilliseconds(100) });
        TimeSpan t0 = TimeSpan.Zero;
        _ = sender.Wrap(Inner(0), t0);
        _ = sender.Wrap(Inner(1), t0);
        Assert.Equal(1, sender.RetainedGenerations);
        sender.PruneRetained(TimeSpan.FromMilliseconds(99));
        Assert.Equal(1, sender.RetainedGenerations);
        Assert.Empty(sender.AnswerNack(new[] { new NackEntry(0, 1, 0) }, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(0, sender.RetainedGenerations);
        Assert.Equal(0, sender.RepairsAnswered);
    }

    [Fact]
    public void HarqDisabled_ProducesNoNacksAndDoesNotRetainSealedGenerations()
    {
        var sender = new OuterFecSender(generationSources: 2, repairCount: 1);
        var receiver = new OuterFecReceiver();
        TimeSpan t0 = TimeSpan.Zero;
        TunnelFrame[] frames = new TunnelFrame[3];
        int n = 0;
        for (int i = 0; i < 2; i++)
            foreach (byte[] outer in sender.Wrap(Inner(i), t0)) frames[n++] = ParseFrame(outer);
        // frames: source0, source1, static repair. Drop source0.
        Assert.False(sender.HarqEnabled);
        Assert.False(receiver.HarqEnabled);
        Assert.Equal(0, sender.RetainedGenerations);
        // Sources are delivered on arrival; the static repair reconstructs the dropped source.
        Assert.Single(receiver.Accept(frames[1], t0));
        IReadOnlyList<byte[]> repaired = receiver.Accept(frames[2], t0);
        Assert.Single(repaired);
        Assert.Equal(Inner(0), repaired[0]);
        Assert.Equal(1, receiver.RecoveredSymbols);
        Assert.Equal(0, receiver.ShortfallGenerations);
        Assert.Empty(receiver.CollectDueNacks(TimeSpan.FromSeconds(1)));
        Assert.Empty(receiver.CollectNackFrames(TimeSpan.FromSeconds(1)));
        Assert.Empty(sender.AnswerNack(new[] { new NackEntry(0, 1, 0) }, t0));
        TunnelFrame nack = ParseFrame(TunnelFrameCodec.BuildNack(new[] { new NackEntry(0, 1, 0) }));
        Assert.Empty(receiver.Accept(nack, t0));
        Assert.Equal(0, sender.RepairsAnswered);
        Assert.Equal(1, sender.RepairsSent); // the one static repair; no NACK-driven repairs
    }

    [Fact]
    public void InMemoryCliHarqLoop_OwnReceiverNacksUntouchedSenderAndRecovers()
    {
        using var pair = TestData.Handshake(Psk());
        using Session client = pair.Client!;
        using Session server = pair.Server!;
        NackPolicy policy = ImmediatePolicy();
        byte[] fields = FecFieldConfig.Build(1, harq: true, keep: true);
        var captured = new List<byte[]>();
        var clientSender = new TunnelDatagramSender(client, wire => captured.Add(wire), fecRepairs: 1, fecGeneration: 4, harq: true);
        var serverReceiver = new TunnelDatagramReceiver(harq: true, policy, fields);
        var clientReceiver = new TunnelDatagramReceiver(harq: true, policy, fields);
        var serverSender = new TunnelDatagramSender(server, wire => captured.Add(wire), fecRepairs: 1, fecGeneration: 4, harq: true);
        var expected = new List<byte[]>();
        var batches = new List<byte[][]>();

        for (int i = 0; i < 4; i++)
        {
            byte[] payload = new byte[300];
            Array.Fill(payload, (byte)(i + 1));
            for (int j = 0; j < payload.Length; j++) payload[j] ^= (byte)(j * 13 + i);
            expected.Add(payload);
            captured.Clear();
            clientSender.Send(payload);
            batches.Add(captured.ToArray());
        }
        Assert.Single(batches[0]);
        Assert.Single(batches[1]);
        Assert.Single(batches[2]);
        Assert.Equal(2, batches[3].Length); // last source + static repair

        var delivered = new List<byte[]>();
        delivered.AddRange(serverReceiver.Accept(server, batches[0][0]));
        // Drop both source frames in batches[1] and batches[2] (indices 1 and 2).
        delivered.AddRange(serverReceiver.Accept(server, batches[3][0]));
        delivered.AddRange(serverReceiver.Accept(server, batches[3][1])); // static repair
        Assert.Equal(2, delivered.Count);
        Assert.Equal(0, serverReceiver.RecoveredSymbols);

        IReadOnlyList<NackEntry> due = serverReceiver.CollectDueNacks(TimeSpan.Zero);
        NackEntry nackEntry = Assert.Single(due);
        Assert.Equal(new NackEntry(0, 3, 0), nackEntry);
        IReadOnlyList<byte[]> nackFrames = serverReceiver.BuildNackFrames(due);
        Assert.Single(nackFrames);

        // Server -> client NACK wire; client receive side records it as authenticated NACK.
        captured.Clear();
        serverSender.SendPlaintextFrames(nackFrames);
        Assert.Single(captured);
        Assert.Empty(clientReceiver.Accept(client, captured[0]));
        NackEntry[] received = clientReceiver.TakeReceivedNacks().ToArray();
        Assert.Equal(new[] { nackEntry }, received);
        Assert.Empty(clientReceiver.TakeReceivedNacks());

        captured.Clear();
        int answered = clientSender.AnswerNack(received);
        Assert.Equal(1, answered);
        Assert.Single(captured);
        delivered.AddRange(serverReceiver.Accept(server, captured[0]));
        Assert.Equal(4, delivered.Count);
        Assert.Equal(SortedHex(expected), SortedHex(delivered));
        Assert.Equal(2, serverReceiver.RecoveredSymbols);
        Assert.Empty(serverReceiver.CollectDueNacks(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void CliHarq_DatagramsStayWithinMtu_AndCarryFieldFecAdvertisement()
    {
        using var pair = TestData.Handshake(Psk());
        using Session client = pair.Client!;
        using Session server = pair.Server!;
        var captured = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, wire => captured.Add(wire), fecRepairs: 1, fecGeneration: 4, harq: true);
        byte[] payload = new byte[5000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 17 + 9);
        sender.Send(payload);
        sender.Flush();
        Assert.True(captured.Count > 4);
        byte[] expectedFields = FecFieldConfig.Build(1, harq: true, keep: true);
        Assert.Equal(new byte[] { 0x10, 0x07, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x05 }, expectedFields);
        Assert.Equal(11, FecFieldConfig.WireOverhead);
        int repairs = 0;
        foreach (byte[] wire in captured)
        {
            Assert.InRange(wire.Length, 1, TunnelDatagramSender.MaxWireDatagram);
            SessionOpenResult opened = server.Open(wire);
            Assert.Equal(SessionOpenStatus.Ok, opened.Status);
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext!);
            Assert.True(parsed.Success);
            Assert.True(parsed.Split!.HasFields);
            Assert.Equal(expectedFields, parsed.Split.FieldsBytes);
            Assert.True(parsed.Frame!.Type == (byte)TunnelFrameType.FecData || parsed.Frame.Type == (byte)TunnelFrameType.FecRepair);
            if (parsed.Frame.Type == (byte)TunnelFrameType.FecRepair) repairs++;
        }
        Assert.True(repairs > 0);
    }

    [Fact]
    public void CliHarq_RequiresFecAndParsesOptInFlag()
    {
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(new[] { "client", "--listen", "127.0.0.1:41001", "--server", "127.0.0.1:41002", "--password", "pw", "--harq" }));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(new[] { "server", "--listen", "127.0.0.1:41001", "--upstream", "127.0.0.1:41002", "--password", "pw", "--fec-repairs", "0", "--harq" }));
        RunOptions off = CommandLine.Parse(new[] { "client", "--listen", "127.0.0.1:41001", "--server", "127.0.0.1:41002", "--password", "pw", "--fec" });
        Assert.Equal(1, off.FecRepairs);
        Assert.False(off.Harq);
        RunOptions on = CommandLine.Parse(new[] { "server", "--listen", "127.0.0.1:41001", "--upstream", "127.0.0.1:41002", "--password", "pw", "--fec-gen", "4", "--fec-repairs", "1", "--harq" });
        Assert.True(on.Harq);
        Assert.Equal(4, on.FecGeneration);
        Assert.Equal(1, on.FecRepairs);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(new[] { "client", "--listen", "127.0.0.1:41001", "--server", "127.0.0.1:41002", "--password", "pw", "--fec", "--harq=true" }));
    }
}
