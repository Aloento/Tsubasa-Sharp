using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Dns;

/// <summary>
/// Which resolver pool a transport may serve. <see cref="Direct"/> transports are only ever used for
/// policy-direct questions and <see cref="Proxy"/> transports only for policy-proxy questions;
/// <see cref="DnsResolver"/> rejects a transport placed in the wrong pool at construction time and
/// never falls back from the proxy pool to the direct pool.
/// </summary>
public enum DnsTransportTier
{
    Direct,
    Proxy,
}

public enum DnsTransportProtocol
{
    Udp,
    Tcp,
    DnsOverHttp,
    DnsOverTls,
}

public enum DnsTransportError
{
    Timeout,
    ConnectionFailed,
    Io,
    Protocol,
    HttpStatus,
    TlsAuthentication,
}

/// <summary>Sanitized transport failure. Messages never contain DNS payload bytes.</summary>
public sealed class DnsTransportException : Exception
{
    public DnsTransportException(DnsTransportError error, string message, int? httpStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        HttpStatusCode = httpStatusCode;
    }

    public DnsTransportError Error { get; }

    /// <summary>HTTP status code when <see cref="Error"/> is <see cref="DnsTransportError.HttpStatus"/>.</summary>
    public int? HttpStatusCode { get; }
}

/// <summary>
/// Offline-testable upstream DNS transport. Implementations serialize <paramref name="query"/>,
/// apply their own bounded timeout/retry policy, parse the reply and validate that it is a response
/// to the same ID/opcode/question (see <see cref="DnsTransportValidator.EnsureValidResponse"/>).
/// DNS error RCODEs are returned as messages, not exceptions; the resolver decides whether an RCODE
/// is retryable. Cancelled by the caller: <see cref="OperationCanceledException"/> propagates.
/// </summary>
public interface IDnsTransport
{
    /// <summary>Short diagnostic identifier (no secrets).</summary>
    string Name { get; }

    /// <summary>Pool this transport is allowed to serve. Must match the resolver list it is registered in.</summary>
    DnsTransportTier Tier { get; }

    DnsTransportProtocol Protocol { get; }

    ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default);
}

public static class DnsTransportValidator
{
    /// <summary>
    /// Checks that <paramref name="response"/> is a response to <paramref name="query"/>: QR set, same
    /// ID and opcode, and the same questions (DNS names compared ASCII case-insensitively). Throws
    /// <see cref="DnsTransportException"/> with <see cref="DnsTransportError.Protocol"/> otherwise.
    /// </summary>
    public static void EnsureValidResponse(DnsMessage query, DnsMessage response)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(response);
        if (!response.IsResponse)
            throw new DnsTransportException(DnsTransportError.Protocol, "The upstream message is not a DNS response.");
        if (response.Id != query.Id)
            throw new DnsTransportException(DnsTransportError.Protocol, "The upstream DNS response ID does not match the query ID.");
        if (response.OpCode != query.OpCode)
            throw new DnsTransportException(DnsTransportError.Protocol, "The upstream DNS response opcode does not match the query.");
        if (response.Questions.Count != query.Questions.Count)
            throw new DnsTransportException(DnsTransportError.Protocol, "The upstream DNS response question count does not match the query.");
        for (int i = 0; i < query.Questions.Count; i++)
        {
            DnsQuestion expected = query.Questions[i];
            DnsQuestion actual = response.Questions[i];
            string expectedName;
            string actualName;
            try
            {
                expectedName = DnsName.Normalize(expected.Name);
                actualName = DnsName.Normalize(actual.Name);
            }
            catch (DnsFormatException)
            {
                throw new DnsTransportException(DnsTransportError.Protocol, "The DNS question name is malformed.");
            }
            if (!string.Equals(expectedName, actualName, StringComparison.Ordinal)
                || expected.Type != actual.Type || expected.Class != actual.Class)
                throw new DnsTransportException(DnsTransportError.Protocol, "The upstream DNS response question does not match the query.");
        }
    }

    internal static void ValidateCommonOptions(TimeSpan timeout, int maxAttempts, string paramName)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(paramName, "Timeout must be positive and at most one day.");
        if (maxAttempts is < 1 or > 16)
            throw new ArgumentOutOfRangeException(paramName, "MaxAttempts must be between 1 and 16.");
    }

    internal static DnsMessage ParseResponse(ReadOnlySpan<byte> payload, DnsMessage query)
    {
        DnsMessage response;
        try
        {
            response = DnsCodec.Parse(payload);
        }
        catch (DnsFormatException ex)
        {
            throw new DnsTransportException(DnsTransportError.Protocol, "The upstream DNS response is malformed: " + ex.Error + ".", innerException: ex);
        }
        EnsureValidResponse(query, response);
        return response;
    }
}
