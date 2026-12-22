namespace NodePilot.Engine.Activities;

/// <summary>
/// Lets one caller at a time work on the same key; different keys do not wait for each other.
/// An entry exists only while someone holds or waits for its key.
/// </summary>
internal sealed class KeyedGate
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    internal int Count
    {
        get { lock (_entries) return _entries.Count; }
    }

    /// <summary>
    /// Waits for the key and returns the turn to dispose, or null when <paramref name="timeout"/>
    /// passed first. Without a timeout only cancellation ends the wait.
    /// </summary>
    public async Task<IDisposable?> TryEnterAsync(string key, TimeSpan? timeout, CancellationToken ct)
    {
        Entry? entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry))
                _entries[key] = entry = new Entry();
            entry.Users++;
        }

        var entered = false;
        try
        {
            // SemaphoreSlim accepts at most int.MaxValue milliseconds; longer means no limit here.
            entered = await entry.Gate.WaitAsync(
                timeout is { } limit && limit.TotalMilliseconds <= int.MaxValue ? limit : Timeout.InfiniteTimeSpan,
                ct);
            return entered ? new Turn(this, key, entry) : null;
        }
        finally
        {
            if (!entered) Leave(key, entry);
        }
    }

    private void Leave(string key, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users == 0) _entries.Remove(key);
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class Turn(KeyedGate owner, string key, Entry entry) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            entry.Gate.Release();
            owner.Leave(key, entry);
        }
    }
}
