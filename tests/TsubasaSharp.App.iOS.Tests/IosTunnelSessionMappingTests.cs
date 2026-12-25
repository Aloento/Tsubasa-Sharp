using TsubasaSharp.App.Avalonia.Platforms.iOS;
using TsubasaSharp.Client.Core;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosTunnelSessionMappingTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset ConnectedAt = new(2026, 1, 2, 2, 0, 0, TimeSpan.Zero);

    private static ClientProfile CreateProfile() => new()
    {
        Name = "Tokyo relay",
        ServerHost = "relay.example.com",
        ServerPort = 8443,
        PasswordEnvironmentVariable = "TSUBASA_PASSWORD",
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = true,
        Reorder = true,
        ObfsPrefix = ObfsPrefix.Random,
    };

    // The phase enum is internal to the shared source; xUnit theories pass its numeric value instead.
    [Theory]
    [InlineData(0, ClientConnectionState.Disconnected, ClientLifecycleState.Stopped, ClientCaptureState.Inactive)]
    [InlineData(1, ClientConnectionState.Connecting, ClientLifecycleState.Starting, ClientCaptureState.Applying)]
    [InlineData(2, ClientConnectionState.Connected, ClientLifecycleState.Running, ClientCaptureState.Active)]
    [InlineData(3, ClientConnectionState.Connecting, ClientLifecycleState.Starting, ClientCaptureState.Applying)]
    [InlineData(4, ClientConnectionState.Disconnected, ClientLifecycleState.Stopping, ClientCaptureState.Restoring)]
    [InlineData(5, ClientConnectionState.Error, ClientLifecycleState.Error, ClientCaptureState.Failed)]
    public void Map_ProjectsTheSharedLifecycleFields(
        int phaseValue,
        ClientConnectionState state,
        ClientLifecycleState lifecycle,
        ClientCaptureState captureState)
    {
        IosTunnelPhase phase = (IosTunnelPhase)phaseValue;
        ClientProfile profile = CreateProfile();

        ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(
            phase,
            7,
            profile,
            Now,
            ConnectedAt,
            phase == IosTunnelPhase.Failed ? IosTunnelFailure.TunnelStartFailed : IosTunnelFailure.None);

        Assert.Equal(7, snapshot.Revision);
        Assert.Equal(state, snapshot.State);
        Assert.Equal(lifecycle, snapshot.Lifecycle);
        Assert.Equal(ClientCaptureMode.Tun, snapshot.CaptureMode);
        Assert.Equal(captureState, snapshot.CaptureState);
        Assert.Equal(Now, snapshot.UpdatedAt);
        Assert.Equal(profile, snapshot.Profile);
    }

    [Fact]
    public void Map_NeverInvientsAProxyEndpointOrTrafficStatistics()
    {
        foreach (IosTunnelPhase phase in Enum.GetValues<IosTunnelPhase>())
        {
            ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(phase, 1, CreateProfile(), Now, ConnectedAt);

            Assert.Null(snapshot.ProxyHost);
            Assert.Null(snapshot.ProxyPort);
            Assert.Equal(0, snapshot.ActiveConnections);
            Assert.Equal(0, snapshot.TotalConnections);
            Assert.Equal(0, snapshot.BytesUp);
            Assert.Equal(0, snapshot.BytesDown);
            Assert.Null(snapshot.LastStatsAt);
        }
    }

    [Fact]
    public void Map_OnlyAConnectedPhaseReportsTunRolesAndHealthEvidence()
    {
        foreach (IosTunnelPhase phase in Enum.GetValues<IosTunnelPhase>())
        {
            ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(phase, 1, CreateProfile(), Now, ConnectedAt);
            bool connected = phase == IosTunnelPhase.Connected;

            Assert.Equal(connected ? SystemProxyEndpointRole.All : SystemProxyEndpointRole.None, snapshot.CaptureRoles);
            Assert.Equal(connected ? ClientSessionHealth.Healthy : ClientSessionHealth.Unknown, snapshot.Health);
            Assert.Equal(connected ? Now : null, snapshot.HealthEvidenceAt);
            Assert.Equal(connected ? ConnectedAt : null, snapshot.ConnectedSince);
        }
    }

    [Fact]
    public void Map_ConnectedWithoutAConnectedTimestampFallsBackToNow()
    {
        ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(
            IosTunnelPhase.Connected,
            1,
            CreateProfile(),
            Now,
            null);

        Assert.Equal(Now, snapshot.ConnectedSince);
        Assert.Equal(Now, snapshot.HealthEvidenceAt);
        Assert.Equal(ClientLifecycleState.Running, snapshot.Lifecycle);
    }

    [Fact]
    public void Map_FailedPhaseReportsTheFixedFailureMessageAsBothErrorFields()
    {
        foreach (IosTunnelFailure failure in Enum.GetValues<IosTunnelFailure>())
        {
            ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(
                IosTunnelPhase.Failed,
                1,
                CreateProfile(),
                Now,
                ConnectedAt,
                failure);

            string expected = IosTunnelSessionMapping.DescribeError(failure);
            Assert.False(string.IsNullOrWhiteSpace(expected));
            Assert.Equal(expected, snapshot.ErrorMessage);
            Assert.Equal(expected, snapshot.CaptureError);
            Assert.Equal(ClientConnectionState.Error, snapshot.State);
            Assert.Equal(ClientLifecycleState.Error, snapshot.Lifecycle);
            Assert.Null(snapshot.ConnectedSince);
            Assert.NotEqual(ClientLifecycleState.Running, snapshot.Lifecycle);
        }
    }

    [Fact]
    public void Map_NonFailedPhasesCarryNoErrorMessage()
    {
        foreach (IosTunnelPhase phase in Enum.GetValues<IosTunnelPhase>())
        {
            if (phase == IosTunnelPhase.Failed)
                continue;

            ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(
                phase,
                1,
                CreateProfile(),
                Now,
                ConnectedAt,
                IosTunnelFailure.TunnelStoppedUnexpectedly);

            Assert.Null(snapshot.ErrorMessage);
            Assert.Null(snapshot.CaptureError);
        }
    }

    [Fact]
    public void Map_AcceptsAnUnavailableProfileWhenTheSessionFailed()
    {
        ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(
            IosTunnelPhase.Failed,
            3,
            null,
            Now,
            null,
            IosTunnelFailure.ProfileUnavailable);

        Assert.Null(snapshot.Profile);
        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Equal(IosTunnelSessionMapping.DescribeError(IosTunnelFailure.ProfileUnavailable), snapshot.ErrorMessage);
    }

    [Fact]
    public void DescribeError_IsFixedTextForEveryFailureClass()
    {
        var messages = new HashSet<string>(StringComparer.Ordinal);
        foreach (IosTunnelFailure failure in Enum.GetValues<IosTunnelFailure>())
        {
            string message = IosTunnelSessionMapping.DescribeError(failure);
            Assert.False(string.IsNullOrWhiteSpace(message));
            if (failure != IosTunnelFailure.None)
                Assert.True(messages.Add(message), "Duplicate message for " + failure);
        }

        // None maps to the generic fallback message, which no named failure class reuses.
        Assert.DoesNotContain(IosTunnelSessionMapping.DescribeError(IosTunnelFailure.None), messages);
    }

    [Theory]
    [InlineData(0, ClientSessionLogLevel.Info)]
    [InlineData(1, ClientSessionLogLevel.Info)]
    [InlineData(2, ClientSessionLogLevel.Info)]
    [InlineData(3, ClientSessionLogLevel.Warning)]
    [InlineData(4, ClientSessionLogLevel.Info)]
    [InlineData(5, ClientSessionLogLevel.Error)]
    public void DescribeLogLevel_MapsEveryPhase(int phaseValue, ClientSessionLogLevel expected)
    {
        Assert.Equal(expected, IosTunnelSessionMapping.DescribeLogLevel((IosTunnelPhase)phaseValue));
    }

    [Fact]
    public void DescribeLog_IsNonEmptyForEveryPhaseAndCarriesTheFailureText()
    {
        foreach (IosTunnelPhase phase in Enum.GetValues<IosTunnelPhase>())
        {
            string text = IosTunnelSessionMapping.DescribeLog(phase, IosTunnelPhase.Failed == phase ? IosTunnelFailure.TunnelStartFailed : IosTunnelFailure.None);
            Assert.False(string.IsNullOrWhiteSpace(text));
            if (phase == IosTunnelPhase.Failed)
                Assert.Contains(IosTunnelSessionMapping.DescribeError(IosTunnelFailure.TunnelStartFailed), text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LogCapacity_IsBoundedAtOneHundredEntries()
    {
        Assert.Equal(100, IosTunnelSessionMapping.LogCapacity);
    }

    [Fact]
    public void CreateConfiguration_RejectsNullProfilesAndEmptyIds()
    {
        Assert.Throws<ArgumentNullException>(() => IosTunnelSessionMapping.CreateConfiguration(null!, "profile-1"));
        Assert.Throws<ArgumentException>(() => IosTunnelSessionMapping.CreateConfiguration(CreateProfile(), ""));
    }

    [Fact]
    public void CreateDisplayProfile_RejectsANullConfiguration()
    {
        Assert.Throws<ArgumentNullException>(() => IosTunnelSessionMapping.CreateDisplayProfile(null!));
    }
}
