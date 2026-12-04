namespace Web.Monitoring.Security;

/// <summary>
/// A sliding-window counter: at most <c>capacity</c> hits per <c>window</c> for any one key.
/// <para>
/// Written here rather than pulled in as a package because the thing being protected is a login
/// route on a monitor, and the failure mode that matters is a brute force that arrives slowly
/// enough to slip under a fixed-window counter. A sliding window does not have that edge: the
/// window moves with the request, so hits cannot be split across two windows to double the
/// allowance.
/// </para>
/// <para>
/// It is in-process, which is the honest description of what it is: it stops one source from
/// hammering the panel, and it is not a defence against a distributed attack. Nothing here is
/// reachable without the password being right, so the cost of that gap is a slow guess, not a
/// broken host.
/// </para>
/// </summary>
public sealed class SlidingWindowRateLimiter
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private readonly int _capacity;
    private readonly TimeSpan _window;

    public SlidingWindowRateLimiter(int capacity, TimeSpan window)
    {
        _capacity = Math.Max(1, capacity);
        _window = window <= TimeSpan.Zero ? TimeSpan.FromMinutes(1) : window;
    }

    /// <summary>
    /// Records a hit and says whether it is allowed. A refused hit is still recorded, so a
    /// client that keeps trying burns its allowance instead of resetting it by waiting.
    /// </summary>
    public bool TryHit(string key, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (_lock)
        {
            var queue = Hits(key, now);
            queue.Enqueue(now);
            return queue.Count <= _capacity;
        }
    }

    /// <summary>How many hits are still inside the window, without recording another one.</summary>
    public int Count(string key, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (_lock)
        {
            return Hits(key, now).Count;
        }
    }

    /// <summary>When the oldest hit leaves the window, so the caller can say how long to wait.</summary>
    public DateTimeOffset RetryAfter(string key, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (_lock)
        {
            var queue = Hits(key, now);
            return queue.Count == 0 ? now : queue.Peek() + _window;
        }
    }

    /// <summary>Forgets a key. Called after a successful login, so a typo does not cost attempts.</summary>
    public void Reset(string key)
    {
        lock (_lock)
        {
            _hits.Remove(key);
        }
    }

    /// <summary>Drops keys that have gone quiet, so a long-running host does not accumulate one entry per address it has ever seen.</summary>
    public int Prune(DateTimeOffset now)
    {
        var removed = 0;

        lock (_lock)
        {
            foreach (var key in _hits.Keys.ToArray())
            {
                var queue = Hits(key, now);
                if (queue.Count == 0)
                {
                    _hits.Remove(key);
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <summary>The caller must hold the lock.</summary>
    private Queue<DateTimeOffset> Hits(string key, DateTimeOffset now)
    {
        if (!_hits.TryGetValue(key, out var queue))
        {
            queue = new Queue<DateTimeOffset>();
            _hits[key] = queue;
        }

        var horizon = now - _window;

        while (queue.Count > 0 && queue.Peek() <= horizon)
        {
            queue.Dequeue();
        }

        return queue;
    }
}