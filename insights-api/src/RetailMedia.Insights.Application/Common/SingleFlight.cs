using System.Collections.Concurrent;

namespace RetailMedia.Insights.Application.Common;

/// <summary>
/// Request coalescing: identical concurrent requests share one computation.
/// </summary>
/// <remarks>
/// When a popular dashboard refreshes, hundreds of identical requests can arrive in the same second,
/// all missing the cache together. Without coalescing each one would query Lakebase ("thundering herd").
/// With it, the first request runs the query and the others await the same task.
/// This is per pod; across pods the shared Redis cache absorbs the rest.
/// </remarks>
public sealed class SingleFlight<T>
{
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> _inFlight = new(StringComparer.Ordinal);

    /// <summary>Number of computations currently running (for tests and metrics).</summary>
    public int InFlight => _inFlight.Count;

    /// <summary>Runs <paramref name="work"/> once per key at a time and shares its result.</summary>
    /// <param name="key">Identity of the computation.</param>
    /// <param name="work">The computation. It gets no caller token: one caller cancelling must not fail the others.</param>
    /// <param name="cancellationToken">Stops <b>this caller</b> waiting; the shared work carries on.</param>
    public Task<T> RunAsync(string key, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        Lazy<Task<T>>? created = null;
        var lazy = _inFlight.GetOrAdd(key, _ => created = new Lazy<Task<T>>(work, LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;

        if (ReferenceEquals(lazy, created))
        {
            // The creator removes the entry when the work finishes (success or failure), whoever is still waiting.
            _ = task.ContinueWith(
                _ => _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, lazy)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return task.WaitAsync(cancellationToken);
    }
}
