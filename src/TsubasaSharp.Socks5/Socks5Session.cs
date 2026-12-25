using System.Buffers;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5;

/// <summary>Runs the SOCKS5 greeting, CONNECT request, connector call, and relay for one accepted client.</summary>
internal static class Socks5Session
{
    internal static async Task HandleAsync(
        ISocks5Connection client,
        Socks5Connector connector,
        CancellationTokenSource setupCts,
        CancellationToken lifetimeToken,
        Action<string> log,
        Socks5Counters? counters)
    {
        CancellationToken setupToken = setupCts.Token;
        ISocks5Connection? remote = null;
        try
        {
            GreetingResult greeting = await Socks5Protocol.ReadGreetingAsync(client, setupToken).ConfigureAwait(false);
            if (greeting == GreetingResult.Malformed)
            {
                return;
            }

            if (greeting == GreetingResult.NoAcceptableMethods)
            {
                await Socks5Relay.RejectAsync(client, Socks5Protocol.GreetingNoAcceptableMethods, lifetimeToken).ConfigureAwait(false);
                return;
            }

            await client.WriteAsync(Socks5Protocol.GreetingAccepted, setupToken).ConfigureAwait(false);

            Socks5Request request = await Socks5Protocol.ReadRequestAsync(client, setupToken).ConfigureAwait(false);
            switch (request.Result)
            {
                case RequestReadResult.Malformed:
                    return;
                case RequestReadResult.InvalidAddressType:
                    await Socks5Relay.RejectAsync(client, Socks5Protocol.CreateReply(Socks5Protocol.ReplyAddressTypeNotSupported), lifetimeToken).ConfigureAwait(false);
                    return;
                case RequestReadResult.InvalidTarget:
                    await Socks5Relay.RejectAsync(client, Socks5Protocol.CreateReply(Socks5Protocol.ReplyGeneralFailure), lifetimeToken).ConfigureAwait(false);
                    return;
                case RequestReadResult.Parsed:
                    break;
                default:
                    return;
            }

            if (request.Command != Socks5Protocol.CommandConnect)
            {
                await Socks5Relay.RejectAsync(client, Socks5Protocol.CreateReply(Socks5Protocol.ReplyCommandNotSupported), lifetimeToken).ConfigureAwait(false);
                return;
            }

            Socks5Target target = request.Target!;
            if (target.Port == 0)
            {
                await Socks5Relay.RejectAsync(client, Socks5Protocol.CreateReply(Socks5Protocol.ReplyGeneralFailure), lifetimeToken).ConfigureAwait(false);
                return;
            }

            try
            {
                remote = await connector(target, setupToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested || setupToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                byte replyCode = Socks5Protocol.MapConnectorException(ex);
                log($"SOCKS5 connector failed ({Socks5Log.DescribeException(ex)}); replying 0x{replyCode:X2}.");
                await Socks5Relay.RejectAsync(client, Socks5Protocol.CreateReply(replyCode), lifetimeToken).ConfigureAwait(false);
                return;
            }

            if (remote is null)
            {
                log("SOCKS5 connector returned null; replying general failure.");
                await Socks5Relay.RejectAsync(client, Socks5Protocol.CreateReply(Socks5Protocol.ReplyGeneralFailure), lifetimeToken).ConfigureAwait(false);
                return;
            }

            await client.WriteAsync(Socks5Protocol.CreateReply(Socks5Protocol.ReplySucceeded), setupToken).ConfigureAwait(false);

            // Setup, including connector setup, is complete: do not let the short setup deadline expire later relays.
            setupCts.CancelAfter(Timeout.InfiniteTimeSpan);
            await Socks5Relay.RelayAsync(client, remote, lifetimeToken, counters).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (setupCts.IsCancellationRequested)
        {
            log("SOCKS5 setup timed out.");
        }
        catch (EndOfStreamException)
        {
        }
        catch (IOException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"SOCKS5 I/O error ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (SocketException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"SOCKS5 socket error ({ex.SocketErrorCode}).");
            }
        }
        catch (ObjectDisposedException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"SOCKS5 connection object was disposed ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (Exception ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                log($"SOCKS5 connection failed ({Socks5Log.DescribeException(ex)}).");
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
                    log($"SOCKS5 remote connection disposal failed ({Socks5Log.DescribeException(ex)}).");
                }
            }
        }
    }
}

/// <summary>Shared byte pumps and rejection draining for SOCKS5 and HTTP proxy sessions.</summary>
internal static class Socks5Relay
{
    internal const int PumpBufferSize = 16 * 1024;
    private static readonly TimeSpan RejectionDrainTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Relays until both directions reach EOF, propagating half-close in each direction.</summary>
    internal static async Task RelayAsync(
        ISocks5Connection client,
        ISocks5Connection remote,
        CancellationToken lifetimeToken,
        Socks5Counters? counters)
    {
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        CancellationToken ct = abortCts.Token;
        byte[] clientBuffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        byte[] remoteBuffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        try
        {
            // bytesUp counts what was read from the local client after the proxy handshake;
            // bytesDown counts what was successfully written back to that client socket.
            Task clientToRemote = PumpAsync(client, remote, clientBuffer, abortCts, ct, counters, isClientSource: true, isClientDestination: false);
            Task remoteToClient = PumpAsync(remote, client, remoteBuffer, abortCts, ct, counters, isClientSource: false, isClientDestination: true);
            await Task.WhenAll(clientToRemote, remoteToClient).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(clientBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(remoteBuffer, clearArray: true);
        }
    }

    /// <summary>Relays an upstream response body/head to the client until the upstream closes; used for bodyless HTTP requests.</summary>
    internal static async Task RelayResponseOnlyAsync(
        ISocks5Connection remote,
        ISocks5Connection client,
        CancellationToken lifetimeToken,
        Socks5Counters? counters)
    {
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        byte[] remoteBuffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        try
        {
            await PumpAsync(remote, client, remoteBuffer, abortCts, abortCts.Token, counters, isClientSource: false, isClientDestination: true).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(remoteBuffer, clearArray: true);
        }
    }

    /// <summary>
    /// Relays a one-shot HTTP exchange after the rewritten request head has been written upstream.
    /// The upstream closes after the response (the proxy sends Connection: close), so when the upstream-to-client
    /// pump ends the remaining client upload is aborted instead of waiting for the client to close.
    /// </summary>
    internal static async Task RelayRequestResponseAsync(
        ISocks5Connection client,
        ISocks5Connection remote,
        ReadOnlyMemory<byte> initialClientBytes,
        CancellationToken lifetimeToken,
        Socks5Counters? counters)
    {
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        CancellationToken ct = abortCts.Token;
        byte[] clientBuffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        byte[] remoteBuffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        try
        {
            if (!initialClientBytes.IsEmpty)
            {
                await remote.WriteAsync(initialClientBytes, ct).ConfigureAwait(false);
                counters?.AddBytesUp(initialClientBytes.Length);
            }

            Task clientToRemote = PumpAsync(client, remote, clientBuffer, abortCts, ct, counters, isClientSource: true, isClientDestination: false);
            Task remoteToClient = PumpAsync(remote, client, remoteBuffer, abortCts, ct, counters, isClientSource: false, isClientDestination: true);
            Task first = await Task.WhenAny(clientToRemote, remoteToClient).ConfigureAwait(false);
            if (first == remoteToClient)
            {
                // The response ended (upstream EOF or failure): stop waiting for the client to half-close.
                abortCts.Cancel();
                try
                {
                    await clientToRemote.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!lifetimeToken.IsCancellationRequested)
                {
                }
                catch (IOException) when (!lifetimeToken.IsCancellationRequested)
                {
                }
                catch (SocketException) when (!lifetimeToken.IsCancellationRequested)
                {
                }
                catch (ObjectDisposedException) when (!lifetimeToken.IsCancellationRequested)
                {
                }

                await remoteToClient.ConfigureAwait(false);
                return;
            }

            try
            {
                await clientToRemote.ConfigureAwait(false);
            }
            catch
            {
                // Observe the cancelled upstream pump before surfacing the client-side failure.
                try
                {
                    await remoteToClient.ConfigureAwait(false);
                }
                catch
                {
                }

                throw;
            }

            await remoteToClient.ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(clientBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(remoteBuffer, clearArray: true);
        }
    }

    private static async Task PumpAsync(
        ISocks5Connection source,
        ISocks5Connection destination,
        byte[] buffer,
        CancellationTokenSource abortCts,
        CancellationToken ct,
        Socks5Counters? counters,
        bool isClientSource,
        bool isClientDestination)
    {
        try
        {
            Memory<byte> readBuffer = buffer.AsMemory(0, PumpBufferSize);
            while (true)
            {
                int read = await source.ReadAsync(readBuffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    await destination.CompleteWritesAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (read < 0 || read > PumpBufferSize)
                {
                    throw new IOException("The proxy connection returned an invalid byte count.");
                }

                if (isClientSource)
                {
                    counters?.AddBytesUp(read);
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                if (isClientDestination)
                {
                    counters?.AddBytesDown(read);
                }
            }
        }
        catch
        {
            try
            {
                abortCts.Cancel();
            }
            catch (AggregateException)
            {
            }

            throw;
        }
    }

    /// <summary>Writes a final proxy response and briefly drains unread client bytes so the peer can read it.</summary>
    internal static async Task RejectAsync(ISocks5Connection client, ReadOnlyMemory<byte> response, CancellationToken lifetimeToken)
    {
        using var rejectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        rejectCts.CancelAfter(RejectionDrainTimeout);
        CancellationToken ct = rejectCts.Token;
        try
        {
            await client.WriteAsync(response, ct).ConfigureAwait(false);
            await client.CompleteWritesAsync(ct).ConfigureAwait(false);

            // Consume any unparsed tail so closing does not reset the client before it can read the rejection.
            var drain = new byte[256];
            while (await client.ReadAsync(drain, ct).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

/// <summary>Formats exceptions for logs without ever including messages, targets, or payload data.</summary>
internal static class Socks5Log
{
    internal static string DescribeException(Exception exception) => exception switch
    {
        SocketException socketException => $"{nameof(SocketException)}.{socketException.SocketErrorCode}",
        _ => exception.GetType().Name,
    };
}
