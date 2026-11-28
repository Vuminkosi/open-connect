using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("OpenConnect.LiveUI.Blazor.Tests")]

namespace OpenConnect.LiveUI.Blazor;

internal enum LiveUIReplayFenceOutcome
{
    Allowed = 0,
    Duplicate = 1,
    CapacityExceeded = 2,
}

internal sealed class LiveUIInteractionReplayFence
{
    private const int DefaultMaximumSeenInteractions = 4096;
    private static readonly TimeSpan DefaultTombstoneTtl = TimeSpan.FromMinutes(15);

    private readonly record struct Entry(bool IsCompleted, DateTimeOffset RecordedAtUtc);

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _tombstoneTtl;
    private readonly int _maxEntries;
    private readonly Dictionary<(string Session, Guid Correlation), Entry> _entries = new();
    private readonly Queue<(string Session, Guid Correlation)> _completedOrder = new();

    public LiveUIInteractionReplayFence()
        : this(TimeProvider.System, DefaultTombstoneTtl, DefaultMaximumSeenInteractions)
    {
    }

    internal LiveUIInteractionReplayFence(TimeProvider timeProvider, TimeSpan tombstoneTtl, int maxEntries)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _tombstoneTtl = tombstoneTtl > TimeSpan.Zero ? tombstoneTtl : DefaultTombstoneTtl;
        _maxEntries = Math.Max(1, maxEntries);
    }

    internal int TrackedCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public bool TryBegin(string sessionId, Guid correlationId) =>
        TryBegin(sessionId, correlationId, out _);

    public bool TryBegin(string sessionId, Guid correlationId, out LiveUIReplayFenceOutcome outcome)
    {
        var key = (sessionId, correlationId);
        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            ReapExpiredLocked(now);

            if (_entries.ContainsKey(key))
            {
                outcome = LiveUIReplayFenceOutcome.Duplicate;
                return false;
            }

            // Reclaim oldest completed tombstones if at capacity so long-lived circuits
            // never permanently exhaust after 4096 sequential interactions.
            while (_entries.Count >= _maxEntries && TryEvictOldestCompletedLocked())
            {
            }

            if (_entries.Count >= _maxEntries)
            {
                outcome = LiveUIReplayFenceOutcome.CapacityExceeded;
                return false;
            }

            _entries[key] = new Entry(IsCompleted: false, RecordedAtUtc: now);
            outcome = LiveUIReplayFenceOutcome.Allowed;
            return true;
        }
    }

    public void Complete(string sessionId, Guid correlationId)
    {
        var key = (sessionId, correlationId);
        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing) && !existing.IsCompleted)
            {
                _entries[key] = new Entry(IsCompleted: true, RecordedAtUtc: now);
                _completedOrder.Enqueue(key);
            }
        }
    }

    public int ClearSession(string sessionId)
    {
        lock (_gate)
        {
            var removed = 0;
            var toRemove = new List<(string Session, Guid Correlation)>();
            foreach (var kvp in _entries)
            {
                if (kvp.Value.IsCompleted && string.Equals(kvp.Key.Session, sessionId, StringComparison.Ordinal))
                {
                    toRemove.Add(kvp.Key);
                }
            }

            foreach (var key in toRemove)
            {
                if (_entries.Remove(key))
                {
                    removed++;
                }
            }

            return removed;
        }
    }

    private void ReapExpiredLocked(DateTimeOffset now)
    {
        var cutoff = now - _tombstoneTtl;
        while (_completedOrder.Count > 0)
        {
            var oldest = _completedOrder.Peek();
            if (!_entries.TryGetValue(oldest, out var entry) || !entry.IsCompleted)
            {
                _completedOrder.Dequeue();
                continue;
            }

            if (entry.RecordedAtUtc <= cutoff)
            {
                _completedOrder.Dequeue();
                _entries.Remove(oldest);
                continue;
            }

            break;
        }
    }

    private bool TryEvictOldestCompletedLocked()
    {
        while (_completedOrder.Count > 0)
        {
            var oldest = _completedOrder.Dequeue();
            if (_entries.TryGetValue(oldest, out var entry) && entry.IsCompleted)
            {
                _entries.Remove(oldest);
                return true;
            }
        }

        return false;
    }
}
