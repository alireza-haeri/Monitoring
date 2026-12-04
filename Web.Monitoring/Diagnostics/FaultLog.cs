using System.Collections.Concurrent;

namespace Web.Monitoring.Diagnostics;

/// <summary>
/// Decides whether a fault that keeps happening deserves another full log entry.
/// <para>
/// A monitor whose database is unreachable does not fail once. It fails every poll of every
/// engine, every interval of every probe, forever - and because each of those catches an
/// exception and writes the whole thing out, one dead SQL Server turns a screen of useful lines
/// into a wall of sixty-line stack traces. The operator then cannot see the line that matters,
/// which is the opposite of what a monitor is for.
/// </para>
/// <para>
/// So a fault is reported in full the first time it appears, again when it <em>changes</em> - a
/// different message is a different problem and deserves a different line - and then once every
/// <see cref="RepeatAfter"/> while it persists, as a single line carrying how long it has been
/// going on. When the operation succeeds again, <see cref="Recovered"/> says so, because a fault
/// that silently stops being logged is indistinguishable from a fault nobody fixed.
/// </para>
/// <para>
/// The state is keyed by the caller, by convention the name of the probe or the engine, so two
/// loops failing for the same reason still each get their own first report.
/// </para>
/// </summary>
public static class FaultLog
{
    private sealed class Entry
    {
        public string Signature = string.Empty;
        public int Count;
        public DateTimeOffset FirstUtc;
        public DateTimeOffset LastLoggedUtc;
    }

    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>
    /// How long a fault that has not changed stays quiet between reminders. Long enough that a
    /// night of a dead database is a handful of lines, short enough that an operator who left the
    /// page open can see it has not been forgotten.
    /// </summary>
    public static TimeSpan RepeatAfter { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Writes the fault out if this is the first time, the signature changed, or the quiet period
    /// has run out. Otherwise it is logged at debug level, where it is still there for anyone who
    /// turns the verbosity up and out of the way of everyone else.
    /// </summary>
    public static void Report(ILogger logger, string key, Exception exception, string messageTemplate, params object?[] propertyValues)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var signature = Describe(exception);
        var now = DateTimeOffset.UtcNow;
        var changed = false;

        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out var entry))
            {
                entry = new Entry { Signature = signature, FirstUtc = now };
                Entries[key] = entry;
            }

            changed = !string.Equals(entry.Signature, signature, StringComparison.Ordinal);

            if (changed)
            {
                // A new failure is a new thing to read about, however recently the last one was.
                entry.Signature = signature;
                entry.Count = 0;
                entry.FirstUtc = now;
            }

            entry.Count++;

            var due = now - entry.LastLoggedUtc >= RepeatAfter;

            if (!changed && entry.Count > 1 && !due)
            {
                logger.LogDebug("{Key} is still failing: {Signature}", key, signature);
                return;
            }

            entry.LastLoggedUtc = now;

            if (entry.Count > 1)
            {
                logger.LogWarning(
                    "{Key} has been failing for {Minutes:0} minutes ({Count} times, unchanged): {Signature}",
                    key, (now - entry.FirstUtc).TotalMinutes, entry.Count, signature);
                return;
            }

            logger.LogError(exception, messageTemplate, propertyValues);
        }
    }

    /// <summary>
    /// Clears a fault and says that it cleared. Called from the success path, which is the only
    /// place that actually knows the operation worked again.
    /// </summary>
    public static void Recovered(ILogger logger, string key)
    {
        ArgumentNullException.ThrowIfNull(logger);

        lock (Gate)
        {
            if (!Entries.TryRemove(key, out var entry))
            {
                return;
            }

            logger.LogInformation(
                "{Key} recovered after {Count} failed attempt(s) over {Minutes:0} minutes.",
                key, entry.Count, (DateTimeOffset.UtcNow - entry.FirstUtc).TotalMinutes);
        }
    }

    /// <summary>True while a fault is being held against <paramref name="key"/>.</summary>
    public static bool IsFailing(string key)
    {
        lock (Gate)
        {
            return Entries.ContainsKey(key);
        }
    }

    /// <summary>How many times the fault at <paramref name="key"/> has been seen. Zero when clear.</summary>
    public static int CountOf(string key)
    {
        lock (Gate)
        {
            return Entries.TryGetValue(key, out var entry) ? entry.Count : 0;
        }
    }

    /// <summary>Forgets every fault. Used between tests, which share one process.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            Entries.Clear();
        }
    }

    /// <summary>
    /// What makes two failures the same failure. The type and the first line of the message,
    /// because a SQL connection timeout repeats verbatim while a page of stack frames around it
    /// does not.
    /// </summary>
    private static string Describe(Exception exception)
    {
        var message = (exception.Message ?? string.Empty).Trim();
        var newline = message.IndexOf('\n');

        if (newline > 0)
        {
            message = message[..newline];
        }

        if (message.Length > 200)
        {
            message = message[..200] + "…";
        }

        return exception.GetType().Name + ": " + message;
    }
}