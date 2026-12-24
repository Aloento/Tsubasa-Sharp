using System.Globalization;

namespace TsubasaSharp.Look;

/// <summary>First location where two first-flight shapes differ.</summary>
public sealed record LookShapeMismatch(string Field, int DatagramIndex, int PacketIndex);

/// <summary>Shape comparison report from ADR section 4/5.</summary>
public sealed record LookShapeComparison(
    bool DatagramCountMatch,
    bool ByteLengthsMatch,
    bool PacketClassesMatch,
    long QuadraticSizeDeviation,
    LookShapeMismatch? FirstMismatch,
    int ExpectedDatagrams,
    int ActualDatagrams,
    int SiteBytes,
    int OurBytes,
    int? ClientBytes,
    long? ThreeTimesBudget,
    bool? WithinThreeTimes);

/// <summary>
/// Compares an expected (site) flight with an actual (our server) flight. Q is a
/// diagnostic in byte^2 and is never an amplification budget.
/// </summary>
public static class LookShapeComparer
{
    public static LookShapeComparison Compare(LookFirstFlightShape expected, LookFirstFlightShape actual, int? clientBytes = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        if (clientBytes is < 0)
            throw new ArgumentOutOfRangeException(nameof(clientBytes), clientBytes, "Client bytes must not be negative.");

        int expectedCount = expected.Datagrams.Count;
        int actualCount = actual.Datagrams.Count;
        int common = Math.Min(expectedCount, actualCount);

        bool sizesMatch = expectedCount == actualCount;
        bool classesMatch = expectedCount == actualCount;
        LookShapeMismatch? first = null;

        long q = (long)(actualCount - expectedCount) * (actualCount - expectedCount);
        long siteBytes = 0, ourBytes = 0;

        for (int i = 0; i < expectedCount; i++)
            siteBytes += expected.Datagrams[i].Size;
        for (int i = 0; i < actualCount; i++)
            ourBytes += actual.Datagrams[i].Size;

        for (int i = 0; i < common; i++)
        {
            LookDatagramShape e = expected.Datagrams[i];
            LookDatagramShape a = actual.Datagrams[i];
            long diff = (long)a.Size - e.Size;
            q += diff * diff;
            if (a.Size != e.Size)
            {
                sizesMatch = false;
                first ??= new LookShapeMismatch("bytes", i, -1);
            }

            IReadOnlyList<LookPacketShape> ep = e.Packets;
            IReadOnlyList<LookPacketShape> ap = a.Packets;
            bool packetCountMatch = ep.Count == ap.Count;
            if (!packetCountMatch)
            {
                classesMatch = false;
                first ??= new LookShapeMismatch("packetCount", i, Math.Min(ep.Count, ap.Count));
            }

            int packetCommon = Math.Min(ep.Count, ap.Count);
            for (int j = 0; j < packetCommon; j++)
            {
                if (ep[j].Class != ap[j].Class)
                {
                    classesMatch = false;
                    first ??= new LookShapeMismatch("packetClass", i, j);
                }
            }
        }

        if (expectedCount != actualCount)
        {
            sizesMatch = false;
            classesMatch = false;
            first ??= new LookShapeMismatch("datagramCount", common, -1);
        }

        long? budget = clientBytes is null ? null : (long)clientBytes.Value * 3;
        bool? within = budget is null ? null : ourBytes <= budget.Value;

        return new LookShapeComparison(
            expectedCount == actualCount,
            sizesMatch,
            classesMatch,
            q,
            first,
            expectedCount,
            actualCount,
            checked((int)siteBytes),
            checked((int)ourBytes),
            clientBytes,
            budget,
            within);
    }

    public static string Describe(LookShapeComparison comparison) =>
        string.Create(CultureInfo.InvariantCulture,
            $"datagrams expected={comparison.ExpectedDatagrams} actual={comparison.ActualDatagrams}; bytes {comparison.SiteBytes} -> {comparison.OurBytes}; Q={comparison.QuadraticSizeDeviation}; firstMismatch={(comparison.FirstMismatch is null ? "none" : $"{comparison.FirstMismatch.Field}@{comparison.FirstMismatch.DatagramIndex}:{comparison.FirstMismatch.PacketIndex}")}; within3x={comparison.WithinThreeTimes?.ToString() ?? "n/a"}");
}
