namespace TsubasaSharp.Client.Core.Tests;

public sealed class ProcessClientEngineHostTests
{
    [Fact]
    public async Task StartAsync_InjectsPasswordValueIntoChildEnvironmentOnly()
    {
        string envVariable = UniqueEnvironmentVariable();
        string? previousValue = Environment.GetEnvironmentVariable(envVariable);
        const string inheritedValue = "parent-inherited-fixture-value";
        const string childValue = "child-only-fixture-9a4c-value";
        try
        {
            Environment.SetEnvironmentVariable(envVariable, inheritedValue);
            ClientEngineStartInfo startInfo = MakeEchoStartInfo(envVariable, childValue);
            Assert.DoesNotContain(childValue, startInfo.ToString(), StringComparison.Ordinal);

            (string line, int exitCode) = await RunAsync(startInfo);

            Assert.Equal(childValue, line);
            Assert.Equal(0, exitCode);
            Assert.Equal(inheritedValue, Environment.GetEnvironmentVariable(envVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVariable, previousValue);
        }
    }

    [Fact]
    public async Task StartAsync_NullPasswordValue_InheritsParentEnvironment()
    {
        string envVariable = UniqueEnvironmentVariable();
        string? previousValue = Environment.GetEnvironmentVariable(envVariable);
        const string inheritedValue = "parent-inherited-fixture-3c7d-value";
        try
        {
            Environment.SetEnvironmentVariable(envVariable, inheritedValue);
            ClientEngineStartInfo startInfo = MakeEchoStartInfo(envVariable, passwordValue: null);
            Assert.Contains("<null>", startInfo.ToString(), StringComparison.Ordinal);

            (string line, int exitCode) = await RunAsync(startInfo);

            Assert.Equal(inheritedValue, line);
            Assert.Equal(0, exitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVariable, previousValue);
        }
    }

    private static ClientEngineStartInfo MakeEchoStartInfo(string envVariable, string? passwordValue)
    {
        string fileName;
        string[] arguments;
        if (OperatingSystem.IsWindows())
        {
            fileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            arguments = ["/d", "/c", "echo %" + envVariable + "%"];
        }
        else
        {
            fileName = "/bin/sh";
            arguments = ["-c", "printf '%s\\n' \"$" + envVariable + "\""];
        }

        return new ClientEngineStartInfo(fileName, arguments, "profile folder/profile.json", envVariable)
        {
            PasswordValue = passwordValue,
        };
    }

    private static async Task<(string Line, int ExitCode)> RunAsync(ClientEngineStartInfo startInfo)
    {
        await using IClientEngineProcess process = await ProcessClientEngineHost.Instance.StartAsync(startInfo);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            string? line = null;
            await foreach (string item in process.ReadStandardOutputLinesAsync(timeout.Token))
            {
                line = item;
                break;
            }

            int exitCode = await process.WaitForExitAsync(timeout.Token);
            return (line ?? throw new InvalidOperationException("The child process produced no stdout line."), exitCode);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The child process did not finish within the test timeout.");
        }
    }

    private static string UniqueEnvironmentVariable() =>
        "TSUBASA_TEST_HOST_ENV_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
}
