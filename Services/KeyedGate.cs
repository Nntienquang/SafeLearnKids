namespace SafeLearnKids.Web.Services;

// One request at a time per key, for check-then-act steps that a double tap, two tabs or a burst of parallel requests
// could otherwise pass together: a child's lesson answers ("kid:{id}"), study-time reports ("time:{id}"), PIN tries
// ("pin:{userId}", "child-pin:{id}"). In-process only: with several app instances the SQL rules (unique indexes, atomic
// updates) still hold, this only removes the races inside one instance.
public static class KeyedGate
{
    // Each gate counts who holds or waits for it and is removed with the last one, so the list does not grow (FIX-16).
    private static readonly Dictionary<string, Gate> Gates = [];

    private sealed class Gate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    public static async Task<IDisposable> EnterAsync(string key, CancellationToken cancellationToken)
    {
        Gate? gate;
        lock (Gates)
        {
            if (!Gates.TryGetValue(key, out gate)) Gates[key] = gate = new Gate();
            gate.Users++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(key, gate);
            throw;
        }
        return new Release(key, gate);
    }

    private static void Leave(string key, Gate gate)
    {
        lock (Gates)
            if (--gate.Users == 0) Gates.Remove(key);
    }

    private sealed class Release(string key, Gate gate) : IDisposable
    {
        private int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            gate.Semaphore.Release();
            Leave(key, gate);
        }
    }
}
