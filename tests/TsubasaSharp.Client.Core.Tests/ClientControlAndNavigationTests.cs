namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientControlModelTests
{
    private static ClientProfile Profile => ClientProfile.DefaultChinaLossy;

    [Fact]
    public void NewModel_StartsDisconnectedAtRevisionZero()
    {
        var model = new ClientControlModel();

        ClientControlSnapshot snapshot = model.Snapshot;

        Assert.Equal(0L, snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, snapshot.State);
        Assert.Null(snapshot.Profile);
        Assert.Null(snapshot.SessionId);
        Assert.Null(snapshot.ErrorMessage);
    }

    [Fact]
    public void Lifecycle_AcceptedEventsAdvanceStateAndRevisionMonotonically()
    {
        var model = new ClientControlModel();
        ClientProfile profile = Profile;

        ClientTransitionResult begin = model.BeginConnect(profile);
        Assert.True(begin.Succeeded);
        Assert.Equal(ClientTransitionStatus.Succeeded, begin.Status);
        Assert.Equal(1L, begin.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Connecting, begin.Snapshot.State);
        Assert.Equal(profile, begin.Snapshot.Profile);
        Assert.Null(begin.Snapshot.SessionId);
        Assert.Null(begin.Snapshot.ErrorMessage);

        ClientTransitionResult connected = model.MarkConnected(profile, " session-42 ");
        Assert.True(connected.Succeeded);
        Assert.Equal(2L, connected.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Connected, connected.Snapshot.State);
        Assert.Equal("session-42", connected.Snapshot.SessionId);
        Assert.Null(connected.Snapshot.ErrorMessage);

        ClientTransitionResult failed = model.Fail(" network down ");
        Assert.True(failed.Succeeded);
        Assert.Equal(3L, failed.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Error, failed.Snapshot.State);
        Assert.Equal(profile, failed.Snapshot.Profile);
        Assert.Null(failed.Snapshot.SessionId);
        Assert.Equal("network down", failed.Snapshot.ErrorMessage);

        ClientTransitionResult disconnected = model.Disconnect();
        Assert.True(disconnected.Succeeded);
        Assert.Equal(4L, disconnected.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, disconnected.Snapshot.State);
        Assert.Null(disconnected.Snapshot.Profile);
        Assert.Null(disconnected.Snapshot.SessionId);
        Assert.Null(disconnected.Snapshot.ErrorMessage);
        Assert.Equal(disconnected.Snapshot, model.Snapshot);
    }

    [Fact]
    public void Error_CanRetry_AndClearsThePreviousError()
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);
        model.Fail("first failure");

        ClientTransitionResult retry = model.BeginConnect(Profile);

        Assert.True(retry.Succeeded);
        Assert.Equal(3L, retry.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Connecting, retry.Snapshot.State);
        Assert.Equal(Profile, retry.Snapshot.Profile);
        Assert.Null(retry.Snapshot.SessionId);
        Assert.Null(retry.Snapshot.ErrorMessage);
    }

    [Fact]
    public void Disconnect_FromError_ReturnsToDisconnectedAndClearsError()
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);
        model.Fail("failed");

        ClientTransitionResult result = model.Disconnect();

        Assert.True(result.Succeeded);
        Assert.Equal(3L, result.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, result.Snapshot.State);
        Assert.Null(result.Snapshot.Profile);
        Assert.Null(result.Snapshot.SessionId);
        Assert.Null(result.Snapshot.ErrorMessage);
    }

    [Fact]
    public void DisconnectedModel_RejectsMarkConnectedFailAndDisconnectWithoutMutation()
    {
        var model = new ClientControlModel();
        ClientControlSnapshot initial = model.Snapshot;

        ClientTransitionResult[] results =
        [
            model.MarkConnected(Profile, "session"),
            model.Fail("failed"),
            model.Disconnect(),
        ];

        Assert.All(results, result =>
        {
            Assert.False(result.Succeeded);
            Assert.Equal(ClientTransitionStatus.InvalidTransition, result.Status);
            Assert.Equal(initial, result.Snapshot);
        });
        Assert.Equal(initial, model.Snapshot);
    }

    [Fact]
    public void BeginConnect_IsRejectedWhileConnectingOrConnected()
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);
        ClientControlSnapshot whileConnecting = model.Snapshot;

        ClientTransitionResult duplicate = model.BeginConnect(Profile);
        Assert.Equal(ClientTransitionStatus.InvalidTransition, duplicate.Status);
        Assert.Equal(whileConnecting, duplicate.Snapshot);

        model.MarkConnected(Profile);
        ClientControlSnapshot whileConnected = model.Snapshot;
        ClientTransitionResult again = model.BeginConnect(Profile);
        Assert.Equal(ClientTransitionStatus.InvalidTransition, again.Status);
        Assert.Equal(whileConnected, again.Snapshot);
        Assert.Equal(whileConnected, model.Snapshot);
    }

    [Fact]
    public void Fail_IsRejectedWhenAlreadyInErrorState()
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);
        model.Fail("first");
        ClientControlSnapshot before = model.Snapshot;

        ClientTransitionResult result = model.Fail("second");

        Assert.Equal(ClientTransitionStatus.InvalidTransition, result.Status);
        Assert.Equal(before, result.Snapshot);
        Assert.Equal(before, model.Snapshot);
    }

    [Fact]
    public void MarkConnected_RejectsDifferentProfile_WithoutChangingPendingState()
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);
        ClientControlSnapshot pending = model.Snapshot;
        ClientProfile other = Profile with { Name = "other-v1" };

        ClientTransitionResult mismatch = model.MarkConnected(other, "session");

        Assert.False(mismatch.Succeeded);
        Assert.Equal(ClientTransitionStatus.ProfileMismatch, mismatch.Status);
        Assert.Equal(pending, mismatch.Snapshot);
        Assert.Equal(pending, model.Snapshot);

        ClientTransitionResult matched = model.MarkConnected(Profile, "session");
        Assert.True(matched.Succeeded);
        Assert.Equal(2L, matched.Snapshot.Revision);
    }

    [Fact]
    public void InvalidProfile_IsRejectedBeforeAnyStateChange()
    {
        ClientProfile invalid = Profile with { FecRepairs = 0, Harq = true };
        var model = new ClientControlModel();

        ClientProfileValidationException beginError =
            Assert.Throws<ClientProfileValidationException>(() => model.BeginConnect(invalid));
        Assert.Equal(nameof(ClientProfile.FecRepairs), beginError.Field);
        Assert.Equal(0L, model.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, model.Snapshot.State);

        model.BeginConnect(Profile);
        ClientControlSnapshot pending = model.Snapshot;
        ClientProfileValidationException markError =
            Assert.Throws<ClientProfileValidationException>(() => model.MarkConnected(invalid, "session"));
        Assert.Equal(nameof(ClientProfile.FecRepairs), markError.Field);
        Assert.Equal(pending, model.Snapshot);
    }

    [Theory]
    [InlineData("  session-42  ", "session-42")]
    [InlineData("", null)]
    [InlineData(" \t ", null)]
    [InlineData(null, null)]
    public void MarkConnected_NormalizesOptionalSessionId(string? input, string? expected)
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);

        ClientTransitionResult result = model.MarkConnected(Profile, input);

        Assert.True(result.Succeeded);
        Assert.Equal(ClientConnectionState.Connected, result.Snapshot.State);
        Assert.Equal(expected, result.Snapshot.SessionId);
    }

    [Fact]
    public void Fail_RedactsCredentialFormsAndProfileEnvironmentVariable()
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);
        const string message =
            "dial failed: PASSWORD=HUNTER2_SECRET; passwd=pw2; pwd=p3; token=tok3; api_key=key4; " +
            "TSUBASA_PASSWORD=env-secret; Authorization: Bearer header.secret; " +
            "proxy=http://alice:urlsecret@127.0.0.1:8080/x?token=querysecret&ok=1";

        ClientTransitionResult result = model.Fail(message);

        Assert.True(result.Succeeded);
        Assert.Equal(ClientConnectionState.Error, result.Snapshot.State);
        string errorText = Assert.IsType<string>(result.Snapshot.ErrorMessage);
        string[] secrets =
        [
            "HUNTER2_SECRET", "pw2", "p3", "tok3", "key4", "env-secret",
            "header.secret", "urlsecret", "querysecret",
        ];
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, errorText));
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, model.Snapshot.ToString()));
        Assert.Contains("dial failed", errorText);
        Assert.Contains("[REDACTED]", errorText);
        Assert.Contains("ok=1", errorText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n ")]
    public void Fail_BlankMessage_UsesFallback(string? message)
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);

        ClientTransitionResult result = model.Fail(message);

        Assert.True(result.Succeeded);
        Assert.Equal("Connection failed.", result.Snapshot.ErrorMessage);
    }

    [Fact]
    public void Fail_NormalizesWhitespaceAndBoundsMessageLength()
    {
        var model = new ClientControlModel();
        model.BeginConnect(Profile);
        string message = "line1\r\n\tline2 " + new string('x', 700);

        ClientTransitionResult result = model.Fail(message);
        string errorText = Assert.IsType<string>(result.Snapshot.ErrorMessage);

        Assert.StartsWith("line1 line2", errorText);
        Assert.DoesNotContain("\n", errorText);
        Assert.DoesNotContain("\r", errorText);
        Assert.DoesNotContain("\t", errorText);
        Assert.Equal(ClientControlModel.MaxErrorMessageLength, errorText.Length);
        Assert.EndsWith("…", errorText);
    }

    [Fact]
    public async Task ConcurrentBeginConnect_AllowsExactlyOneWinner()
    {
        var model = new ClientControlModel();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ClientTransitionResult>[] tasks = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                return model.BeginConnect(Profile);
            }))
            .ToArray();

        gate.SetResult(true);
        ClientTransitionResult[] results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(result => result.Succeeded));
        Assert.All(results.Where(result => !result.Succeeded),
            result => Assert.Equal(ClientTransitionStatus.InvalidTransition, result.Status));
        ClientControlSnapshot snapshot = model.Snapshot;
        Assert.Equal(ClientConnectionState.Connecting, snapshot.State);
        Assert.Equal(1L, snapshot.Revision);
        Assert.Equal(Profile, snapshot.Profile);
    }

    [Fact]
    public async Task ConcurrentFailAndDisconnect_LeavesConsistentTerminalSnapshot()
    {
        for (int iteration = 0; iteration < 40; iteration++)
        {
            var model = new ClientControlModel();
            model.BeginConnect(Profile);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ClientTransitionResult> failTask = Task.Run(async () =>
            {
                await gate.Task;
                return model.Fail("boom");
            });
            Task<ClientTransitionResult> disconnectTask = Task.Run(async () =>
            {
                await gate.Task;
                return model.Disconnect();
            });

            gate.SetResult(true);
            ClientTransitionResult[] results = await Task.WhenAll(failTask, disconnectTask);
            int successes = results.Count(result => result.Succeeded);
            ClientControlSnapshot snapshot = model.Snapshot;

            Assert.InRange(successes, 1, 2);
            Assert.Equal(ClientConnectionState.Disconnected, snapshot.State);
            Assert.Equal(1L + successes, snapshot.Revision);
            Assert.Null(snapshot.Profile);
            Assert.Null(snapshot.SessionId);
            Assert.Null(snapshot.ErrorMessage);
        }
    }
}

public sealed class ShellNavigationTests
{
    [Fact]
    public void NewModel_StartsOnDashboard()
    {
        var navigation = new ShellNavigationModel();

        Assert.Equal(ShellPage.Dashboard, navigation.CurrentPage);
        Assert.False(navigation.Navigate(ShellPage.Dashboard));
    }

    [Fact]
    public void Navigate_CoversAllFivePages_AndReportsWhetherItChanged()
    {
        var navigation = new ShellNavigationModel();
        ShellPage[] pages =
        [
            ShellPage.Nodes,
            ShellPage.Connections,
            ShellPage.Logs,
            ShellPage.Settings,
            ShellPage.Dashboard,
        ];

        Assert.All(pages, page =>
        {
            Assert.True(navigation.Navigate(page));
            Assert.Equal(page, navigation.CurrentPage);
            Assert.False(navigation.Navigate(page));
        });
    }

    [Fact]
    public void Navigate_UndefinedPage_IsRejectedWithoutChange()
    {
        var navigation = new ShellNavigationModel();
        navigation.Navigate(ShellPage.Logs);

        Assert.Throws<ArgumentOutOfRangeException>(() => navigation.Navigate((ShellPage)99));

        Assert.Equal(ShellPage.Logs, navigation.CurrentPage);
    }
}
