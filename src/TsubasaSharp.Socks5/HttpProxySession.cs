using System.Net.Sockets;

namespace TsubasaSharp.Socks5;

/// <summary>Handles one HTTP proxy client connection: sequential keep-alive exchanges, CONNECT, and upgraded tunnels.</summary>
internal static class HttpProxySession
{
    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(2);
    private const int MaxInformationalResponses = 32;

    private sealed record ResponseRelayResult(bool Upgraded, bool SelfDelimited, bool ResponseCloses);

    private sealed record ExchangeResult(bool Upgraded, bool SelfDelimited, bool ResponseCloses, bool RequestBodyFullyForwarded);

    internal static async Task HandleAsync(
        ISocks5Connection client,
        Socks5Connector connector,
        CancellationTokenSource setupCts,
        CancellationToken lifetimeToken,
        Action<string> log,
        Socks5Counters? counters,
        int maxHeaderBytes,
        ProxyConnectionTracker? telemetry = null,
        TimeSpan? idleTimeout = null,
        TimeSpan? handshakeTimeout = null)
    {
        TimeSpan idle = idleTimeout ?? DefaultIdleTimeout;
        TimeSpan handshake = handshakeTimeout ?? TimeSpan.FromSeconds(30);
        ISocks5Connection? remote = null;
        byte[]? head = null;
        try
        {
            var clientReader = new HttpBufferedReader(client, idle, lifetimeToken);
            bool isFirstRequest = true;
            while (true)
            {
                HttpHeadRead read;
                try
                {
                    read = await clientReader.ReadHeadAsync(maxHeaderBytes, isFirstRequest ? setupCts.Token : CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!lifetimeToken.IsCancellationRequested && isFirstRequest && setupCts.IsCancellationRequested)
                {
                    telemetry?.Fail("HTTP request head timed out");
                    log("HTTP proxy request head timed out; replying 408.");
                    await Socks5Relay.RejectAsync(client, HttpProxyProtocol.RequestTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                    return;
                }

                switch (read.Status)
                {
                    case HttpHeadReadStatus.Ok:
                        break;
                    case HttpHeadReadStatus.Eof:
                        return;
                    case HttpHeadReadStatus.Timeout:
                        if (read.Head.Length > 0 || isFirstRequest)
                        {
                            telemetry?.Fail("HTTP request head timed out");
                            log("HTTP proxy request head timed out; replying 408.");
                            await Socks5Relay.RejectAsync(client, HttpProxyProtocol.RequestTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                        }

                        return;
                    case HttpHeadReadStatus.TooLarge:
                        telemetry?.Reject("HTTP request head exceeded the size limit");
                        log("HTTP proxy request head exceeded the configured limit; replying 400.");
                        await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadRequestResponse, lifetimeToken).ConfigureAwait(false);
                        return;
                    case HttpHeadReadStatus.Malformed:
                        telemetry?.Reject("HTTP request head was malformed");
                        log("HTTP proxy request head was malformed; replying 400.");
                        await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadRequestResponse, lifetimeToken).ConfigureAwait(false);
                        return;
                    default:
                        return;
                }

                head = read.Head;
                HttpRequestParseStatus parseStatus = HttpProxyProtocol.TryParse(head, out HttpProxyRequest? request);
                if (parseStatus != HttpRequestParseStatus.Ok || request is null)
                {
                    telemetry?.Reject("HTTP request was invalid");
                    log("HTTP proxy request was invalid; replying 400.");
                    await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadRequestResponse, lifetimeToken).ConfigureAwait(false);
                    return;
                }

                telemetry?.SetTarget(request.Target);
                telemetry?.SetProtocol(request.IsConnect ? ProxyConnectionProtocol.HttpConnect : ProxyConnectionProtocol.HttpPlain);

                CancellationTokenSource? connectCts = null;
                try
                {
                    if (!isFirstRequest)
                    {
                        connectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                        connectCts.CancelAfter(handshake);
                    }

                    CancellationToken connectToken = isFirstRequest ? setupCts.Token : connectCts!.Token;
                    try
                    {
                        remote = await connector(request.Target, connectToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException) when ((isFirstRequest && setupCts.IsCancellationRequested) ||
                                                             (!isFirstRequest && connectCts!.IsCancellationRequested))
                    {
                        telemetry?.Fail("HTTP connector timed out");
                        log("HTTP proxy connector timed out; replying 504.");
                        await Socks5Relay.RejectAsync(client, HttpProxyProtocol.GatewayTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex)
                    {
                        bool timeout = ex is SocketException { SocketErrorCode: SocketError.TimedOut } or OperationCanceledException;
                        telemetry?.Fail($"HTTP connector failed ({Socks5Log.DescribeException(ex)})");
                        log($"HTTP proxy connector failed ({Socks5Log.DescribeException(ex)}); replying {(timeout ? 504 : 502)}.");
                        await Socks5Relay.RejectAsync(
                            client,
                            timeout ? HttpProxyProtocol.GatewayTimeoutResponse : HttpProxyProtocol.BadGatewayResponse,
                            lifetimeToken).ConfigureAwait(false);
                        return;
                    }
                }
                finally
                {
                    connectCts?.Dispose();
                }

                if (remote is null)
                {
                    telemetry?.Fail("HTTP connector returned null");
                    log("HTTP proxy connector returned null; replying 502.");
                    await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadGatewayResponse, lifetimeToken).ConfigureAwait(false);
                    return;
                }

                bool firstRequestSetup = isFirstRequest;
                try
                {
                    if (request.IsConnect)
                    {
                        try
                        {
                            CancellationToken replyToken = firstRequestSetup ? setupCts.Token : CancellationToken.None;
                            await HttpProxyIo.WriteAsync(client, HttpProxyProtocol.ConnectionEstablishedResponse, handshake, lifetimeToken, replyToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (OperationCanceledException) when (firstRequestSetup && setupCts.IsCancellationRequested)
                        {
                            telemetry?.Fail("HTTP CONNECT response timed out");
                            log("HTTP proxy CONNECT response timed out.");
                            return;
                        }
                        catch (TimeoutException)
                        {
                            telemetry?.Fail("HTTP CONNECT response timed out");
                            log("HTTP proxy CONNECT response timed out.");
                            return;
                        }
                        catch (Exception ex) when (!lifetimeToken.IsCancellationRequested)
                        {
                            telemetry?.Fail($"HTTP CONNECT response write failed ({Socks5Log.DescribeException(ex)})");
                            log($"HTTP proxy CONNECT response write failed ({Socks5Log.DescribeException(ex)}).");
                            return;
                        }

                        // Setup through CONNECT is complete: the short setup deadline must not expire later tunnel traffic.
                        if (firstRequestSetup)
                        {
                            setupCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        }

                        byte[] clientPrefix = clientReader.DetachBuffered();
                        ISocks5Connection clientTunnel = clientPrefix.Length == 0 ? client : new PrefixedSocks5Connection(client, clientPrefix);
                        await Socks5Relay.RelayAsync(clientTunnel, remote, lifetimeToken, counters, telemetry).ConfigureAwait(false);
                        return;
                    }

                    try
                    {
                        CancellationToken writeToken = firstRequestSetup ? setupCts.Token : CancellationToken.None;
                        await HttpProxyIo.WriteAsync(remote, request.ForwardHead, handshake, lifetimeToken, writeToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException) when (firstRequestSetup && setupCts.IsCancellationRequested)
                    {
                        telemetry?.Fail("HTTP upstream request timed out");
                        log("HTTP proxy upstream did not accept the request in time; replying 504.");
                        await Socks5Relay.RejectAsync(client, HttpProxyProtocol.GatewayTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                        return;
                    }
                    catch (TimeoutException)
                    {
                        telemetry?.Fail("HTTP upstream request timed out");
                        log("HTTP proxy upstream did not accept the request in time; replying 504.");
                        await Socks5Relay.RejectAsync(client, HttpProxyProtocol.GatewayTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex) when (!lifetimeToken.IsCancellationRequested)
                    {
                        telemetry?.Fail($"HTTP upstream request write failed ({Socks5Log.DescribeException(ex)})");
                        log($"HTTP proxy upstream request write failed ({Socks5Log.DescribeException(ex)}); replying 502.");
                        await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadGatewayResponse, lifetimeToken).ConfigureAwait(false);
                        return;
                    }

                    counters?.AddBytesUp(request.ForwardHead.Length);
                    telemetry?.AddBytesUp(request.ForwardHead.Length);

                    // The upstream connection is established and the rewritten head is on the wire.
                    if (firstRequestSetup)
                    {
                        setupCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    }

                    isFirstRequest = false;

                    if (!request.HasRequestBody && !request.IsUpgradeRequested)
                    {
                        try
                        {
                            // No framed request body: half-close upstream so targets that wait for EOF can answer.
                            await HttpProxyIo.CompleteWritesAsync(remote, idle, lifetimeToken, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex) when (!lifetimeToken.IsCancellationRequested)
                        {
                            telemetry?.Fail($"HTTP upstream half-close failed ({Socks5Log.DescribeException(ex)})");
                            log($"HTTP proxy upstream half-close failed ({Socks5Log.DescribeException(ex)}); replying 502.");
                            await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadGatewayResponse, lifetimeToken).ConfigureAwait(false);
                            return;
                        }
                    }

                    var remoteReader = new HttpBufferedReader(remote, idle, lifetimeToken);
                    ExchangeResult result = await ExecuteExchangeAsync(
                        clientReader, client, remote, remoteReader, request, idle, lifetimeToken, maxHeaderBytes, counters, telemetry).ConfigureAwait(false);

                    if (result.Upgraded)
                    {
                        if (!result.RequestBodyFullyForwarded)
                        {
                            telemetry?.Fail("HTTP upgrade completed while the request body was still pending");
                            log("HTTP upgrade completed while the request body was still pending; closing the connection.");
                            return;
                        }

                        byte[] clientPrefix = clientReader.DetachBuffered();
                        byte[] remotePrefix = remoteReader.DetachBuffered();
                        ISocks5Connection clientTunnel = clientPrefix.Length == 0 ? client : new PrefixedSocks5Connection(client, clientPrefix);
                        ISocks5Connection remoteTunnel = remotePrefix.Length == 0 ? remote : new PrefixedSocks5Connection(remote, remotePrefix);
                        await Socks5Relay.RelayAsync(clientTunnel, remoteTunnel, lifetimeToken, counters, telemetry).ConfigureAwait(false);
                        return;
                    }

                    bool keepAlive = request.ClientWantsKeepAlive &&
                                     result.SelfDelimited &&
                                     !result.ResponseCloses &&
                                     result.RequestBodyFullyForwarded;
                    if (!keepAlive)
                    {
                        return;
                    }
                }
                finally
                {
                    if (remote is not null)
                    {
                        try
                        {
                            await remote.DisposeAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            log($"HTTP proxy remote connection disposal failed ({Socks5Log.DescribeException(ex)}).");
                        }

                        remote = null;
                    }

                    if (head is not null)
                    {
                        Array.Clear(head);
                        head = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (setupCts.IsCancellationRequested)
        {
            telemetry?.Fail("HTTP proxy setup timed out");
            log("HTTP proxy setup timed out.");
        }
        catch (EndOfStreamException)
        {
        }
        catch (TimeoutException)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail("HTTP connection timed out");
                log("HTTP proxy connection timed out.");
            }
        }
        catch (InvalidDataException)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail("HTTP response or body framing was invalid");
                log("HTTP proxy response or body framing was invalid.");
            }
        }
        catch (IOException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"HTTP I/O error ({Socks5Log.DescribeException(ex)})");
                log($"HTTP proxy I/O error ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (SocketException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"HTTP socket error ({ex.SocketErrorCode})");
                log($"HTTP proxy socket error ({ex.SocketErrorCode}).");
            }
        }
        catch (ObjectDisposedException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"HTTP connection object was disposed ({Socks5Log.DescribeException(ex)})");
                log($"HTTP proxy connection object was disposed ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (Exception ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"HTTP connection failed ({Socks5Log.DescribeException(ex)})");
                log($"HTTP proxy connection failed ({Socks5Log.DescribeException(ex)}).");
            }
        }
        finally
        {
            telemetry?.Close();
            if (head is not null)
            {
                Array.Clear(head);
            }

            if (remote is not null)
            {
                try
                {
                    await remote.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log($"HTTP proxy remote connection disposal failed ({Socks5Log.DescribeException(ex)}).");
                }
            }
        }
    }

    private static async Task<ExchangeResult> ExecuteExchangeAsync(
        HttpBufferedReader clientReader,
        ISocks5Connection client,
        ISocks5Connection remote,
        HttpBufferedReader remoteReader,
        HttpProxyRequest request,
        TimeSpan idle,
        CancellationToken lifetimeToken,
        int maxHeaderBytes,
        Socks5Counters? counters,
        ProxyConnectionTracker? telemetry)
    {
        using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        CancellationToken exchangeToken = exchangeCts.Token;
        Task? uploadTask = null;
        if (request.HasRequestBody)
        {
            uploadTask = UploadRequestBodyAsync(clientReader, remote, request, idle, lifetimeToken, exchangeToken, counters, telemetry);
        }

        Task<ResponseRelayResult> responseTask = RelayResponseAsync(
            remoteReader, client, request, idle, lifetimeToken, exchangeToken, maxHeaderBytes, counters, telemetry);

        if (uploadTask is null)
        {
            ResponseRelayResult responseOnly = await responseTask.ConfigureAwait(false);
            return new ExchangeResult(responseOnly.Upgraded, responseOnly.SelfDelimited, responseOnly.ResponseCloses, true);
        }

        Task first = await Task.WhenAny(uploadTask, responseTask).ConfigureAwait(false);
        if (ReferenceEquals(first, uploadTask))
        {
            if (!uploadTask.IsCompletedSuccessfully)
            {
                exchangeCts.Cancel();
                await ObserveAsync(responseTask).ConfigureAwait(false);
                await uploadTask.ConfigureAwait(false);
                throw new InvalidOperationException("The request upload task ended without a result.");
            }

            ResponseRelayResult bothSides = await responseTask.ConfigureAwait(false);
            return new ExchangeResult(bothSides.Upgraded, bothSides.SelfDelimited, bothSides.ResponseCloses, true);
        }

        ResponseRelayResult responseResult;
        try
        {
            responseResult = await responseTask.ConfigureAwait(false);
        }
        catch
        {
            exchangeCts.Cancel();
            await ObserveAsync(uploadTask).ConfigureAwait(false);
            throw;
        }

        bool uploadCompleted = uploadTask.IsCompletedSuccessfully;
        if (!uploadCompleted)
        {
            exchangeCts.Cancel();
            await ObserveAsync(uploadTask).ConfigureAwait(false);
        }

        return new ExchangeResult(responseResult.Upgraded, responseResult.SelfDelimited, responseResult.ResponseCloses, uploadCompleted);
    }

    private static async Task UploadRequestBodyAsync(
        HttpBufferedReader clientReader,
        ISocks5Connection remote,
        HttpProxyRequest request,
        TimeSpan idle,
        CancellationToken lifetimeToken,
        CancellationToken ct,
        Socks5Counters? counters,
        ProxyConnectionTracker? telemetry)
    {
        void CountUploaded(int bytes)
        {
            counters?.AddBytesUp(bytes);
            telemetry?.AddBytesUp(bytes);
        }

        if (request.RequestBodyFraming == HttpBodyFraming.ContentLength)
        {
            await clientReader.CopyExactAsync(request.ContentLength, remote, idle, lifetimeToken, ct, CountUploaded).ConfigureAwait(false);
        }
        else if (request.RequestBodyFraming == HttpBodyFraming.Chunked)
        {
            await clientReader.CopyChunkedAsync(remote, idle, lifetimeToken, ct, CountUploaded).ConfigureAwait(false);
        }
        else
        {
            return;
        }

        if (!request.IsUpgradeRequested)
        {
            await HttpProxyIo.CompleteWritesAsync(remote, idle, lifetimeToken, ct).ConfigureAwait(false);
        }
    }

    private static async Task<ResponseRelayResult> RelayResponseAsync(
        HttpBufferedReader remoteReader,
        ISocks5Connection client,
        HttpProxyRequest request,
        TimeSpan idle,
        CancellationToken lifetimeToken,
        CancellationToken ct,
        int maxHeaderBytes,
        Socks5Counters? counters,
        ProxyConnectionTracker? telemetry)
    {
        int informationalCount = 0;
        while (true)
        {
            HttpHeadRead read = await remoteReader.ReadHeadAsync(maxHeaderBytes, ct).ConfigureAwait(false);
            switch (read.Status)
            {
                case HttpHeadReadStatus.Ok:
                    break;
                case HttpHeadReadStatus.Eof:
                    throw new EndOfStreamException("The upstream closed before sending an HTTP response head.");
                case HttpHeadReadStatus.TooLarge:
                case HttpHeadReadStatus.Malformed:
                    throw new InvalidDataException("The upstream HTTP response head was malformed or too large.");
                case HttpHeadReadStatus.Timeout:
                    throw new TimeoutException("The upstream HTTP response head was idle beyond the configured limit.");
                default:
                    throw new IOException("The upstream response could not be read.");
            }

            byte[] responseHead = read.Head;
            if (!HttpProxyProtocol.TryParseResponse(responseHead, out HttpResponseHead? response) || response is null)
            {
                throw new InvalidDataException("The upstream HTTP response head was invalid.");
            }

            if (response.IsUpgrade)
            {
                if (!request.IsUpgradeRequested)
                {
                    throw new InvalidDataException("The upstream sent an unsolicited HTTP protocol upgrade.");
                }

                await WriteDownstreamAsync(client, responseHead, idle, lifetimeToken, ct, counters, telemetry).ConfigureAwait(false);
                return new ResponseRelayResult(true, false, false);
            }

            if (response.IsInformational)
            {
                informationalCount++;
                if (informationalCount > MaxInformationalResponses)
                {
                    throw new InvalidDataException("The upstream sent too many informational responses.");
                }

                await WriteDownstreamAsync(client, responseHead, idle, lifetimeToken, ct, counters, telemetry).ConfigureAwait(false);
                continue;
            }

            await WriteDownstreamAsync(client, responseHead, idle, lifetimeToken, ct, counters, telemetry).ConfigureAwait(false);

            HttpBodyFraming framing = request.Method == "HEAD" && response.BodyFraming != HttpBodyFraming.None
                ? HttpBodyFraming.None
                : response.BodyFraming;

            switch (framing)
            {
                case HttpBodyFraming.None:
                    return new ResponseRelayResult(false, true, response.RequestedClose);
                case HttpBodyFraming.ContentLength:
                    await remoteReader.CopyExactAsync(
                        response.ContentLength,
                        client,
                        idle,
                        lifetimeToken,
                        ct,
                        bytes => CountDownloaded(bytes, counters, telemetry)).ConfigureAwait(false);
                    return new ResponseRelayResult(false, true, response.RequestedClose);
                case HttpBodyFraming.Chunked:
                    await remoteReader.CopyChunkedAsync(
                        client,
                        idle,
                        lifetimeToken,
                        ct,
                        bytes => CountDownloaded(bytes, counters, telemetry)).ConfigureAwait(false);
                    return new ResponseRelayResult(false, true, response.RequestedClose);
                case HttpBodyFraming.CloseDelimited:
                    await remoteReader.CopyToEofAsync(
                        client,
                        idle,
                        lifetimeToken,
                        ct,
                        bytes => CountDownloaded(bytes, counters, telemetry)).ConfigureAwait(false);
                    return new ResponseRelayResult(false, false, true);
                default:
                    throw new InvalidDataException("The upstream HTTP response framing is unsupported.");
            }
        }
    }

    private static async ValueTask WriteDownstreamAsync(
        ISocks5Connection client,
        ReadOnlyMemory<byte> data,
        TimeSpan idle,
        CancellationToken lifetimeToken,
        CancellationToken ct,
        Socks5Counters? counters,
        ProxyConnectionTracker? telemetry)
    {
        await HttpProxyIo.WriteAsync(client, data, idle, lifetimeToken, ct).ConfigureAwait(false);
        counters?.AddBytesDown(data.Length);
        telemetry?.AddBytesDown(data.Length);
    }

    private static void CountDownloaded(int bytes, Socks5Counters? counters, ProxyConnectionTracker? telemetry)
    {
        counters?.AddBytesDown(bytes);
        telemetry?.AddBytesDown(bytes);
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // The caller is already canceling or closing this exchange; the other side's error is not actionable.
        }
    }
}
