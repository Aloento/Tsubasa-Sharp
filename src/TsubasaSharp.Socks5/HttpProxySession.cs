using System.Net.Sockets;

namespace TsubasaSharp.Socks5;

/// <summary>Handles one HTTP proxy client connection: parse, rewrite, connect via the shared connector, then relay.</summary>
internal static class HttpProxySession
{
    internal static async Task HandleAsync(
        ISocks5Connection client,
        Socks5Connector connector,
        CancellationTokenSource setupCts,
        CancellationToken lifetimeToken,
        Action<string> log,
        Socks5Counters? counters,
        int maxHeaderBytes)
    {
        ISocks5Connection? remote = null;
        byte[]? head = null;
        byte[]? remainder = null;
        try
        {
            HttpHeadRead read;
            try
            {
                read = await HttpProxyProtocol.ReadHeadAsync(client, maxHeaderBytes, setupCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!lifetimeToken.IsCancellationRequested && setupCts.IsCancellationRequested)
            {
                log("HTTP proxy request head timed out; replying 408.");
                await Socks5Relay.RejectAsync(client, HttpProxyProtocol.RequestTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                return;
            }

            switch (read.Status)
            {
                case HttpHeadReadStatus.Eof:
                    return;
                case HttpHeadReadStatus.TooLarge:
                    log("HTTP proxy request head exceeded the configured limit; replying 400.");
                    await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadRequestResponse, lifetimeToken).ConfigureAwait(false);
                    return;
                case HttpHeadReadStatus.Malformed:
                    log("HTTP proxy request head was malformed; replying 400.");
                    await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadRequestResponse, lifetimeToken).ConfigureAwait(false);
                    return;
                case HttpHeadReadStatus.Ok:
                    break;
                default:
                    return;
            }

            head = read.Head;
            remainder = read.Remainder;

            HttpRequestParseStatus parseStatus = HttpProxyProtocol.TryParse(head, out HttpProxyRequest? request);
            if (parseStatus == HttpRequestParseStatus.MethodNotAllowed)
            {
                log("HTTP proxy method is not supported; replying 405.");
                await Socks5Relay.RejectAsync(client, HttpProxyProtocol.MethodNotAllowedResponse, lifetimeToken).ConfigureAwait(false);
                return;
            }

            if (parseStatus != HttpRequestParseStatus.Ok || request is null)
            {
                log("HTTP proxy request was invalid; replying 400.");
                await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadRequestResponse, lifetimeToken).ConfigureAwait(false);
                return;
            }

            Socks5Target target = request.Target;
            try
            {
                remote = await connector(target, setupCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (setupCts.IsCancellationRequested)
            {
                log("HTTP proxy connector timed out; replying 504.");
                await Socks5Relay.RejectAsync(client, HttpProxyProtocol.GatewayTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                bool timeout = ex is SocketException { SocketErrorCode: SocketError.TimedOut } or OperationCanceledException;
                log($"HTTP proxy connector failed ({Socks5Log.DescribeException(ex)}); replying {(timeout ? 504 : 502)}.");
                await Socks5Relay.RejectAsync(
                    client,
                    timeout ? HttpProxyProtocol.GatewayTimeoutResponse : HttpProxyProtocol.BadGatewayResponse,
                    lifetimeToken).ConfigureAwait(false);
                return;
            }

            if (remote is null)
            {
                log("HTTP proxy connector returned null; replying 502.");
                await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadGatewayResponse, lifetimeToken).ConfigureAwait(false);
                return;
            }

            if (request.IsConnect)
            {
                await client.WriteAsync(HttpProxyProtocol.ConnectionEstablishedResponse, setupCts.Token).ConfigureAwait(false);

                // Setup through CONNECT is complete: the short setup deadline must not expire later tunnel traffic.
                setupCts.CancelAfter(Timeout.InfiniteTimeSpan);

                if (remainder.Length > 0)
                {
                    await remote.WriteAsync(remainder, lifetimeToken).ConfigureAwait(false);
                    counters?.AddBytesUp(remainder.Length);
                }

                await Socks5Relay.RelayAsync(client, remote, lifetimeToken, counters).ConfigureAwait(false);
                return;
            }

            byte[] forwardHead = request.ForwardHead;
            try
            {
                await remote.WriteAsync(forwardHead, setupCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (setupCts.IsCancellationRequested)
            {
                log("HTTP proxy upstream did not accept the request in time; replying 504.");
                await Socks5Relay.RejectAsync(client, HttpProxyProtocol.GatewayTimeoutResponse, lifetimeToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!lifetimeToken.IsCancellationRequested)
            {
                log($"HTTP proxy upstream request write failed ({Socks5Log.DescribeException(ex)}); replying 502.");
                await Socks5Relay.RejectAsync(client, HttpProxyProtocol.BadGatewayResponse, lifetimeToken).ConfigureAwait(false);
                return;
            }

            counters?.AddBytesUp(forwardHead.Length);

            // The upstream connection is established and the rewritten head is on the wire.
            setupCts.CancelAfter(Timeout.InfiniteTimeSpan);
            if (!request.HasRequestBody)
            {
                // There is no framed request body: half-close upstream so the target can start responding immediately
                // (and so targets that read the request until EOF still answer).
                await remote.CompleteWritesAsync(lifetimeToken).ConfigureAwait(false);
                await Socks5Relay.RelayResponseOnlyAsync(remote, client, lifetimeToken, counters).ConfigureAwait(false);
                return;
            }

            await Socks5Relay.RelayRequestResponseAsync(client, remote, remainder, lifetimeToken, counters).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (setupCts.IsCancellationRequested)
        {
            log("HTTP proxy setup timed out.");
        }
        catch (EndOfStreamException)
        {
        }
        catch (IOException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"HTTP proxy I/O error ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (SocketException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"HTTP proxy socket error ({ex.SocketErrorCode}).");
            }
        }
        catch (ObjectDisposedException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"HTTP proxy connection object was disposed ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (Exception ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"HTTP proxy connection failed ({Socks5Log.DescribeException(ex)}).");
            }
        }
        finally
        {
            if (head is not null)
            {
                Array.Clear(head);
            }

            if (remainder is not null)
            {
                Array.Clear(remainder);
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
}
