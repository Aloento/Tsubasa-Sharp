using TsubasaSharp.Config;
using TsubasaSharp.Config.Tool;
using Xunit;

namespace TsubasaSharp.Config.Tests;

public sealed class ToolTests
{
    private static string SamplePath => Path.Combine(AppContext.BaseDirectory, "samples", "default.json");

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public void Help_ReturnsZeroOnStdoutOnly(string arg)
    {
        ToolResult result = Run([arg]);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Stderr);
        Assert.Contains("sample", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("validate <path|->", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("profile default", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Sample_WritesExactSampleJsonToStdoutOnly()
    {
        ToolResult result = Run(["sample"]);
        string expected = SetupConfigJson.Serialize(SetupConfigExamples.CreateDefaultQuicDefaults()) + "\n";

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.Stdout);
        Assert.Equal(File.ReadAllText(SamplePath).Replace("\r\n", "\n"), result.Stdout);
        Assert.Empty(result.Stderr);
    }

    [Fact]
    public void Validate_AcceptsSampleFileAndStdin()
    {
        ToolResult fileResult = Run(["validate", SamplePath]);
        Assert.Equal(0, fileResult.ExitCode);
        Assert.Empty(fileResult.Stderr);
        Assert.Equal("OK: tsubasa-sharp.setup schemaVersion=1 profile=default\n", fileResult.Stdout);

        string sample = File.ReadAllText(SamplePath);
        ToolResult stdinResult = Run(["validate", "-"], sample);
        Assert.Equal(0, stdinResult.ExitCode);
        Assert.Equal(fileResult.Stdout, stdinResult.Stdout);
        Assert.Empty(stdinResult.Stderr);
    }

    [Fact]
    public void Validate_ReportsEveryErrorOnStderrAndExitsTwo()
    {
        SetupConfig invalid = TestHelpers.ValidDefault();
        invalid = invalid with { Setup = invalid.Setup! with { MinimumPasswordBytes = 1 } };
        invalid = TestHelpers.WithObfuscation(invalid, invalid.Transport!.Obfuscation! with
        {
            LookSite = null,
            LookName = null,
        });

        ToolResult result = Run(["validate", "-"], SetupConfigJson.Serialize(invalid));
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("error[E_LOOK_SITE_REQUIRED] $.transport.obfuscation.lookSite:", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("error[E_LOOK_NAME_REQUIRED] $.transport.obfuscation.lookName:", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("error[E_PASSWORD_POLICY_WEAK] $.setup.minimumPasswordBytes:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReportsStrictJsonErrorsOnStderr()
    {
        ToolResult result = Run(["validate", "-"], "{\"schema\":\"wrong\"}");
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("error[E_SCHEMA_UNSUPPORTED] $.schema:", result.Stderr, StringComparison.Ordinal);

        result = Run(["validate", "-"], "{\"schema\": \"tsubasa-sharp.setup\", \"busy\": true}");
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("error[E_JSON_INVALID]", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void UsageAndIoErrors_ExitTwoWithDiagnostics()
    {
        foreach (string[] args in new[]
        {
            Array.Empty<string>(),
            new[] { "unknown" },
            new[] { "validate" },
            new[] { "validate", SamplePath, "extra" },
            new[] { "sample", "extra" },
        })
        {
            ToolResult usage = Run(args);
            Assert.Equal(2, usage.ExitCode);
            Assert.Empty(usage.Stdout);
            Assert.Contains("error[E_USAGE]", usage.Stderr, StringComparison.Ordinal);
        }

        string missing = Path.Combine(Path.GetTempPath(), "tsubasa-config-missing-" + Guid.NewGuid().ToString("N") + ".json");
        ToolResult io = Run(["validate", missing]);
        Assert.Equal(2, io.ExitCode);
        Assert.Empty(io.Stdout);
        Assert.Contains("error[E_IO]", io.Stderr, StringComparison.Ordinal);
        Assert.Contains(missing, io.Stderr, StringComparison.Ordinal);
    }

    private static ToolResult Run(string[] args, string stdin = "")
    {
        using var stdout = new StringWriter { NewLine = "\n" };
        using var stderr = new StringWriter { NewLine = "\n" };
        int exitCode = ConfigToolEntry.Run(args, stdout, stderr, new StringReader(stdin));
        return new ToolResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private sealed record ToolResult(int ExitCode, string Stdout, string Stderr);
}
