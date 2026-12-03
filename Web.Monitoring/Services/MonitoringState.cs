namespace Web.Monitoring.Services;

/// <summary>
/// Where the probes report: one immutable snapshot per probe, replaced on every run.
/// Three loops write here while any number of callers read it, so every update is an
/// atomic swap of a finished record rather than a mutation.
/// </summary>
public sealed class MonitoringState
{
    private readonly ConcurrentDictionary<string, ProbeSnapshot> _probes = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;

    public void Register(string name) => _probes.TryAdd(name, ProbeSnapshot.NotStarted(name));

    public void RecordDisabled(string name) =>
        Update(name, probe => probe with { Enabled = false, State = ProbeState.Disabled });

    public void RecordNotConfigured(string name) =>
        Update(name, probe => probe with { State = ProbeState.NotConfigured });

    public void RecordSuccess(string name, TimeSpan duration, int? httpStatusCode, string? message) =>
        Update(name, probe => probe with
        {
            State = ProbeState.Healthy,
            LastRunUtc = DateTimeOffset.UtcNow,
            LastSuccessUtc = DateTimeOffset.UtcNow,
            RunCount = probe.RunCount + 1,
            ConsecutiveFailures = 0,
            LastDurationMs = ToMilliseconds(duration),
            LastHttpStatusCode = httpStatusCode,
            LastMessage = message,
            LastError = null
        });

    public void RecordFailure(string name, TimeSpan duration, int? httpStatusCode, string error) =>
        Update(name, probe => probe with
        {
            State = ProbeState.Failing,
            LastRunUtc = DateTimeOffset.UtcNow,
            RunCount = probe.RunCount + 1,
            ConsecutiveFailures = probe.ConsecutiveFailures + 1,
            LastDurationMs = ToMilliseconds(duration),
            LastHttpStatusCode = httpStatusCode,
            LastMessage = null,
            LastError = error
        });

    /// <param name="unhealthyAfterConsecutiveFailures">
    /// How many failed runs in a row turn "Degraded" into "Unhealthy".
    /// </param>
    public MonitoringSnapshot Snapshot(int unhealthyAfterConsecutiveFailures)
    {
        var probes = _probes.Values.OrderBy(probe => probe.Name, StringComparer.Ordinal).ToArray();
        var status = ResolveStatus(probes, unhealthyAfterConsecutiveFailures, out var message);

        return new MonitoringSnapshot(status, message, DateTimeOffset.UtcNow, (DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds, probes);
    }

    private void Update(string name, Func<ProbeSnapshot, ProbeSnapshot> change) =>
        _probes.AddOrUpdate(name, _ => change(ProbeSnapshot.NotStarted(name)), (_, current) => change(current));

    private static string ResolveStatus(
        IReadOnlyList<ProbeSnapshot> probes,
        int unhealthyAfterConsecutiveFailures,
        out string? message)
    {
        var enabled = probes.Where(probe => probe.Enabled).ToArray();
        if (enabled.Length == 0)
        {
            message = "No probe is enabled, so this instance only answers /health.";
            return MonitoringStatus.Degraded;
        }

        var status = MonitoringStatus.Healthy;
        var problems = new List<string>();

        foreach (var probe in enabled)
        {
            if (probe.State == ProbeState.NotConfigured)
            {
                // Enabled with nothing to call is a misconfiguration, not a healthy idle.
                problems.Add($"{probe.Name} has no url configured");
                status = MonitoringStatus.Unhealthy;
                continue;
            }

            if (probe.ConsecutiveFailures >= unhealthyAfterConsecutiveFailures)
            {
                problems.Add($"{probe.Name} failed {probe.ConsecutiveFailures} times in a row");
                status = MonitoringStatus.Unhealthy;
            }
            else if (probe.ConsecutiveFailures > 0 && status != MonitoringStatus.Unhealthy)
            {
                // A probe that failed once is worth reporting, but it is retrying and the
                // previous run succeeded, so it does not make the instance unhealthy yet.
                problems.Add($"{probe.Name} failed {probe.ConsecutiveFailures} time(s) in a row; retrying");
                status = MonitoringStatus.Degraded;
            }
        }

        message = problems.Count == 0 ? null : string.Join("; ", problems);
        return status;
    }

    private static double ToMilliseconds(TimeSpan duration) => Math.Round(duration.TotalMilliseconds, 1);
}
