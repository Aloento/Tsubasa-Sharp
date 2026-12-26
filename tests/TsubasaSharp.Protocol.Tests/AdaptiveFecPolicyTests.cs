using TsubasaSharp.Crypto.Fec;

namespace TsubasaSharp.Protocol.Tests;

public sealed class AdaptiveFecPolicyTests
{
    private static TunnelFrame ParseFrame(byte[] plaintext)
    {
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        Assert.True(parsed.Success);
        return parsed.Frame!;
    }

    private static byte[] Inner(int index, int length = 40)
    {
        byte[] payload = new byte[length];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(index * 29 + i * 11 + 5);
        return TunnelFrameCodec.BuildData(payload, (uint)index);
    }

    [Fact]
    public void WilsonUpper_ResidualLoss_AndRepairsFor_TargetTheTail()
    {
        // A clean sample still has a positive upper bound; a large clean sample approaches zero.
        Assert.Equal(0, FecResidualMath.WilsonUpper(0, 0));
        Assert.True(FecResidualMath.WilsonUpper(0, 1) > 0);
        Assert.True(FecResidualMath.WilsonUpper(0.05, 1000) > 0.05);
        Assert.InRange(FecResidualMath.WilsonUpper(0.05, 100000), 0.05, 0.054);
        Assert.True(FecResidualMath.WilsonUpper(0, 100000) < 0.0001);
        double r4 = FecResidualMath.ResidualLoss(0.05, 16, 4);
        double r5 = FecResidualMath.ResidualLoss(0.05, 16, 5);
        Assert.True(r4 > r5 && r5 > 0);
        int repairs = FecResidualMath.RepairsFor(0.05, 16, 1e-3, 1, 16);
        Assert.InRange(repairs, 2, 15);
        Assert.True(FecResidualMath.ResidualLoss(0.05, 16, repairs) <= 1e-3);
        Assert.True(FecResidualMath.ResidualLoss(0.05, 16, repairs - 1) > 1e-3);
        Assert.Equal(1, FecResidualMath.RepairsFor(0, 16, 1e-3, 1, 16));
        Assert.Equal(16, FecResidualMath.RepairsFor(0.2, 16, 1e-12, 1, 16));
        // Sizing for the peer's real generation size: a wider generation needs more repairs.
        Assert.True(FecResidualMath.RepairsFor(0.05, 128, 1e-3, 1, 128) > repairs);
    }

    [Fact]
    public void FieldFec_Declaration_RoundTrips_InFieldsTrailer_AndLegacyBytesUnchanged()
    {
        Assert.Equal(new byte[] { 0x10, 0x07, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x05 },
            FecFieldConfig.Build(1, harq: true, keep: true));
        var declaration = new FecDeclaration(9, 12_300, FecDeclarationFlags.Harq | FecDeclarationFlags.Wide, 1);
        byte[] entry = FecFieldConfig.Build(declaration);
        Assert.Equal(FecFieldConfig.EncodedSize, entry.Length);
        Assert.True(FecFieldConfig.TryDecodeEntry(entry, out FecDeclaration direct));
        Assert.Equal(declaration.Redundancy, direct.Redundancy);
        Assert.Equal(FecResidualMath.LossQ16ToPpm(declaration.LossQ16), direct.LossPpm);
        Assert.Equal(declaration.Flags, direct.Flags);
        Assert.True(direct.Harq && direct.Wide && !direct.Rest && !direct.Keep);

        byte[] frame = TunnelFrameCodec.BuildNone(0, entry);
        Assert.Equal(FrameParseError.None, TunnelFrameCodec.TrySplitPlaintext(frame, out PlaintextSplit? split));
        Assert.NotNull(split);
        FieldDecodeResult fields = FieldCodec.DecodeFields(split!.FieldsBytes);
        Assert.True(fields.Complete);
        TunnelField field = Assert.Single(fields.Fields);
        Assert.Equal(FecFieldConfig.Tag, field.Tag);
        Assert.True(FecFieldConfig.TryDecode(field.Value, out FecDeclaration decoded));
        Assert.Equal(direct, decoded);

        byte[] badVersion = FecFieldConfig.Build(1, FecDeclarationFlags.None, 0, version: 2);
        Assert.False(FecFieldConfig.TryDecodeEntry(badVersion, out _));
        Assert.False(FecFieldConfig.TryDecode(new byte[6], out _));
        Assert.False(FecFieldConfig.TryDecode(new byte[9], out _));
    }

    [Fact]
    public void LossEstimator_ScoresKnown_ChargesUnknownRepairLoss_AndTracksSourceK()
    {
        var estimator = new FecLossEstimator();
        Assert.Equal(FecLossSample.None, estimator.Sample());
        estimator.ObserveRepair(16);
        estimator.ObserveRepair(16);
        Assert.Equal(16, estimator.SourceK, 6);
        estimator.FinalizeKnown(14, 16); // 2 of 16 lost
        FecLossSample s = estimator.Sample();
        Assert.Equal(2.0 / 16.0, s.Loss, 6);
        Assert.Equal(16, s.Symbols);
        estimator.FinalizeUnknown(12); // the repair also went missing: charged the generation size
        s = estimator.Sample();
        Assert.Equal(6.0 / 32.0, s.Loss, 6);
        Assert.Equal(32, s.Symbols);
        estimator.FinalizeUnknown(20); // more arrived than the recent size: charged what arrived
        s = estimator.Sample();
        Assert.Equal(6.0 / 52.0, s.Loss, 6);
        Assert.Equal(52, s.Symbols);
        estimator.Reset();
        Assert.Equal(FecLossSample.None, estimator.Sample());
    }

    [Fact]
    public void Calm_EarnsWideThenRest_AndAnyMissingPacketEndsRestAtOnce()
    {
        var calm = new FecCalmController(1e-3);
        TimeSpan wait = FecCalmController.Wait(TimeSpan.FromMilliseconds(20));
        Assert.Equal(TimeSpan.FromMilliseconds(50), wait);
        ulong baseCount = calm.BaseCount;
        Assert.Equal(3001UL, baseCount);
        Assert.Equal(FecCalmLevel.None, calm.Look(TimeSpan.Zero, 0, 0, 0, wait));
        // The two thresholds start equal: a clean run earns Rest (which also allows Wide).
        Assert.Equal(FecCalmLevel.Rest, calm.Look(TimeSpan.FromSeconds(1), baseCount, baseCount, 0, wait));

        // One sent packet never arrives: rest is over on that look (not a latch).
        Assert.Equal(FecCalmLevel.None, calm.Look(TimeSpan.FromSeconds(1.01), baseCount, baseCount + 1, 0, wait));
        Assert.Equal(FecCalmLevel.None, calm.Level);
        Assert.True(calm.RestThreshold > baseCount); // a wrong guess doubled what resting needs
        Assert.Equal(baseCount, calm.WideThreshold); // but wide was not yet proven wrong
        // The missing packet is rebuilt inside the grace window: it cost nothing more.
        Assert.Equal(FecCalmLevel.None, calm.Look(TimeSpan.FromSeconds(1.04), baseCount, baseCount + 1, 1, wait));
        Assert.False(calm.Judging);
        Assert.Equal(0UL, calm.Clean);
        // One base run of clean packets is now enough to earn Wide alone...
        ulong gotAfter = baseCount + baseCount;
        ulong ofAfter = baseCount + 1 + baseCount;
        Assert.Equal(FecCalmLevel.Wide, calm.Look(TimeSpan.FromSeconds(2), gotAfter, ofAfter, 1, wait));
        // ...and a second earns Rest again (the doubled threshold).
        Assert.Equal(FecCalmLevel.Rest, calm.Look(TimeSpan.FromSeconds(3), gotAfter + baseCount, ofAfter + baseCount, 1, wait));
        calm.Reset();
        Assert.Equal(FecCalmLevel.None, calm.Level);
        Assert.Equal(0UL, calm.Clean);
    }

    [Fact]
    public void Sender_RestSendsPlain_ThenBusyWideGeneration_UsesPeerRedundancy()
    {
        var options = new FecAdaptiveOptions { MaxGeneration = 4, MaxRedundancy = 4 };
        OuterFecSender sender = AdaptiveFecController.CreateSender(
            options, OuterFecSender.MaxInnerFrameBytesForMtu(1200 - FecFieldConfig.WireOverhead));
        Assert.Equal(4, sender.GenerationLimit);
        Assert.True(sender.ApplyPeerDeclaration(new FecDeclaration(2, 0, FecDeclarationFlags.Rest, 1), 4));
        Assert.True(sender.Resting);
        Assert.True(sender.Wide);
        Assert.Equal(2, sender.RepairsPerGeneration);

        // Resting and thin: plain inner frames, no outer header, no repairs.
        for (int i = 0; i < 4; i++)
        {
            byte[] inner = Inner(i);
            IReadOnlyList<byte[]> wrapped = sender.Wrap(inner, TimeSpan.Zero);
            Assert.Equal(inner, Assert.Single(wrapped));
        }
        sender.Flush(TimeSpan.Zero);
        Assert.Equal(0, sender.GenerationsSealed);

        // Busy: more than BusyAt per flush interval raises the EWMA; FEC resumes even in rest.
        TimeSpan t = TimeSpan.FromMilliseconds(30);
        for (int round = 0; round < 8; round++)
        {
            for (int i = 0; i < 20; i++)
                sender.Wrap(Inner(round * 20 + i), t);
            sender.Flush(t);
            t += TimeSpan.FromMilliseconds(20);
        }
        Assert.True(sender.PerFlush >= 16);
        // Still busy (no idle flush to decay PerFlush): a wide generation fills at 128 with 2 repairs.
        int sealedBefore = sender.GenerationsSealed;
        long repairsBefore = sender.RepairsSent;
        IReadOnlyList<byte[]> last = Array.Empty<byte[]>();
        for (int i = 0; i < 128; i++)
            last = sender.Wrap(Inner(i), t);
        Assert.Equal(sealedBefore + 1, sender.GenerationsSealed);
        Assert.Equal((byte)TunnelFrameType.FecData, ParseFrame(last[0]).Type);
        Assert.Equal(2, last.Count(f => ParseFrame(f).Type == (byte)TunnelFrameType.FecRepair));
        Assert.Equal(2, sender.RepairsSent - repairsBefore);
    }

    [Fact]
    public void Sender_HarqSpareAddsRepairWhenPeerReportsEgressLoss_AndKeepNeverLowers()
    {
        var options = new FecAdaptiveOptions { MaxGeneration = 4, MaxRedundancy = 4, Harq = true };
        OuterFecSender sender = AdaptiveFecController.CreateSender(options, 500, OuterFecHarqOptions.Default);
        sender.ApplyPeerDeclaration(new FecDeclaration(1, 0, FecDeclarationFlags.Harq, 1), 4);
        Assert.Equal(1, sender.RepairCount);
        sender.ApplyPeerDeclaration(new FecDeclaration(3, 0, FecDeclarationFlags.Harq | FecDeclarationFlags.Keep, 1), 4);
        Assert.Equal(3, sender.RepairCount); // Keep raises toward the least the peer will have...
        sender.ApplyPeerDeclaration(new FecDeclaration(1, 0, FecDeclarationFlags.Harq | FecDeclarationFlags.Keep, 1), 4);
        Assert.Equal(3, sender.RepairCount); // ...and never lowers it
        sender.ApplyPeerDeclaration(new FecDeclaration(2, 0, FecDeclarationFlags.Harq, 1), 4);
        Assert.Equal(2, sender.RepairCount);

        for (int i = 0; i < 4; i++) sender.Wrap(Inner(i), TimeSpan.Zero);
        Assert.Equal(1, sender.GenerationsSealed);
        Assert.True(sender.HarqEnabled);
        uint gen = sender.Generation - 1;
        Assert.Single(sender.AnswerNack(new[] { new NackEntry(gen, 3, 0) }, TimeSpan.FromMilliseconds(10)));
        Assert.Empty(sender.AnswerNack(new[] { new NackEntry(gen, 3, 0) }, TimeSpan.FromMilliseconds(11))); // duplicate copy
        // The peer reports >=3% loss on our egress direction; a retry also adds one.
        sender.ApplyPeerDeclaration(new FecDeclaration(2, 30_000, FecDeclarationFlags.Harq, 1), 4);
        Assert.Equal(3, sender.AnswerNack(new[] { new NackEntry(gen, 3, 1) }, TimeSpan.FromMilliseconds(12)).Count);
        Assert.Equal(4, sender.RepairsAnswered);
    }

    [Fact]
    public void Controller_AsksKeep_ThenWilsonSized_ThenWideAndRest_AndStirEndsRest()
    {
        var options = new FecAdaptiveOptions { MaxGeneration = 16, MaxRedundancy = 16, Harq = true };
        OuterFecSender sender = AdaptiveFecController.CreateSender(options, 1000, OuterFecHarqOptions.Default);
        var controller = new AdaptiveFecController(sender, options);
        TimeSpan t0 = TimeSpan.Zero;
        FecDeclaration first = controller.Ask(t0, FecLossSample.None, 0, 0, 0, 0);
        Assert.True(first.Keep);
        Assert.Equal(1, first.Redundancy);
        Assert.True(first.Harq);
        Assert.False(first.Wide);
        Assert.Equal(FecDeclarationFlags.Harq | FecDeclarationFlags.Keep, first.Flags);
        Assert.True(controller.HasAdapted);
        Assert.Equal(1, sender.RepairCount);
        Assert.False(sender.Resting);

        var lossySample = new FecLossSample(0.05, 1000);
        int expected = controller.RepairsForSample(lossySample, 16);
        FecDeclaration lossy = controller.Ask(t0 + TimeSpan.FromSeconds(2), lossySample, 950, 1000, 0, 16);
        Assert.False(lossy.Keep);
        Assert.False(lossy.Rest);
        Assert.False(lossy.Wide);
        Assert.Equal(expected, lossy.Redundancy);
        Assert.True(lossy.Redundancy > 1);
        Assert.Equal(50_000, lossy.LossPpm);
        Assert.Equal(FecDeclarationFlags.Harq, lossy.Flags);
        // Asking the peer changes what we request, not what we send.
        Assert.Equal(1, sender.RepairCount);

        // A clean run of 3/target packets earns calm: Rest (which also allows Wide).
        FecDeclaration rest = controller.Ask(t0 + TimeSpan.FromSeconds(4), lossySample, 4001, 4001, 0, 16);
        Assert.True(rest.Rest);
        Assert.True(rest.Wide);
        Assert.False(rest.Keep);
        Assert.Equal(1, rest.Redundancy);
        Assert.Equal(0, rest.LossPpm);
        Assert.Equal(FecDeclarationFlags.Harq | FecDeclarationFlags.Rest, rest.Flags);

        // One packet missing ends rest at once; the next ask is sized again.
        TimeSpan stir = t0 + TimeSpan.FromSeconds(4.02);
        Assert.True(controller.IsStirred(stir, 4001, 4002, 0));
        Assert.False(controller.IsStirred(stir, 4001, 4002, 0));
        FecDeclaration afterLoss = controller.Ask(stir, lossySample, 4001, 4002, 0, 16);
        Assert.False(afterLoss.Rest);
        Assert.False(afterLoss.Keep);
        Assert.False(afterLoss.Wide);
        Assert.Equal(expected, afterLoss.Redundancy);
        Assert.Equal(FecDeclarationFlags.Harq, afterLoss.Flags);

        // The missing packet was rebuilt inside the grace window: the rest guess
        // still costs its doubled threshold, but Wide is not proven wrong.
        TimeSpan repaired = t0 + TimeSpan.FromSeconds(4.04);
        FecDeclaration whileJudging = controller.Ask(repaired, lossySample, 4001, 4002, 1, 16);
        Assert.False(whileJudging.Wide);
        Assert.False(whileJudging.Rest);
        FecDeclaration wide = controller.Ask(t0 + TimeSpan.FromSeconds(7.04), lossySample, 7002, 7003, 1, 16);
        Assert.True(wide.Wide);
        Assert.False(wide.Rest);
        Assert.False(wide.Keep);
        FecDeclaration restAgain = controller.Ask(t0 + TimeSpan.FromSeconds(10.04), lossySample, 10003, 10004, 1, 16);
        Assert.True(restAgain.Rest);
        Assert.Equal(1, restAgain.Redundancy);

        Assert.False(controller.Tick(t0 + TimeSpan.FromSeconds(10.5), lossySample, 10003, 10004, 1, 16));
        Assert.True(controller.Tick(t0 + TimeSpan.FromSeconds(12.04), lossySample, 10003, 10004, 1, 16));

        // A peer declaration drives egress: Rest makes a thin sender plain, high loss sets the spare flag.
        var peer = new FecDeclaration(2, 30_000, FecDeclarationFlags.Harq | FecDeclarationFlags.Rest, 1);
        Assert.True(controller.ApplyPeerDeclaration(peer));
        Assert.Equal(peer, controller.PeerDeclaration);
        Assert.True(sender.Resting);
        Assert.True(sender.Wide);
        Assert.Equal(2, sender.RepairsPerGeneration);
        Assert.Equal(30_000, sender.EgressLossPpm);
    }

    [Fact]
    public void Harq_RespectsPeerCapability_ScalesRetryByRtt_AndCountsUnseenGaps()
    {
        var policy = new NackPolicy
        {
            Settle = TimeSpan.FromMilliseconds(50),
            CopyGap = TimeSpan.FromMilliseconds(20),
            RetryWait = TimeSpan.Zero,
            MinRetryWait = TimeSpan.FromMilliseconds(60),
            CopiesPerTry = 2,
            MaxTries = 3,
        };
        var requester = new OuterFecHarqRequester(policy, maxGenerations: 8);
        Assert.True(requester.PeerHarqAllowed);
        requester.SetPeerHarq(false);
        TunnelFrame gen0 = ParseFrame(TunnelFrameCodec.BuildFecData(0, 0, new byte[] { 1 }));
        TunnelFrame gen3 = ParseFrame(TunnelFrameCodec.BuildFecData(3, 0, new byte[] { 2 }));
        Assert.True(requester.Observe(gen0, TimeSpan.Zero));
        Assert.True(requester.Observe(gen3, TimeSpan.Zero));
        // Two unseen ids between them count as shortfalls even before k is known.
        Assert.Equal(4, requester.ShortfallGenerations);
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(100)));

        requester.SetPeerHarq(true);
        requester.UpdateRtt(TimeSpan.FromMilliseconds(50)); // retry waits 2 x RTT = 100 ms
        IReadOnlyList<NackEntry> first = requester.CollectDue(TimeSpan.FromMilliseconds(100));
        Assert.Equal(3, first.Count);
        Assert.Contains(new NackEntry(0, 1, 0), first);
        Assert.Contains(new NackEntry(1, 0, 0), first); // unseen gap, asked with Have 0
        Assert.Contains(new NackEntry(3, 1, 0), first);
        Assert.DoesNotContain(first, e => e.Gen == 2); // among the newest two and unseen: held back

        IReadOnlyList<NackEntry> copies = requester.CollectDue(TimeSpan.FromMilliseconds(120));
        Assert.Equal(3, copies.Count);
        Assert.All(copies, e => Assert.Equal(0, e.Try));
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(219))); // 2 x RTT not yet elapsed
        IReadOnlyList<NackEntry> retry = requester.CollectDue(TimeSpan.FromMilliseconds(220));
        Assert.Equal(3, retry.Count);
        Assert.All(retry, e => Assert.Equal(1, e.Try));

        IReadOnlyList<NackEntry> secondCopies = requester.CollectDue(TimeSpan.FromMilliseconds(240));
        Assert.Equal(3, secondCopies.Count);
        Assert.All(secondCopies, e => Assert.Equal(1, e.Try));
        // Without an RTT the 60 ms floor governs instead of 2 x RTT.
        requester.UpdateRtt(TimeSpan.Zero);
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(299)));
        IReadOnlyList<NackEntry> third = requester.CollectDue(TimeSpan.FromMilliseconds(300));
        Assert.Equal(3, third.Count);
        Assert.All(third, e => Assert.Equal(2, e.Try));
        IReadOnlyList<NackEntry> thirdCopies = requester.CollectDue(TimeSpan.FromMilliseconds(320));
        Assert.Equal(3, thirdCopies.Count);
        Assert.All(thirdCopies, e => Assert.Equal(2, e.Try));
        // Three tries were made (Try 0, 1, 2): MaxTries stops further retries.
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(380)));
        Assert.Empty(requester.CollectDue(TimeSpan.FromMilliseconds(700)));
    }
    [Fact]
    public void Controller_SizesFirstAskFromEnoughSymbols_NotFromASampleTooThinToSize()
    {
        var options = new FecAdaptiveOptions { MaxGeneration = 16, MaxRedundancy = 16, Harq = true };
        Assert.Equal(384, options.FirstSampleSymbols);
        OuterFecSender sender = AdaptiveFecController.CreateSender(options, 1000, OuterFecHarqOptions.Default);
        var controller = new AdaptiveFecController(sender, options);
        TimeSpan t0 = TimeSpan.Zero;
        FecDeclaration initial = controller.Ask(t0, FecLossSample.None, 0, 0, 0, 0);
        Assert.True(initial.Keep);
        Assert.Equal(1, initial.Redundancy);

        // A thin sample would ask for nearly the cap, so it still keeps the least
        // redundancy and does not spend a full interval before looking again.
        var thin = new FecLossSample(0.1, 16);
        Assert.False(controller.Tick(t0 + TimeSpan.FromMilliseconds(100), thin, 0, 16, 0, 16));
        Assert.True(controller.CurrentDeclaration!.Value.Keep);
        Assert.Equal(1, sender.RepairCount);

        // The first sample that is wide enough sizes the ask at once, inside the interval.
        var sized = new FecLossSample(0.1, options.FirstSampleSymbols);
        int expected = controller.RepairsForSample(sized, 16);
        Assert.InRange(expected, 2, 10);
        Assert.True(controller.Tick(t0 + TimeSpan.FromMilliseconds(200), sized, 0, 400, 0, 16));
        FecDeclaration asked = controller.CurrentDeclaration!.Value;
        Assert.False(asked.Keep);
        Assert.Equal(expected, asked.Redundancy);
        Assert.Equal(100_000, asked.LossPpm);
        Assert.Equal(t0 + TimeSpan.FromMilliseconds(200) + options.EffectiveAdaptInterval, controller.NextAdaptAt);

        // With the sample sizing the ask, the next look waits for the interval again.
        Assert.False(controller.Tick(t0 + TimeSpan.FromMilliseconds(300), sized, 0, 500, 0, 16));
        Assert.False(controller.Tick(t0 + TimeSpan.FromMilliseconds(2099), sized, 0, 600, 0, 16));
        Assert.True(controller.Tick(t0 + TimeSpan.FromMilliseconds(2200), sized, 0, 700, 0, 16));
    }

    [Fact]
    public void Controller_ThinSampleNeverSizesEvenAfterAnEarlierSizedAsk()
    {
        var options = new FecAdaptiveOptions { MaxGeneration = 8, MaxRedundancy = 8, Harq = true };
        OuterFecSender sender = AdaptiveFecController.CreateSender(options, 1000, OuterFecHarqOptions.Default);
        var controller = new AdaptiveFecController(sender, options);
        TimeSpan t0 = TimeSpan.Zero;
        Assert.True(controller.Ask(t0, new FecLossSample(0.1, 1000), 0, 1000, 0, 8).Redundancy > 1);
        // The counters decayed back to a handful of symbols: do not size from that noise.
        FecDeclaration thin = controller.Ask(t0 + TimeSpan.FromSeconds(2), new FecLossSample(0.125, 16), 0, 1016, 0, 8);
        Assert.True(thin.Keep);
        Assert.Equal(1, thin.Redundancy);
    }
}

