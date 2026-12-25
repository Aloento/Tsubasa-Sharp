using System.Text.Json;
using TsubasaSharp.Carrier;
using Xunit;

namespace TsubasaSharp.Carrier.Tests;

public sealed class OracleVectorTests
{
    private const string VectorFile = "Vectors/autowire-upstream-vectors.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<OracleEnvelope> Vectors = new(Load);

    private static OracleEnvelope Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, VectorFile);
        string json = File.ReadAllText(path);
        OracleEnvelope result = JsonSerializer.Deserialize<OracleEnvelope>(json, JsonOptions)
            ?? throw new InvalidOperationException("Oracle vector file deserialized to null.");
        return result;
    }

    [Fact]
    public void Envelope_PinsUpstreamCommitConstantsAndGeneratorTotals()
    {
        OracleEnvelope v = Vectors.Value;
        Assert.Equal(1, v.Schema);
        Assert.Equal("github.com/AFK-in-RL/tsubasa", v.UpstreamModule);
        Assert.Equal("808c8d6b231d4e1fc29f75843717d72ce63227ff", v.UpstreamCommit);
        Assert.Equal("benchmarks/oracle-upstream/autowire/autowire_oracle_test.go", v.Generator);
        Assert.Equal(AutoWire.TickNanoseconds, v.Constants.TickNanoseconds);
        Assert.Equal(AutoWire.TrialTicks, v.Constants.TrialTicks);
        Assert.Equal(AutoWire.ConfirmTicks, v.Constants.ConfirmTicks);
        Assert.Equal(AutoWire.HistoryTicks, v.Constants.HistoryTicks);
        Assert.Equal(AutoWire.ProbeTicks, v.Constants.ProbeTicks);
        Assert.Equal(AutoWire.FirstWaitTicks, v.Constants.FirstWaitTicks);
        Assert.Equal(AutoWire.MaxWaitTicks, v.Constants.MaxWaitTicks);
        Assert.Equal(23, v.Scenarios.Length);
        Assert.Equal(973, v.Scenarios.Sum(scenario => scenario.Operations.Length));
        Assert.Equal(6, v.Math.Span.Length);
        Assert.Equal(14, v.Math.Better.Length);
        Assert.Equal(12, v.Math.Worse.Length);
        Assert.Equal(9, v.Math.Carrying.Length);
        Assert.All(v.Scenarios, scenario => Assert.False(string.IsNullOrWhiteSpace(scenario.Name)));
    }

    [Fact]
    public void Oracle_EveryScenarioOperationMatchesActionAndFullState()
    {
        foreach (ScenarioVector scenario in Vectors.Value.Scenarios)
        {
            AutoWire machine = new();
            for (int index = 0; index < scenario.Operations.Length; index++)
            {
                OperationVector operation = scenario.Operations[index];
                string context = $"{scenario.Name}[{index}] ({operation.Kind})";
                AutoWireAction? actualAction;
                if (operation.Kind == "step")
                {
                    InputVector input = operation.Input
                        ?? throw new InvalidOperationException($"{context}: missing step input");
                    actualAction = machine.Step(new AutoWireInput(
                        input.Bytes, input.Took, input.Rtt, input.Lossy, input.Silent, input.ProbeUp));
                }
                else if (operation.Kind == "switchFailed")
                {
                    Assert.Null(operation.Input);
                    machine.SwitchFailed();
                    actualAction = null;
                }
                else
                {
                    throw new InvalidOperationException($"{context}: unknown operation kind");
                }

                AssertActionMatches(operation.Expected.Action, actualAction, context);
                AssertStateMatches(operation.Expected.State, machine.CaptureSnapshot(), context);
            }
        }
    }

    [Fact]
    public void Oracle_SpanVectorsMatch()
    {
        foreach (SpanVector vector in Vectors.Value.Math.Span)
        {
            string context = $"span[{vector.Name}]";
            (AutoTick lo, AutoTick hi) = AutoWireMath.Span(ConvertTicks(vector.Ticks));
            EqualValue(context, "lo.bytes", vector.Lo.Bytes, lo.Bytes);
            EqualValue(context, "lo.rtt", vector.Lo.Rtt, lo.RttNanoseconds);
            EqualValue(context, "hi.bytes", vector.Hi.Bytes, hi.Bytes);
            EqualValue(context, "hi.rtt", vector.Hi.Rtt, hi.RttNanoseconds);
        }
    }

    [Fact]
    public void Oracle_BetterVectorsMatch()
    {
        foreach (ComparisonVector vector in Vectors.Value.Math.Better)
        {
            bool actual = AutoWireMath.IsBetter(
                ConvertTick(vector.Candidate), ConvertTick(vector.Lo), ConvertTick(vector.Hi));
            EqualValue($"better[{vector.Name}]", "result", vector.Expected, actual);
        }
    }

    [Fact]
    public void Oracle_WorseVectorsMatch()
    {
        foreach (ComparisonVector vector in Vectors.Value.Math.Worse)
        {
            bool actual = AutoWireMath.IsWorse(
                ConvertTick(vector.Candidate), ConvertTick(vector.Lo), ConvertTick(vector.Hi));
            EqualValue($"worse[{vector.Name}]", "result", vector.Expected, actual);
        }
    }

    [Fact]
    public void Oracle_CarryingVectorsMatch()
    {
        foreach (CarryingVector vector in Vectors.Value.Math.Carrying)
        {
            bool actual = AutoWireMath.IsCarrying(ConvertTicks(vector.Ticks));
            EqualValue($"carrying[{vector.Name}]", "result", vector.Expected, actual);
        }
    }

    private static void AssertActionMatches(string? expected, AutoWireAction? actual, string context)
    {
        if (expected is null)
        {
            Assert.True(actual is null, $"{context}: expected null action, actual {actual}");
            return;
        }

        AutoWireAction expectedAction = expected switch
        {
            "none" => AutoWireAction.None,
            "startProbe" => AutoWireAction.StartProbe,
            "stopProbe" => AutoWireAction.StopProbe,
            "toFakeTcp" => AutoWireAction.ToFakeTcp,
            "toUdp" => AutoWireAction.ToUdp,
            _ => throw new InvalidOperationException($"{context}: unknown vector action {expected}"),
        };
        EqualValue(context, "action", expectedAction, actual);
    }

    private static void AssertStateMatches(StateVector expected, AutoWireSnapshot actual, string context)
    {
        EqualValue(context, "fake", expected.Fake, actual.Fake);
        EqualValue(context, "phase", expected.Phase, PhaseName(actual.Phase));
        EqualValue(context, "age", expected.Age, actual.Age);
        EqualValue(context, "dead", expected.Dead, actual.Dead);
        EqualValue(context, "wait", expected.Wait, actual.Wait);
        EqualValue(context, "rest", expected.Rest, actual.Rest);
        EqualValue(context, "last", expected.Last, actual.Last);
        EqualValue(context, "counted", expected.Counted, actual.Counted);
        EqualValue(context, "pastCount", expected.PastCount, actual.Past.Length);
        EqualValue(context, "triedCount", expected.TriedCount, actual.Tried.Length);

        if (expected.Past is not null)
        {
            EqualValue(context, "past.length", expected.Past.Length, actual.Past.Length);
            for (int i = 0; i < expected.Past.Length; i++)
                AssertTickMatches(expected.Past[i], actual.Past[i], context, "past", i);
        }

        if (expected.Tried is not null)
        {
            EqualValue(context, "tried.length", expected.Tried.Length, actual.Tried.Length);
            for (int i = 0; i < expected.Tried.Length; i++)
                AssertTickMatches(expected.Tried[i], actual.Tried[i], context, "tried", i);
        }
    }

    private static void AssertTickMatches(TickVector expected, AutoTick actual, string context, string list, int index)
    {
        EqualValue(context, $"{list}[{index}].bytes", expected.Bytes, actual.Bytes);
        EqualValue(context, $"{list}[{index}].rtt", expected.Rtt, actual.RttNanoseconds);
    }

    private static string PhaseName(AutoWirePhase phase) => phase switch
    {
        AutoWirePhase.Steady => "steady",
        AutoWirePhase.Probing => "probing",
        AutoWirePhase.Trial => "trial",
        AutoWirePhase.Confirm => "confirm",
        _ => throw new InvalidOperationException($"Unknown phase {phase}"),
    };

    private static void EqualValue<T>(string context, string field, T expected, T actual)
    {
        bool equal = EqualityComparer<T>.Default.Equals(expected, actual);
        Assert.True(equal, $"{context}: {field} expected <{expected}>, actual <{actual}>");
    }

    private static AutoTick ConvertTick(TickVector tick) => new(tick.Bytes, tick.Rtt);

    private static AutoTick[] ConvertTicks(TickVector[] ticks)
    {
        AutoTick[] result = new AutoTick[ticks.Length];
        for (int i = 0; i < ticks.Length; i++)
            result[i] = ConvertTick(ticks[i]);
        return result;
    }

    private sealed class OracleEnvelope
    {
        public int Schema { get; set; }
        public string Description { get; set; } = "";
        public string UpstreamModule { get; set; } = "";
        public string UpstreamCommit { get; set; } = "";
        public string Generator { get; set; } = "";
        public OracleConstants Constants { get; set; } = new();
        public ScenarioVector[] Scenarios { get; set; } = [];
        public MathVectors Math { get; set; } = new();
    }

    private sealed class OracleConstants
    {
        public long TickNanoseconds { get; set; }
        public int TrialTicks { get; set; }
        public int ConfirmTicks { get; set; }
        public int HistoryTicks { get; set; }
        public int ProbeTicks { get; set; }
        public int FirstWaitTicks { get; set; }
        public int MaxWaitTicks { get; set; }
    }

    private sealed class ScenarioVector
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public OperationVector[] Operations { get; set; } = [];
    }

    private sealed class OperationVector
    {
        public string Kind { get; set; } = "";
        public InputVector? Input { get; set; }
        public ExpectedVector Expected { get; set; } = new();
    }

    private sealed class InputVector
    {
        public ulong Bytes { get; set; }
        public long Took { get; set; }
        public long Rtt { get; set; }
        public bool Lossy { get; set; }
        public bool Silent { get; set; }
        public bool ProbeUp { get; set; }
    }

    private sealed class ExpectedVector
    {
        public string? Action { get; set; }
        public StateVector State { get; set; } = new();
    }

    private sealed class StateVector
    {
        public bool Fake { get; set; }
        public string Phase { get; set; } = "";
        public int Age { get; set; }
        public bool Dead { get; set; }
        public int Wait { get; set; }
        public int Rest { get; set; }
        public ulong Last { get; set; }
        public bool Counted { get; set; }
        public int PastCount { get; set; }
        public int TriedCount { get; set; }
        public TickVector[]? Past { get; set; }
        public TickVector[]? Tried { get; set; }
    }

    private sealed class TickVector
    {
        public ulong Bytes { get; set; }
        public long Rtt { get; set; }
    }

    private sealed class MathVectors
    {
        public SpanVector[] Span { get; set; } = [];
        public ComparisonVector[] Better { get; set; } = [];
        public ComparisonVector[] Worse { get; set; } = [];
        public CarryingVector[] Carrying { get; set; } = [];
    }

    private sealed class SpanVector
    {
        public string Name { get; set; } = "";
        public TickVector[] Ticks { get; set; } = [];
        public TickVector Lo { get; set; } = new();
        public TickVector Hi { get; set; } = new();
    }

    private sealed class ComparisonVector
    {
        public string Name { get; set; } = "";
        public TickVector Candidate { get; set; } = new();
        public TickVector Lo { get; set; } = new();
        public TickVector Hi { get; set; } = new();
        public bool Expected { get; set; }
    }

    private sealed class CarryingVector
    {
        public string Name { get; set; } = "";
        public TickVector[] Ticks { get; set; } = [];
        public bool Expected { get; set; }
    }
}