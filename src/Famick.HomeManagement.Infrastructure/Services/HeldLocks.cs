namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// The locks one scope (a request, a job run) already holds, so it can take one of them again
/// without waiting on itself. Taking a held key again returns a handle that releases nothing of
/// its own; the lock goes once every handle for it has been disposed, in any order.
/// </summary>
/// <remarks>
/// Belongs to one scoped lock service. Work in a scope runs one step at a time (it shares a
/// DbContext), so this does not separate concurrent tasks within the same scope.
/// </remarks>
public sealed class HeldLocks
{
    private readonly Dictionary<string, Held> _held = new();
    private readonly object _gate = new();

    /// <summary>
    /// Returns a handle on <paramref name="key"/>, calling <paramref name="acquire"/> only when this
    /// scope doesn't hold it already.
    /// </summary>
    public async Task<IAsyncDisposable> AcquireAsync(string key, Func<Task<IAsyncDisposable>> acquire)
    {
        lock (_gate)
        {
            if (_held.TryGetValue(key, out var held))
            {
                held.Handles++;
                return new Handle(this, key);
            }
        }

        var taken = await acquire();

        lock (_gate)
            _held[key] = new Held(taken);

        return new Handle(this, key);
    }

    private ValueTask ReleaseAsync(string key)
    {
        IAsyncDisposable heldLock;
        lock (_gate)
        {
            var held = _held[key];
            if (--held.Handles > 0)
                return ValueTask.CompletedTask;

            _held.Remove(key);
            heldLock = held.Lock;
        }

        return heldLock.DisposeAsync();
    }

    private sealed class Held(IAsyncDisposable heldLock)
    {
        public IAsyncDisposable Lock { get; } = heldLock;
        public int Handles { get; set; } = 1;
    }

    private sealed class Handle(HeldLocks owner, string key) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _released, 1) == 0 ? owner.ReleaseAsync(key) : ValueTask.CompletedTask;
    }
}
