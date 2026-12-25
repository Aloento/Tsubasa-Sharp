namespace TsubasaSharp.Rules;

/// <summary>
/// Thread-safe holder for a compiled engine. Reload performs an all-or-nothing compile and swaps the
/// reference only on success; on failure the previous engine stays active untouched.
/// </summary>
public sealed class ReloadableRuleEngine
{
    private RuleEngine _current;

    public ReloadableRuleEngine(RuleEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _current = engine;
    }

    /// <summary>The active immutable engine. Readers always get a complete engine instance.</summary>
    public RuleEngine Current => Volatile.Read(ref _current);

    /// <summary>
    /// Compiles a replacement. Returns the compile result (with diagnostics on failure); Current changes
    /// atomically only when <see cref="RuleCompileResult.Success"/> is true.
    /// </summary>
    public RuleCompileResult Reload(string? source, RuleEngineOptions? options = null)
    {
        RuleCompileResult result = RuleEngine.Compile(source, options);
        if (result.Success)
        {
            Volatile.Write(ref _current, result.Engine!);
        }

        return result;
    }
}
