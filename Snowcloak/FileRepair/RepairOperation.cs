namespace Snowcloak.FileRepair;

internal sealed class RepairOperation(string scope, Func<bool> isCurrent, Func<Task> cancel)
{
    private readonly SemaphoreSlim _requests = new(1);
    private readonly CancellationTokenSource _retired = new();
    private readonly object _gate = new();
    private Task? _release;
    public string Scope { get; } = scope;
    public bool IsCurrent => !_retired.IsCancellationRequested && isCurrent();
    public CancellationToken Retirement => _retired.Token;

    public void CheckCurrent()
    {
        if (!IsCurrent) throw new OperationCanceledException("The repair operation is no longer active.");
    }

    public async Task<T> SendAsync<T>(Func<Task<T>> send, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, Retirement);
        var pending = SendAndDrainAsync(send, lifetime.Token);
        try { return await pending.WaitAsync(lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    public Task SendAsync(Func<Task> send, CancellationToken ct) => SendAsync(async () =>
    {
        await send().ConfigureAwait(false);
        return true;
    }, ct);

    private async Task<T> SendAndDrainAsync<T>(Func<Task<T>> send, CancellationToken ct)
    {
        await _requests.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            CheckCurrent();
            var result = await send().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            CheckCurrent();
            return result;
        }
        finally { _requests.Release(); }
    }

    public Task RetireAsync()
    {
        lock (_gate)
        {
            if (_release != null && !_release.IsFaulted && !_release.IsCanceled) return _release;
            _retired.Cancel();
            return _release = CancelWhenDrainedAsync();
        }
    }

    private async Task CancelWhenDrainedAsync()
    {
        await _requests.WaitAsync().ConfigureAwait(false);
        try { await cancel().ConfigureAwait(false); }
        finally { _requests.Release(); }
    }
}
