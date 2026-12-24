using System.Text.RegularExpressions;

namespace TsubasaSharp.Client.Core;

public enum ClientConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Error = 3,
}

public enum ClientTransitionStatus
{
    Succeeded = 0,
    InvalidTransition = 1,
    ProfileMismatch = 2,
}

public readonly record struct ClientTransitionResult(ClientTransitionStatus Status, ClientControlSnapshot Snapshot)
{
    public bool Succeeded => Status == ClientTransitionStatus.Succeeded;
}

public sealed record ClientControlSnapshot(
    long Revision,
    ClientConnectionState State,
    ClientProfile? Profile,
    string? SessionId,
    string? ErrorMessage);

public sealed class ClientControlModel
{
    public const int MaxErrorMessageLength = 512;
    private const string DefaultErrorMessage = "Connection failed.";

    private readonly object _gate = new();
    private ClientControlSnapshot _snapshot = new(0, ClientConnectionState.Disconnected, null, null, null);

    public ClientControlSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    public ClientTransitionResult BeginConnect(ClientProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();

        lock (_gate)
        {
            if (_snapshot.State is not (ClientConnectionState.Disconnected or ClientConnectionState.Error))
            {
                return Reject(ClientTransitionStatus.InvalidTransition);
            }

            return Commit(new ClientControlSnapshot(
                checked(_snapshot.Revision + 1),
                ClientConnectionState.Connecting,
                profile,
                null,
                null));
        }
    }

    public ClientTransitionResult MarkConnected(ClientProfile profile, string? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();

        lock (_gate)
        {
            if (_snapshot.State != ClientConnectionState.Connecting)
            {
                return Reject(ClientTransitionStatus.InvalidTransition);
            }

            if (_snapshot.Profile != profile)
            {
                return Reject(ClientTransitionStatus.ProfileMismatch);
            }

            string? normalizedSession = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
            return Commit(new ClientControlSnapshot(
                checked(_snapshot.Revision + 1),
                ClientConnectionState.Connected,
                profile,
                normalizedSession,
                null));
        }
    }

    public ClientTransitionResult Fail(string? message = null)
    {
        lock (_gate)
        {
            if (_snapshot.State is not (ClientConnectionState.Connecting or ClientConnectionState.Connected))
            {
                return Reject(ClientTransitionStatus.InvalidTransition);
            }

            string redacted = ErrorTextRedactor.Redact(message, _snapshot.Profile?.PasswordEnvironmentVariable);
            return Commit(new ClientControlSnapshot(
                checked(_snapshot.Revision + 1),
                ClientConnectionState.Error,
                _snapshot.Profile,
                null,
                redacted));
        }
    }

    public ClientTransitionResult Disconnect()
    {
        lock (_gate)
        {
            if (_snapshot.State == ClientConnectionState.Disconnected)
            {
                return Reject(ClientTransitionStatus.InvalidTransition);
            }

            return Commit(new ClientControlSnapshot(
                checked(_snapshot.Revision + 1),
                ClientConnectionState.Disconnected,
                null,
                null,
                null));
        }
    }

    private ClientTransitionResult Reject(ClientTransitionStatus status) => new(status, _snapshot);

    private ClientTransitionResult Commit(ClientControlSnapshot next)
    {
        _snapshot = next;
        return new ClientTransitionResult(ClientTransitionStatus.Succeeded, next);
    }
}

internal static class ErrorTextRedactor
{
    private const string SensitiveKeys = "password|passwd|pwd|passphrase|secret|token|api[_-]?key|authorization";

    private static readonly Regex BearerPattern = new(
        @"\bBearer\s+[A-Za-z0-9._~+/=-]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex UrlUserInfoPattern = new(
        @"(\b[a-z][a-z0-9+.-]*://)[^/\s@:]+:[^/\s@]+@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex WhitespacePattern = new(
        @"\s+",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Redact(string? message, string? environmentVariable)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Connection failed.";
        }

        string text = BearerPattern.Replace(message, "Bearer [REDACTED]");
        text = UrlUserInfoPattern.Replace(text, "$1[REDACTED]@");

        string keys = environmentVariable is null
            ? SensitiveKeys
            : $"{Regex.Escape(environmentVariable)}|{SensitiveKeys}";
        var assignmentPattern = new Regex(
            $@"(?<key>\b(?:{keys})\b)\s*[:=]\s*(""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;&]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        text = assignmentPattern.Replace(text, match => $"{match.Groups["key"].Value}=[REDACTED]");
        text = WhitespacePattern.Replace(text, " ").Trim();
        if (text.Length == 0)
        {
            return "Connection failed.";
        }

        if (text.Length > ClientControlModel.MaxErrorMessageLength)
        {
            int cut = ClientControlModel.MaxErrorMessageLength - 1;
            if (char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }

            text = string.Concat(text.AsSpan(0, cut), "…");
        }

        return text;
    }
}
