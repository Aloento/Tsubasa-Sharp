namespace TsubasaSharp.Rules;

/// <summary>An immutable compiled rule. <see cref="Index"/> is the zero-based RULE order in the source.</summary>
public sealed class CompiledRule
{
    internal CompiledRule(int index, ParsedRule parsed, IpCidr? cidr, int? port)
    {
        Index = index;
        Type = parsed.Type;
        Value = parsed.NormalizedValue;
        Action = parsed.Action;
        NoResolve = parsed.NoResolve;
        RawRule = parsed.RawText;
        Line = parsed.Line;
        Column = parsed.Column;
        Cidr = cidr;
        Port = port;
    }

    public int Index { get; }
    public RuleType Type { get; }

    /// <summary>Normalized value: lower-case domain/keyword/process/country/site, canonical CIDR, or decimal port. Empty for MATCH.</summary>
    public string Value { get; }

    public RuleAction Action { get; }
    public bool NoResolve { get; }
    public string RawRule { get; }
    public int Line { get; }
    public int Column { get; }

    /// <summary>Parsed CIDR for IP-CIDR / IP-CIDR6, else null.</summary>
    public IpCidr? Cidr { get; }

    /// <summary>Port for DST-PORT, else null.</summary>
    public int? Port { get; }
}

/// <summary>Result of an atomic compile. On failure Engine is null and Diagnostics explains every problem.</summary>
public sealed class RuleCompileResult
{
    private RuleCompileResult(RuleEngine? engine, IReadOnlyList<RuleDiagnostic> diagnostics)
    {
        Engine = engine;
        Diagnostics = diagnostics;
    }

    public RuleEngine? Engine { get; }

    public IReadOnlyList<RuleDiagnostic> Diagnostics { get; }

    public bool Success => Engine is not null;

    internal static RuleCompileResult Succeeded(RuleEngine engine) =>
        new(engine, Array.Empty<RuleDiagnostic>());

    internal static RuleCompileResult Failed(IReadOnlyList<RuleDiagnostic> diagnostics) =>
        new(null, diagnostics);
}
