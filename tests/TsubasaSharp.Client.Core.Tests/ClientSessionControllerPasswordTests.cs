using static TsubasaSharp.Client.Core.Tests.ClientSessionTestKit;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientSessionControllerPasswordTests
{
    [Fact]
    public async Task Start_WithPasswordProvider_UsesSecretOnlyForLaunchAndRedactsAllText()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        const string fixtureText = "ui-provider-fixture-9f3a-value";
        string cliPath = temp.CreateFakeCli();
        ClientProfile? providerProfile = null;
        await using var controller = new ClientSessionController(
            MakeOptions(host, temp, cliPath, passwordProvider: profile =>
            {
                providerProfile = profile;
                return fixtureText;
            }));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();

        Assert.Same(profile, providerProfile);
        ClientEngineStartInfo request = Assert.Single(host.Requests);
        Assert.Equal(fixtureText, request.PasswordValue);
        Assert.Equal(profile.PasswordEnvironmentVariable, request.PasswordEnvironmentVariable);
        string printedStartInfo = request.ToString();
        Assert.DoesNotContain(fixtureText, printedStartInfo, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", printedStartInfo, StringComparison.Ordinal);
        Assert.Contains("FileName", printedStartInfo, StringComparison.Ordinal);
        Assert.Contains("Arguments", printedStartInfo, StringComparison.Ordinal);
        Assert.Contains("ProfilePath", printedStartInfo, StringComparison.Ordinal);
        Assert.Contains("PasswordEnvironmentVariable", printedStartInfo, StringComparison.Ordinal);

        Assert.True(File.Exists(request.ProfilePath));
        string profileText = File.ReadAllText(request.ProfilePath);
        Assert.DoesNotContain(fixtureText, profileText, StringComparison.Ordinal);
        Assert.Equal(profile, new ProfileStore(request.ProfilePath).Load());

        process.EmitStderr("engine echoed " + fixtureText);
        process.EmitStderr("Authorization: Bearer " + fixtureText);
        process.EmitStdout("not-json " + fixtureText);
        await WaitUntilAsync(
            () => controller.Logs.Any(entry => entry.Message.Contains("engine echoed [REDACTED]", StringComparison.Ordinal)) &&
                  controller.Logs.Any(entry => entry.Message.Contains("Ignored malformed engine output line", StringComparison.Ordinal)),
            "The literal provider password was not redacted from engine output before it reached the log.");

        process.EmitReady("127.0.0.1:43991");
        ClientSessionSnapshot connected = await start;

        Assert.Equal(ClientConnectionState.Connected, connected.State);
        Assert.Equal("127.0.0.1", connected.ProxyHost);
        Assert.Equal(43991, connected.ProxyPort);
        Assert.Same(profile, connected.Profile);
        Assert.Null(connected.ErrorMessage);
        string allLogs = string.Join("\n", controller.Logs.Select(entry => entry.Message));
        Assert.DoesNotContain(fixtureText, allLogs, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain(fixtureText, connected.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(fixtureText, controller.Snapshot.ToString(), StringComparison.Ordinal);

        ClientSessionSnapshot stopped = await controller.StopAsync();

        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.DoesNotContain(fixtureText, stopped.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            fixtureText,
            string.Join("\n", controller.Logs.Select(entry => entry.Message)),
            StringComparison.Ordinal);
        Assert.False(File.Exists(request.ProfilePath));
    }

    [Fact]
    public async Task Start_WithPasswordProvider_IsCalledOncePerLaunchAndNotForIdempotentStarts()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        int calls = 0;
        await using var controller = new ClientSessionController(
            MakeOptions(host, temp, temp.CreateFakeCli(), passwordProvider: _ => $"provider-password-{++calls}"));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> firstStart = controller.StartAsync(profile);
        FakeEngineProcess firstProcess = await host.NextProcessAsync();
        firstProcess.EmitReady("127.0.0.1:43992");
        ClientSessionSnapshot connected = await firstStart;

        Assert.Equal(1, calls);
        Assert.Equal("provider-password-1", Assert.Single(host.Requests).PasswordValue);
        Assert.Equal(connected, await controller.StartAsync(profile));
        Assert.Equal(1, calls);
        Assert.Single(host.Requests);

        await controller.StopAsync();

        Task<ClientSessionSnapshot> secondStart = controller.StartAsync(profile);
        FakeEngineProcess secondProcess = await host.NextProcessAsync();
        Assert.Equal(2, calls);
        Assert.Equal("provider-password-2", host.Requests[1].PasswordValue);
        secondProcess.EmitReady("127.0.0.1:43993");
        Assert.Equal(ClientConnectionState.Connected, (await secondStart).State);
        Assert.Equal(2, calls);
        await controller.StopAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Start_MissingProviderPassword_ReportsErrorWithoutEnvironmentFallbackOrSpawn(string? providerValue)
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        string envVariable = UniqueEnvironmentVariable();
        string? previousValue = Environment.GetEnvironmentVariable(envVariable);
        const string environmentSecret = "environment-backup-must-not-be-used";
        try
        {
            Environment.SetEnvironmentVariable(envVariable, environmentSecret);
            ClientProfile profile = MakeProfile("profile-needing-password") with { PasswordEnvironmentVariable = envVariable };
            string cliPath = temp.CreateFakeCli();
            await using var controller = new ClientSessionController(
                MakeOptions(host, temp, cliPath, passwordProvider: _ => providerValue));

            ClientSessionSnapshot snapshot = await controller.StartAsync(profile);

            Assert.Equal(ClientConnectionState.Error, snapshot.State);
            Assert.Equal(
                $"No password is available for profile '{profile.Name}'. Provide a password for the profile or set the {envVariable} environment variable.",
                snapshot.ErrorMessage);
            Assert.Null(snapshot.ProxyHost);
            Assert.Null(snapshot.ProxyPort);
            Assert.Empty(host.Requests);
            Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
            Assert.DoesNotContain(environmentSecret, snapshot.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(
                environmentSecret,
                string.Join("\n", controller.Logs.Select(entry => entry.Message)),
                StringComparison.Ordinal);
            Assert.Contains(controller.Logs, entry => entry.Level == ClientSessionLogLevel.Error && entry.Message == snapshot.ErrorMessage);

            ClientSessionSnapshot stopped = await controller.StopAsync();
            Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
            Assert.Null(stopped.ErrorMessage);
            Assert.Null(stopped.ProxyHost);
            Assert.Empty(host.Requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVariable, previousValue);
        }
    }

    [Fact]
    public async Task Start_WithoutProviderAndUnsetEnvironmentPassword_ReportsErrorWithoutSpawn()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        string envVariable = UniqueEnvironmentVariable();
        string? previousValue = Environment.GetEnvironmentVariable(envVariable);
        try
        {
            Environment.SetEnvironmentVariable(envVariable, null);
            ClientProfile profile = MakeProfile("profile-without-provider") with { PasswordEnvironmentVariable = envVariable };
            ClientSessionOptions options = MakeOptionsWithEnvironmentPassword(host, temp, temp.CreateFakeCli());
            Assert.Null(options.PasswordProvider);
            await using var controller = new ClientSessionController(options);

            ClientSessionSnapshot snapshot = await controller.StartAsync(profile);

            Assert.Equal(ClientConnectionState.Error, snapshot.State);
            Assert.Contains(profile.Name, snapshot.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains(envVariable, snapshot.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("No password is available", snapshot.ErrorMessage, StringComparison.Ordinal);
            Assert.Empty(host.Requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVariable, previousValue);
        }
    }

    [Fact]
    public async Task Start_WithoutProvider_UsesEnvironmentPasswordAtLaunchTime()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        string envVariable = UniqueEnvironmentVariable();
        string? previousValue = Environment.GetEnvironmentVariable(envVariable);
        const string firstSecret = "env-provider-fixture-4c1f-first";
        const string secondSecret = "env-provider-fixture-7b2e-second";
        try
        {
            Environment.SetEnvironmentVariable(envVariable, firstSecret);
            ClientProfile profile = MakeProfile("profile-environment-password") with { PasswordEnvironmentVariable = envVariable };
            ClientSessionOptions options = MakeOptionsWithEnvironmentPassword(host, temp, temp.CreateFakeCli());
            Assert.Null(options.PasswordProvider);
            await using var controller = new ClientSessionController(options);

            Task<ClientSessionSnapshot> firstStart = controller.StartAsync(profile);
            FakeEngineProcess firstProcess = await host.NextProcessAsync();
            ClientEngineStartInfo firstRequest = Assert.Single(host.Requests);
            Assert.Equal(firstSecret, firstRequest.PasswordValue);
            Assert.Equal(envVariable, firstRequest.PasswordEnvironmentVariable);
            Assert.DoesNotContain(firstSecret, firstRequest.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(firstSecret, File.ReadAllText(firstRequest.ProfilePath), StringComparison.Ordinal);
            firstProcess.EmitStderr("engine echoed " + firstSecret);
            await WaitUntilAsync(() => controller.Logs.Any(entry => entry.Message.Contains("engine echoed [REDACTED]", StringComparison.Ordinal)));
            firstProcess.EmitReady("127.0.0.1:43994");
            ClientSessionSnapshot connected = await firstStart;

            Assert.Equal(ClientConnectionState.Connected, connected.State);
            Assert.DoesNotContain(firstSecret, connected.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(
                firstSecret,
                string.Join("\n", controller.Logs.Select(entry => entry.Message)),
                StringComparison.Ordinal);
            await controller.StopAsync();

            Environment.SetEnvironmentVariable(envVariable, secondSecret);
            Task<ClientSessionSnapshot> secondStart = controller.StartAsync(profile);
            FakeEngineProcess secondProcess = await host.NextProcessAsync();
            Assert.Equal(secondSecret, host.Requests[1].PasswordValue);
            secondProcess.EmitReady("127.0.0.1:43995");
            Assert.Equal(ClientConnectionState.Connected, (await secondStart).State);
            await controller.StopAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVariable, previousValue);
        }
    }

    [Fact]
    public async Task Start_ProviderException_ReportsSafeErrorWithoutLeakingExceptionTextOrSpawning()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        const string fixtureText = "provider-exception-value-42";
        await using var controller = new ClientSessionController(
            MakeOptions(host, temp, temp.CreateFakeCli(), passwordProvider: _ =>
                throw new InvalidOperationException("provider exploded with " + fixtureText + " Bearer abc.def")));
        ClientProfile profile = MakeProfile();

        ClientSessionSnapshot snapshot = await controller.StartAsync(profile);

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Equal($"The password provider failed for profile '{profile.Name}'.", snapshot.ErrorMessage);
        Assert.DoesNotContain(fixtureText, snapshot.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer", snapshot.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(fixtureText, snapshot.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(fixtureText, string.Join("\n", controller.Logs.Select(entry => entry.Message)), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
    }

    [Fact]
    public async Task Start_HostFailureAfterPasswordResolution_RedactsLiteralProviderPassword()
    {
        using var temp = new TempTestDirectory();
        const string fixtureText = "host-failure-literal-value-5e77";
        var host = new FakeEngineHost
        {
            StartHandler = (_, _) => throw new InvalidOperationException("launch failed with " + fixtureText),
        };
        await using var controller = new ClientSessionController(
            MakeOptions(host, temp, temp.CreateFakeCli(), passwordProvider: _ => fixtureText));

        ClientSessionSnapshot snapshot = await controller.StartAsync(MakeProfile());

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Contains("Could not start the engine", snapshot.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", snapshot.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(fixtureText, snapshot.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(fixtureText, snapshot.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(fixtureText, string.Join("\n", controller.Logs.Select(entry => entry.Message)), StringComparison.Ordinal);
        Assert.Single(host.Requests);
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
    }

    [Fact]
    public void ClientEngineStartInfo_ToStringRedactsPasswordValueAndKeepsExistingFields()
    {
        const string fixtureText = "start-info-value-2b8d";
        string[] arguments = ["socks5", "--profile", "profile folder/profile.json", "--listen", "127.0.0.1:0", "--control"];
        var info = new ClientEngineStartInfo(
            "tool folder/tsubasa-sharp.exe",
            arguments,
            "profile folder/profile.json",
            "TSUBASA_PASSWORD")
        {
            PasswordValue = fixtureText,
        };

        string printed = info.ToString();

        Assert.DoesNotContain(fixtureText, printed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", printed, StringComparison.Ordinal);
        Assert.Contains("FileName", printed, StringComparison.Ordinal);
        Assert.Contains("Arguments", printed, StringComparison.Ordinal);
        Assert.Contains("ProfilePath", printed, StringComparison.Ordinal);
        Assert.Contains("PasswordEnvironmentVariable", printed, StringComparison.Ordinal);
        Assert.DoesNotContain("PasswordValue = " + fixtureText, printed, StringComparison.Ordinal);
        Assert.Contains("<null>", (info with { PasswordValue = null }).ToString(), StringComparison.Ordinal);

        var (fileName, deconstructedArguments, profilePath, environmentVariable) = info;
        Assert.Equal(info.FileName, fileName);
        Assert.Equal(arguments, deconstructedArguments);
        Assert.Equal(info.ProfilePath, profilePath);
        Assert.Equal(info.PasswordEnvironmentVariable, environmentVariable);
    }

    private static string UniqueEnvironmentVariable() =>
        "TSUBASA_TEST_UI_PASSWORD_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
}
