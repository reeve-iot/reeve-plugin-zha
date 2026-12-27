namespace Reeve.Adapters.Zha.TestSupport;

internal sealed class ChangeSignal
{
    private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Raise() =>
        Interlocked.Exchange(ref _change, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public async Task<T> UntilAsync<T>(Func<T?> read, Func<string> awaited, TimeSpan within, CancellationToken cancellationToken = default) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(within);
        while (true)
        {
            var change = Volatile.Read(ref _change).Task;
            if (read() is { } value) return value;
            try
            {
                await change.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Waited in vain for {awaited()}.");
            }
        }
    }

    public Task UntilAsync(Func<bool> condition, string awaited, TimeSpan? within = null, CancellationToken cancellationToken = default) =>
        UntilAsync(() => condition() ? this : null, () => awaited, within ?? TimeSpan.FromSeconds(20), cancellationToken);
}
