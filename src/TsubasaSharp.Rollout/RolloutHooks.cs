namespace TsubasaSharp.Rollout;

/// <summary>Test-only injection points. Production code never sets these delegates.</summary>
internal sealed class RolloutHooks
{
    public Action? BeforeDrain { get; set; }

    public Action? BeforeStateReplace { get; set; }

    public Action? AfterStateReplace { get; set; }
}

/// <summary>Thrown by a test hook to simulate a process crash: the orchestrator lets it escape without rollback so recovery can be exercised.</summary>
internal sealed class RolloutSimulatedCrashException : Exception
{
    public RolloutSimulatedCrashException()
        : base("Simulated process crash for tests.")
    {
    }
}
