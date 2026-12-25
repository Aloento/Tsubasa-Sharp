using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;

namespace TsubasaSharp.TcpStack.Tests;

public sealed class FlowTests
{
    [Fact]
    public async Task Handler_ReceivesDestinationSourceClientStreamAndFlowId()
    {
        TaskCompletionSource<TcpFlowContext> contextSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] response = Encoding.UTF8.GetBytes("ok");
        DelegateHandler handler = new((context, _) =>
        {
            contextSource.TrySetResult(context);
            return ValueTask.FromResult<Stream>(new MemoryStream(response, writable: false));
        });
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        DuplexStreamPair pair = DuplexStreamPair.Create();
        FakeTcpClient client = new(pair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);

        TcpFlowContext context = await contextSource.Task.WithTimeout("the handler to be invoked");

        Assert.Equal(1, context.FlowId);
        Assert.Equal(TestEndpoints.Destination, context.Destination);
        Assert.Equal(TestEndpoints.Source, context.Source);
        Assert.Same(client.Stream, context.ClientStream);
        Assert.False(context.CancellationToken.IsCancellationRequested);
        await pair.B.CompleteWritingAsync();
        byte[] received = await TestIo.ReadToEndAsync(pair.B).WithTimeout("the response and EOF at the client");
        Assert.Equal(response, received);
        await client.Disposed.WithTimeout("client disposal after flow completion");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the flow to complete");

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.AcceptedConnections);
        Assert.Equal(0, stats.FailedConnections);
        Assert.Equal(0, stats.RejectedConnections);
        Assert.Equal(0, stats.HandlerExceptions);
        Assert.Equal(0, stats.HandlerTimeouts);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(0, stats.BytesClientToUpstream);
        Assert.Equal(response.Length, stats.BytesUpstreamToClient);
        Assert.Equal(1, client.DisposeAsyncCalls);
    }

    [Fact]
    public async Task MemoryStreamUpstream_RelaysResponseAndCompletesOnClientHalfClose()
    {
        byte[] response = Encoding.UTF8.GetBytes("response from a MemoryStream upstream");
        DelegateHandler handler = new(static (_, _) =>
            ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("response from a MemoryStream upstream"), writable: false)));
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        DuplexStreamPair pair = DuplexStreamPair.Create();
        FakeTcpClient client = new(pair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);

        await pair.B.CompleteWritingAsync();
        byte[] received = await TestIo.ReadToEndAsync(pair.B).WithTimeout("the MemoryStream response and EOF at the client");

        Assert.Equal(response, received);
        await client.Disposed.WithTimeout("client disposal after the upstream reached EOF");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the MemoryStream-backed flow to complete");
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.CompletedConnections);
        Assert.Equal(0, stats.FailedConnections);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(response.Length, stats.BytesUpstreamToClient);
        Assert.Equal(0, stats.BytesClientToUpstream);
        Assert.Equal(1, client.DisposeAsyncCalls);
    }

    [Fact]
    public async Task UpstreamWithoutHalfClose_ClosesWholeClientAfterResponseIsDelivered()
    {
        byte[] response = Encoding.UTF8.GetBytes("server-response-before-close");
        DuplexStreamPair pair = DuplexStreamPair.Create();
        NonHalfCloseableStream wrappedClient = new(pair.A);
        DelegateHandler handler = new((_, _) =>
            ValueTask.FromResult<Stream>(new MemoryStream(response, writable: false)));
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        FakeTcpClient client = new(wrappedClient, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);

        byte[] received = await TestIo.ReadToEndAsync(pair.B).WithTimeout("the response and EOF after the fallback close");

        Assert.Equal(response, received);
        await client.Disposed.WithTimeout("client disposal after upstream EOF without a half-close API");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the no-half-close flow to complete");
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.CompletedConnections);
        Assert.Equal(0, stats.FailedConnections);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(response.Length, stats.BytesUpstreamToClient);
        Assert.Equal(0, stats.BytesClientToUpstream);
        Assert.Equal(1, client.DisposeAsyncCalls);
        Assert.False(harness.Listener.Exited.IsCompleted);
    }

    [Fact]
    public async Task ClientHalfClose_PropagatesUpstreamEof_AndResponseStillReturns()
    {
        byte[] request = Encoding.UTF8.GetBytes("GET /half-close HTTP/1.1\r\nHost: test\r\n\r\n");
        byte[] response = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        DuplexStreamPair clientPair = DuplexStreamPair.Create();
        DuplexStreamPair upstreamPair = DuplexStreamPair.Create();
        TaskCompletionSource handlerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DelegateHandler handler = new((_, _) =>
        {
            handlerEntered.TrySetResult();
            return ValueTask.FromResult<Stream>(upstreamPair.A);
        });
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        FakeTcpClient client = new(clientPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);
        await handlerEntered.Task.WithTimeout("the handler to be entered");

        await clientPair.B.WriteAsync(request.AsMemory());
        await clientPair.B.CompleteWritingAsync();
        byte[] receivedUpstream = await TestIo.ReadToEndAsync(upstreamPair.B)
            .WithTimeout("the request and EOF at the upstream server");
        Assert.Equal(request, receivedUpstream);

        await upstreamPair.B.WriteAsync(response.AsMemory());
        await upstreamPair.B.CompleteWritingAsync();
        byte[] receivedClient = await TestIo.ReadToEndAsync(clientPair.B)
            .WithTimeout("the response and EOF at the client");

        Assert.Equal(response, receivedClient);
        await client.Disposed.WithTimeout("flow completion after both half-closes");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the half-closed flow to complete");
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.CompletedConnections);
        Assert.Equal(0, stats.FailedConnections);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(request.Length, stats.BytesClientToUpstream);
        Assert.Equal(response.Length, stats.BytesUpstreamToClient);
        Assert.Equal(1, client.DisposeAsyncCalls);
    }

    [Fact]
    public async Task UpstreamHalfClose_HalfClosesClientWriteSide_AndClientCanStillSend()
    {
        byte[] greeting = Encoding.UTF8.GetBytes("server says hi");
        byte[] lateRequest = Encoding.UTF8.GetBytes("late-request-after-server-fin");
        DuplexStreamPair clientPair = DuplexStreamPair.Create();
        DuplexStreamPair upstreamPair = DuplexStreamPair.Create();
        TaskCompletionSource handlerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DelegateHandler handler = new((_, _) =>
        {
            handlerEntered.TrySetResult();
            return ValueTask.FromResult<Stream>(upstreamPair.A);
        });
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        FakeTcpClient client = new(clientPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);
        await handlerEntered.Task.WithTimeout("the handler to be entered");

        await upstreamPair.B.WriteAsync(greeting.AsMemory());
        await upstreamPair.B.CompleteWritingAsync();
        byte[] greetingAtClient = await TestIo.ReadToEndAsync(clientPair.B)
            .WithTimeout("the greeting and EOF from the upstream half-close");
        Assert.Equal(greeting, greetingAtClient);

        await clientPair.B.WriteAsync(lateRequest.AsMemory());
        await clientPair.B.CompleteWritingAsync();
        byte[] lateAtUpstream = await TestIo.ReadToEndAsync(upstreamPair.B)
            .WithTimeout("the late request and EOF at the upstream server");
        Assert.Equal(lateRequest, lateAtUpstream);

        await client.Disposed.WithTimeout("flow completion after the client's late half-close");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the upstream-half-closed flow to complete");
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.CompletedConnections);
        Assert.Equal(0, stats.FailedConnections);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(lateRequest.Length, stats.BytesClientToUpstream);
        Assert.Equal(greeting.Length, stats.BytesUpstreamToClient);
        Assert.Equal(1, client.DisposeAsyncCalls);
    }

    [Fact]
    public async Task BidirectionalRelay_PreservesLargePayloadsAndCountsBytes()
    {
        byte[] clientToUpstream = new byte[128 * 1024 + 37];
        byte[] upstreamToClient = new byte[96 * 1024 + 11];
        new Random(12345).NextBytes(clientToUpstream);
        new Random(54321).NextBytes(upstreamToClient);
        DuplexStreamPair clientPair = DuplexStreamPair.Create();
        DuplexStreamPair upstreamPair = DuplexStreamPair.Create();
        TaskCompletionSource handlerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DelegateHandler handler = new((_, _) =>
        {
            handlerEntered.TrySetResult();
            return ValueTask.FromResult<Stream>(upstreamPair.A);
        });
        await using AdapterHarness harness = await AdapterHarness.StartAsync(
            handler,
            options: new VpnHoodTcpTerminatorOptions { RelayBufferSize = 1024 });
        FakeTcpClient client = new(clientPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);
        await handlerEntered.Task.WithTimeout("the handler to be entered");

        Task writeClient = TestIo.WriteAndCompleteAsync(clientPair.B, clientToUpstream, 1536);
        Task writeUpstream = TestIo.WriteAndCompleteAsync(upstreamPair.B, upstreamToClient, 1024);
        Task<byte[]> readUpstream = TestIo.ReadToEndAsync(upstreamPair.B);
        Task<byte[]> readClient = TestIo.ReadToEndAsync(clientPair.B);
        await Task.WhenAll(writeClient, writeUpstream, readUpstream, readClient)
            .WithTimeout("simultaneous large bidirectional relay");

        Assert.Equal(clientToUpstream, await readUpstream);
        Assert.Equal(upstreamToClient, await readClient);
        await client.Disposed.WithTimeout("client disposal after the large relay completed");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the large relay to complete");
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.CompletedConnections);
        Assert.Equal(0, stats.FailedConnections);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(clientToUpstream.Length, stats.BytesClientToUpstream);
        Assert.Equal(upstreamToClient.Length, stats.BytesUpstreamToClient);
        Assert.Equal(1, client.DisposeAsyncCalls);
    }

    [Fact]
    public async Task HandlerException_ClosesOnlyThatFlow_AndAcceptLoopContinues()
    {
        int calls = 0;
        byte[] response = Encoding.UTF8.GetBytes("second-flow-ok");
        DelegateHandler handler = new((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("handler failure for the first flow");
            }

            return ValueTask.FromResult<Stream>(new MemoryStream(response, writable: false));
        });
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        DuplexStreamPair firstPair = DuplexStreamPair.Create();
        FakeTcpClient first = new(firstPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(first);

        await first.Disposed.WithTimeout("the failed flow's client to be closed");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().FailedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the failed flow to be counted");
        Assert.Equal(1, first.DisposeAsyncCalls);
        Assert.False(harness.Listener.Exited.IsCompleted);

        DuplexStreamPair secondPair = DuplexStreamPair.Create();
        FakeTcpClient second = new(secondPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(second);
        await secondPair.B.CompleteWritingAsync();
        byte[] secondResponse = await TestIo.ReadToEndAsync(secondPair.B)
            .WithTimeout("the second flow to be handled after the first handler failure");
        Assert.Equal(response, secondResponse);
        await second.Disposed.WithTimeout("the second flow's client to be closed");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1,
            "the second flow to complete");

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(2, stats.AcceptedConnections);
        Assert.Equal(0, stats.ActiveConnections);
        Assert.Equal(1, stats.FailedConnections);
        Assert.Equal(1, stats.CompletedConnections);
        Assert.Equal(0, stats.RejectedConnections);
        Assert.Equal(1, stats.HandlerExceptions);
        Assert.Equal(0, stats.HandlerTimeouts);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(2, calls);
        Assert.Equal(0, stats.AcceptLoopErrors);
    }

    [Fact]
    public async Task HandlerReturningNull_FailsOnlyThatFlowAndCountsHandlerException()
    {
        DelegateHandler handler = new(static (_, _) => ValueTask.FromResult<Stream>(null!));
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        DuplexStreamPair pair = DuplexStreamPair.Create();
        FakeTcpClient client = new(pair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);

        await client.Disposed.WithTimeout("the null-returning handler's flow to be closed");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().FailedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the null-returning flow to be counted");

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.HandlerExceptions);
        Assert.Equal(1, stats.FailedConnections);
        Assert.Equal(0, stats.CompletedConnections);
        Assert.Equal(1, stats.AcceptedConnections);
        Assert.Equal(1, client.DisposeAsyncCalls);
        Assert.False(harness.Listener.Exited.IsCompleted);
    }

    [Fact]
    public async Task HandlerReturningTheClientStream_IsRejectedAndClientDisposedOnce()
    {
        DelegateHandler handler = new(static (context, _) => ValueTask.FromResult(context.ClientStream));
        await using AdapterHarness harness = await AdapterHarness.StartAsync(handler);
        DuplexStreamPair pair = DuplexStreamPair.Create();
        FakeTcpClient client = new(pair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(client);

        await client.Disposed.WithTimeout("the flow returning its own client stream to be closed");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().FailedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the invalid handler result to be counted");
        byte[] scratch = new byte[1];
        int read = await pair.B.ReadAsync(scratch.AsMemory()).AsTask().WithTimeout("client stream EOF");
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();

        Assert.Equal(0, read);
        Assert.Equal(1, stats.HandlerExceptions);
        Assert.Equal(1, stats.FailedConnections);
        Assert.Equal(0, stats.CompletedConnections);
        Assert.Equal(1, client.DisposeAsyncCalls);
        Assert.False(harness.Listener.Exited.IsCompleted);
    }

    [Fact]
    public async Task HandlerTimeout_ClosesSlowFlow_AndNextFlowSucceeds()
    {
        int calls = 0;
        TaskCompletionSource handlerTokenCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] response = Encoding.UTF8.GetBytes("after-timeout");
        DelegateHandler handler = new((context, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return WaitForCancellationAsync(context.CancellationToken, handlerTokenCanceled);
            }

            return ValueTask.FromResult<Stream>(new MemoryStream(response, writable: false));
        });
        await using AdapterHarness harness = await AdapterHarness.StartAsync(
            handler,
            options: new VpnHoodTcpTerminatorOptions { HandlerTimeout = TimeSpan.FromMilliseconds(100) });
        DuplexStreamPair slowPair = DuplexStreamPair.Create();
        FakeTcpClient slow = new(slowPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(slow);

        await slow.Disposed.WithTimeout("the slow handler's flow to be closed after its timeout");
        await handlerTokenCanceled.Task.WithTimeout("the timed-out handler's cancellation token to fire");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().FailedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the timed-out flow to be counted");
        Assert.True(slow.DisposeAsyncCalls == 1);
        Assert.False(harness.Listener.Exited.IsCompleted);

        DuplexStreamPair nextPair = DuplexStreamPair.Create();
        FakeTcpClient next = new(nextPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(next);
        await nextPair.B.CompleteWritingAsync();
        byte[] received = await TestIo.ReadToEndAsync(nextPair.B)
            .WithTimeout("the flow after the handler timeout to succeed");
        Assert.Equal(response, received);
        await next.Disposed.WithTimeout("the next flow's client to be closed");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1,
            "the flow after the handler timeout to complete");

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(2, stats.AcceptedConnections);
        Assert.Equal(0, stats.ActiveConnections);
        Assert.Equal(1, stats.FailedConnections);
        Assert.Equal(1, stats.CompletedConnections);
        Assert.Equal(0, stats.RejectedConnections);
        Assert.Equal(1, stats.HandlerTimeouts);
        Assert.Equal(0, stats.HandlerExceptions);
        Assert.Equal(0, stats.RelayErrors);
        Assert.Equal(2, calls);

        static async ValueTask<Stream> WaitForCancellationAsync(CancellationToken cancellationToken, TaskCompletionSource canceled)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult();
                throw;
            }

            return new MemoryStream();
        }
    }

    [Fact]
    public async Task MaxConcurrency_RejectsExcess_AndReleasesTheSlotAfterCompletion()
    {
        ConcurrentQueue<DuplexStreamPair> upstreamStreams = new();
        Channel<int> handlerCalls = Channel.CreateUnbounded<int>();
        int calls = 0;
        DelegateHandler handler = new((_, _) =>
        {
            DuplexStreamPair upstream = DuplexStreamPair.Create();
            upstreamStreams.Enqueue(upstream);
            handlerCalls.Writer.TryWrite(Interlocked.Increment(ref calls));
            return ValueTask.FromResult<Stream>(upstream.A);
        });
        await using AdapterHarness harness = await AdapterHarness.StartAsync(
            handler,
            options: new VpnHoodTcpTerminatorOptions { MaxConcurrentConnections = 1 });

        DuplexStreamPair firstClientPair = DuplexStreamPair.Create();
        FakeTcpClient first = new(firstClientPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(first);
        Assert.Equal(1, await handlerCalls.Reader.ReadAsync().AsTask().WithTimeout("the first handler call"));
        Assert.True(upstreamStreams.TryDequeue(out DuplexStreamPair? firstUpstream));
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().ActiveConnections == 1,
            "the first flow to occupy the only slot");

        DuplexStreamPair rejectedPair = DuplexStreamPair.Create();
        FakeTcpClient rejected = new(rejectedPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(rejected);
        await rejected.Disposed.WithTimeout("the excess client to be rejected and disposed");

        TcpTerminatorStatistics saturated = harness.Terminator.GetStatistics();
        Assert.Equal(1, calls);
        Assert.Equal(2, saturated.AcceptedConnections);
        Assert.Equal(1, saturated.RejectedConnections);
        Assert.Equal(1, saturated.ActiveConnections);
        Assert.Equal(0, saturated.CompletedConnections);
        Assert.Equal(0, saturated.HandlerExceptions);
        Assert.Equal(1, rejected.DisposeAsyncCalls);
        Assert.Equal(0, rejected.DisposeCalls);
        Assert.False(harness.Listener.Exited.IsCompleted);
        byte[] scratch = new byte[1];
        int rejectedRead = await rejectedPair.B.ReadAsync(scratch.AsMemory()).AsTask()
            .WithTimeout("rejected client's stream EOF");
        Assert.Equal(0, rejectedRead);

        await firstClientPair.B.CompleteWritingAsync();
        await firstUpstream!.B.CompleteWritingAsync();
        await first.Disposed.WithTimeout("the first flow to finish and free its slot");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 1
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the first flow to release its slot");

        DuplexStreamPair nextClientPair = DuplexStreamPair.Create();
        FakeTcpClient next = new(nextClientPair.A, TestEndpoints.Destination, TestEndpoints.Source);
        harness.Listener.Enqueue(next);
        Assert.Equal(2, await handlerCalls.Reader.ReadAsync().AsTask().WithTimeout("the handler call after a slot freed"));
        Assert.True(upstreamStreams.TryDequeue(out DuplexStreamPair? nextUpstream));
        Assert.Equal(2, calls);
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().ActiveConnections == 1,
            "the next flow to occupy the freed slot");

        await nextClientPair.B.CompleteWritingAsync();
        await nextUpstream!.B.CompleteWritingAsync();
        await next.Disposed.WithTimeout("the next flow to complete");
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().CompletedConnections == 2
                && harness.Terminator.GetStatistics().ActiveConnections == 0,
            "the next flow to complete");

        TcpTerminatorStatistics final = harness.Terminator.GetStatistics();
        Assert.Equal(3, final.AcceptedConnections);
        Assert.Equal(1, final.RejectedConnections);
        Assert.Equal(2, final.CompletedConnections);
        Assert.Equal(0, final.FailedConnections);
        Assert.Equal(0, final.ActiveConnections);
        Assert.Equal(2, calls);
    }
}

