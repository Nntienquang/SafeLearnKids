using System.Collections.Concurrent;

namespace SafeLearnKids.Web.Services;

// One request at a time per key, for check-then-act steps that a double tap, two tabs or a burst of parallel requests
// could otherwise pass together: a child's lesson answers ("kid:{id}"), study-time reports ("time:{id}"), PIN tries
// ("pin:{userId}", "child-pin:{id}"). In-process only: with several app instances the SQL rules (unique indexes, atomic
// updates) still hold, this only removes the races inside one instance.
public static class KeyedGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    public static async Task<IDisposable> EnterAsync(string key, CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0) gate.Release();
        }
    }
}
