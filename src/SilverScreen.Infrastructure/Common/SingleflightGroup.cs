using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SilverScreen.Infrastructure.Common;

/// <summary>Coalesces concurrent async operations sharing the same key so only one factory runs at a time.</summary>
internal sealed class SingleflightGroup<TKey, TValue>(IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, StrongBox<Lazy<Task<TValue>>>> _inFlight =
        new(comparer ?? EqualityComparer<TKey>.Default);

    public async Task<TValue> RunAsync(
        TKey key,
        Func<Task<TValue>> factory,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_inFlight.TryGetValue(key, out var existing))
                return await existing.Value!.Value.WaitAsync(cancellationToken).ConfigureAwait(false);

            var box = new StrongBox<Lazy<Task<TValue>>>();
            box.Value = new Lazy<Task<TValue>>(
                () => ExecuteAndCleanupAsync(key, box, factory),
                LazyThreadSafetyMode.ExecutionAndPublication);

            if (!_inFlight.TryAdd(key, box))
                continue;

            return await box.Value.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Clear()
    {
        _inFlight.Clear();
    }

    private async Task<TValue> ExecuteAndCleanupAsync(
        TKey key,
        StrongBox<Lazy<Task<TValue>>> box,
        Func<Task<TValue>> factory)
    {
        try
        {
            return await factory().ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<TKey, StrongBox<Lazy<Task<TValue>>>>(key, box));
        }
    }
}