namespace Web.Monitoring.Services;

/// <summary>
/// The bell the storage engine rings each other on.
/// <para>
/// A background loop that only ever sleeps for a fixed interval reacts to a full database up
/// to fifteen minutes late, and fifteen minutes at 97% full is a lot of refused writes. So the
/// loops wait on a signal that anybody can ring: a refused write, a capacity measurement above
/// the threshold, an operator pressing "compact now". The signal is bounded to one pending
/// request per purpose - a storm of faults must not queue a storm of passes.
/// </para>
/// </summary>
public sealed class MaintenanceCoordinator
{
    private readonly SemaphoreSlim _capacityWake = new(0, 1);
    private readonly SemaphoreSlim _compactionWake = new(0, 1);
    private readonly object _triggerLock = new();

    private string? _pendingCompactionTrigger;
    private int _compactionPending;

    /// <summary>Rings the capacity loop: measure now instead of at the next interval.</summary>
    public void RequestCapacityCheck() => TryRelease(_capacityWake);

    /// <summary>
    /// Asks for a pass right now, on behalf of whoever asked - an operator pressing a button, or
    /// the start-up path. Named separately from <see cref="RequestCompaction"/> so the trigger
    /// recorded in the journal says who asked rather than just "something did".
    /// </summary>
    public void RequestManualCompaction() => RequestCompaction(CompactionTrigger.Manual);

    /// <summary>Asks for the pass that runs once at start-up, which is not held back by the minimum interval.</summary>
    public void RequestStartupCompaction() => RequestCompaction(CompactionTrigger.Startup);

    /// <summary>
    /// Rings the compaction loop and records what asked for it. A request that arrives while
    /// one is already waiting is merged into it rather than queued, so a database that stays
    /// above the threshold gets one pass, not one per second.
    /// </summary>
    public void RequestCompaction(string trigger)
    {
        lock (_triggerLock)
        {
            // The strongest request wins: a write that was refused matters more than a schedule.
            if (_pendingCompactionTrigger is null || Rank(trigger) > Rank(_pendingCompactionTrigger))
            {
                _pendingCompactionTrigger = trigger;
            }

            if (Interlocked.CompareExchange(ref _compactionPending, 1, 0) != 0)
            {
                return;
            }
        }

        TryRelease(_compactionWake);
    }

    /// <summary>
    /// Waits for a compaction request, or for the poll interval to pass, whichever comes first.
    /// Returns true when the wait ended because something rang the bell.
    /// </summary>
    public async Task<bool> WaitCompactionAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        try
        {
            await _compactionWake.WaitAsync(linked.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Waits for a capacity request, or for the poll interval, whichever comes first.</summary>
    public async Task<bool> WaitCapacityAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        try
        {
            await _capacityWake.WaitAsync(linked.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Takes the pending compaction request, if there is one. Only one caller can take it, so
    /// two loops never run the same requested pass twice.
    /// </summary>
    public bool TryTakeCompactionRequest(out string trigger)
    {
        if (Interlocked.CompareExchange(ref _compactionPending, 0, 1) != 1)
        {
            trigger = CompactionTrigger.Event;
            return false;
        }

        lock (_triggerLock)
        {
            trigger = _pendingCompactionTrigger ?? CompactionTrigger.Event;
            _pendingCompactionTrigger = null;
        }

        return true;
    }

    /// <summary>True when a compaction request is waiting, without taking it.</summary>
    public bool HasPendingCompactionRequest
    {
        get
        {
            lock (_triggerLock)
            {
                return _compactionPending != 0;
            }
        }
    }

    private static int Rank(string trigger) => trigger switch
    {
        CompactionTrigger.WriteFault => 4,
        CompactionTrigger.Manual => 3,
        CompactionTrigger.Capacity => 2,
        CompactionTrigger.Schedule => 1,
        _ => 0
    };

    private static void TryRelease(SemaphoreSlim signal)
    {
        try
        {
            signal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Shutting down; the waiters are gone with it.
        }
        catch (SemaphoreFullException)
        {
            // A request is already waiting to be taken. Merging is the point.
        }
    }
}