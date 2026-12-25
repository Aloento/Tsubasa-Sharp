namespace TsubasaSharp.TcpStack;

/// <summary>Runs an asynchronous cleanup at most once, even when called concurrently.</summary>
internal sealed class AsyncOnceDisposer
{
    private readonly object _gate = new();
    private Task? _completion;

    public ValueTask DisposeAsync(Func<ValueTask> dispose)
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_completion is not null)
            {
                return new ValueTask(_completion);
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _completion = completion.Task;
        }

        return DisposeCoreAsync(completion, dispose);
    }

    private static async ValueTask DisposeCoreAsync(TaskCompletionSource completion, Func<ValueTask> dispose)
    {
        try
        {
            await dispose().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }
}

