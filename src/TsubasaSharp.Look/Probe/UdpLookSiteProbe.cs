using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Look;

/// <summary>ADR section 4 probe interface; returns only valid first-flight samples.</summary>
public interface ISiteFirstFlightProbe
{
    Task<LookCalibration> ProbeAsync(string siteHost, int sitePort, string sni, CancellationToken ct);
}

/// <summary>Runtime failure category of a look-site probe.</summary>
public enum LookProbeError
{
    None = 0,
    DnsFailure,
    NoResponse,
    Io,
    Retry,
    MissingServerHello,
    HelloRetryRequest,
    UnsupportedCipherSuite,
    NotHybridGroup,
    ShortServerConnectionId,
    UnsupportedPacketClass,
    TooManyDatagrams,
    HelloCryptoMismatch,
    InvalidSampleShape,
    NoValidSample,
}

/// <summary>A look-site probe could not produce a valid calibration.</summary>
public sealed class LookProbeException : Exception
{
    public LookProbeException(LookProbeError error, string message, Exception? inner = null) : base(message, inner)
    {
        Error = error;
    }

    public LookProbeError Error { get; }
}

/// <summary>Timing and sample-count policy, matching upstream look defaults unless overridden for tests.</summary>
public sealed record LookProbeOptions
{
    public int Samples { get; init; } = 4;
    public int MaxAttempts { get; init; } = 8;
    public TimeSpan ReadWait { get; init; } = TimeSpan.FromMilliseconds(700);
    public TimeSpan FlightGap { get; init; } = TimeSpan.FromMilliseconds(100);
    public int MaxDatagrams { get; init; } = LookShapeLimits.MaxProbeDatagrams;
    public int DatagramSize { get; init; } = QuicClientFirstFlight.DefaultDatagramSize;

    public static LookProbeOptions Default { get; } = new();

    internal void Validate()
    {
        if (Samples is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(Samples), Samples, "Samples must be between 1 and 4.");
        if (MaxAttempts < Samples)
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, "MaxAttempts must be at least Samples.");
        if (ReadWait <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ReadWait), ReadWait, "ReadWait must be positive.");
        if (FlightGap <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(FlightGap), FlightGap, "FlightGap must be positive.");
        if (MaxDatagrams is < 1 or > LookShapeLimits.MaxProbeDatagrams)
            throw new ArgumentOutOfRangeException(nameof(MaxDatagrams), MaxDatagrams, "MaxDatagrams must be between 1 and 24.");
        if (DatagramSize is < LookShapeLimits.MinClientDatagramSize or > 16384)
            throw new ArgumentOutOfRangeException(nameof(DatagramSize), DatagramSize, "DatagramSize must be between 1200 and 16384.");
    }
}

/// <summary>
/// Sends a self-generated browser-shaped QUIC Initial flight to a named site and
/// records the first-flight datagram sizes, packet classes and timing. It does
/// not complete a handshake or authenticate the site; samples only describe the
/// passive first-flight shape.
/// </summary>
public sealed class UdpLookSiteProbe : ISiteFirstFlightProbe
{
    private readonly LookProbeOptions _options;
    private readonly TimeProvider _timeProvider;

    public UdpLookSiteProbe(LookProbeOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? LookProbeOptions.Default;
        _options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<LookCalibration> ProbeAsync(string siteHost, int sitePort, string sni, CancellationToken ct)
    {
        if (!LookSiteRules.TryNormalizeHost(siteHost, out string host, out string? hostError))
            throw new LookConfigurationException(LookErrorCodes.SiteUnsuitable, hostError ?? "look-site host is unsuitable");
        if (sitePort is < 1 or > 65535)
            throw new LookConfigurationException(LookErrorCodes.SiteUnsuitable, "look-site port must be between 1 and 65535");
        LookSiteRules.ValidateForQuicLook(new LookSiteAddress(host, sitePort), sni);
        if (!LookSiteRules.TryNormalizeHost(sni, out string normalizedSni, out string? sniError))
            throw new LookConfigurationException(LookErrorCodes.SiteUnsuitable, sniError ?? "SNI is unsuitable");
        ct.ThrowIfCancellationRequested();

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LookProbeException(LookProbeError.DnsFailure, $"DNS lookup failed for look-site '{host}': {ex.Message}", ex);
        }
        if (addresses.Length == 0)
            throw new LookProbeException(LookProbeError.DnsFailure, $"DNS lookup for look-site '{host}' returned no addresses.");
        IPAddress address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
        var endpoint = new IPEndPoint(address, sitePort);

        var samples = new List<LookFirstFlightShape>();
        int attempt = 0;
        LookProbeError lastError = LookProbeError.None;
        string lastMessage = "no attempt was made";
        while (attempt < _options.MaxAttempts && samples.Count < _options.Samples)
        {
            attempt++;
            (LookFirstFlightShape? shape, LookProbeError error, string message) = await ProbeOneAsync(endpoint, normalizedSni, ct).ConfigureAwait(false);
            if (shape is not null)
            {
                samples.Add(shape);
            }
            else
            {
                lastError = error;
                lastMessage = message;
            }
        }

        if (samples.Count == 0)
        {
            throw new LookProbeException(LookProbeError.NoValidSample,
                $"look-site calibration failed after {attempt} attempt(s); no valid sample ({lastError}: {lastMessage}).");
        }

        return new LookCalibration(host, sitePort, normalizedSni, samples, _timeProvider.GetUtcNow())
        {
            Source = "udp-probe",
        };
    }

    private async Task<(LookFirstFlightShape? Shape, LookProbeError Error, string Message)> ProbeOneAsync(IPEndPoint endpoint, string sni, CancellationToken ct)
    {
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Connect(endpoint);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return (null, LookProbeError.Io, "UDP connect failed: " + ex.Message);
        }

        LookClientFirstFlight flight;
        try
        {
            flight = QuicClientFirstFlight.Build(sni, datagramSize: _options.DatagramSize);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException)
        {
            return (null, LookProbeError.Io, "client first-flight construction failed: " + ex.Message);
        }

        long start = Stopwatch.GetTimestamp();
        try
        {
            foreach (byte[] datagram in flight.Datagrams)
                await socket.SendAsync(datagram, SocketFlags.None, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return (null, LookProbeError.Io, "UDP send failed: " + ex.Message);
        }

        var datagrams = new List<byte[]>();
        var times = new List<double>();
        byte[] buffer = new byte[LookShapeLimits.MaxDatagramBytes];
        while (datagrams.Count < _options.MaxDatagrams)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_options.ReadWait);
            try
            {
                int received = await socket.ReceiveAsync(buffer, SocketFlags.None, timeoutCts.Token).ConfigureAwait(false);
                if (received <= 0)
                    break;
                datagrams.Add(buffer.AsSpan(0, received).ToArray());
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                break; // read wait elapsed: end of this sample
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.MessageSize)
            {
                break; // no response on this attempt
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return (null, LookProbeError.Io, "UDP receive failed: " + ex.Message);
            }
        }

        if (datagrams.Count == 0)
            return (null, LookProbeError.NoResponse, "the site sent no datagrams within the read wait");

        int firstFlightCount = 1;
        double gapMs = _options.FlightGap.TotalMilliseconds;
        while (firstFlightCount < datagrams.Count && times[firstFlightCount] - times[firstFlightCount - 1] <= gapMs)
            firstFlightCount++;

        var memories = new ReadOnlyMemory<byte>[firstFlightCount];
        var firstTimes = new double[firstFlightCount];
        for (int i = 0; i < firstFlightCount; i++)
        {
            memories[i] = datagrams[i];
            firstTimes[i] = times[i];
        }

        LookServerFlightInspection inspection;
        try
        {
            inspection = LookServerFlightInspector.Inspect(memories, flight.DestinationConnectionId, firstTimes);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (null, LookProbeError.InvalidSampleShape, "could not inspect server flight: " + ex.Message);
        }

        if (inspection.IsRetry)
            return (null, LookProbeError.Retry, "site answered with a QUIC Retry, which look-site cannot follow");

        LookShapeValidationResult shapeResult = LookShapeValidator.ValidateSample(new LookFirstFlightShape(inspection.Datagrams));
        if (!shapeResult.IsValid)
        {
            LookProbeError error = shapeResult.Reason switch
            {
                LookRejectReason.UnknownPacketClass => LookProbeError.UnsupportedPacketClass,
                LookRejectReason.TooManyDatagrams => LookProbeError.TooManyDatagrams,
                _ => LookProbeError.InvalidSampleShape,
            };
            return (null, error, shapeResult.Reason + ": " + shapeResult.Message);
        }

        if (inspection.ServerSourceConnectionId.Length < 8)
            return (null, LookProbeError.ShortServerConnectionId, $"server connection ID is {inspection.ServerSourceConnectionId.Length} bytes; look-site needs at least 8");

        LookServerHelloInfo? hello = inspection.ServerHello;
        if (hello is null)
            return (null, LookProbeError.MissingServerHello, "no complete TLS ServerHello was found in Initial CRYPTO frames");
        if (hello.IsHelloRetryRequest)
            return (null, LookProbeError.HelloRetryRequest, "site answered with HelloRetryRequest");
        if (hello.Group != QuicHybridClientHello.GroupX25519MlKem768 || hello.KeyShareLength != QuicHybridClientHello.HybridServerShareLength)
            return (null, LookProbeError.NotHybridGroup, $"site chose group 0x{hello.Group:x4} with a {hello.KeyShareLength}-byte key share; look=quic needs X25519MLKEM768 (0x11ec) with a {QuicHybridClientHello.HybridServerShareLength}-byte server share");
        if (!LookSiteRules.IsSupportedSuite(hello.Suite))
            return (null, LookProbeError.UnsupportedCipherSuite, $"site chose unsupported TLS 1.3 cipher suite 0x{hello.Suite:x4}");
        if (inspection.HelloCryptoBytes != hello.HelloLength)
            return (null, LookProbeError.HelloCryptoMismatch, $"Initial CRYPTO carries {inspection.HelloCryptoBytes} bytes but ServerHello is {hello.HelloLength} bytes");

        return (new LookFirstFlightShape(inspection.Datagrams), LookProbeError.None, string.Empty);
    }
}
