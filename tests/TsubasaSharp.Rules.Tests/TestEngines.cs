using Xunit.Sdk;

namespace TsubasaSharp.Rules.Tests;

internal static class TestEngines
{
    public static RuleEngine Compile(string source, RuleEngineOptions? options = null)
    {
        RuleCompileResult result = RuleEngine.Compile(source, options);
        if (!result.Success)
        {
            throw new XunitException("Unexpected compile failure: " + string.Join(" | ", result.Diagnostics.Select(d => d.ToString())));
        }

        Assert.Empty(result.Diagnostics);
        Assert.NotNull(result.Engine);
        return result.Engine!;
    }

    public static IReadOnlyList<RuleDiagnostic> Fail(string? source, string? expectedCode = null, RuleEngineOptions? options = null)
    {
        RuleCompileResult result = RuleEngine.Compile(source, options);
        Assert.False(result.Success);
        Assert.Null(result.Engine);
        Assert.NotEmpty(result.Diagnostics);
        if (expectedCode is not null)
        {
            Assert.Contains(result.Diagnostics, d => d.Code == expectedCode);
        }

        return result.Diagnostics;
    }

    public static int ColumnOf(string source, int lineNumber, string token, int occurrence = 0)
    {
        string[] lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string line = lines[lineNumber - 1];
        int index = -1;
        for (int i = 0; i <= occurrence; i++)
        {
            index = line.IndexOf(token, index + 1, StringComparison.Ordinal);
            if (index < 0)
            {
                throw new InvalidOperationException("Token '" + token + "' not found on line " + lineNumber);
            }
        }

        return index + 1;
    }

    public static RuleRuntimeState Healthy(params string[] nodes)
    {
        RuleRuntimeState state = RuleRuntimeState.Empty;
        foreach (string node in nodes)
        {
            state = state.WithNode(node, new NodeState(true, TimeSpan.FromMilliseconds(10)));
        }

        return state;
    }
}
