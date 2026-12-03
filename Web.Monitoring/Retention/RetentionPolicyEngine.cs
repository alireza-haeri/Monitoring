using Web.Monitoring.Storage;

namespace Web.Monitoring.Retention;

/// <summary>
/// Answers two questions the maintenance jobs cannot answer themselves: <b>which rule
/// governs this metric</b>, and <b>what are its cutoffs right now</b> - given the moment, and
/// given how full the database is.
/// <para>
/// The second half is what makes retention budget-aware. The same rule that keeps two days of
/// raw business counters on a database with room to breathe keeps one day on a database at
/// 85%, and a fifth of that at 97%: the long layers are shortened first, because they are the
/// cheapest to lose and the most expensive to keep. Tightening can be switched off
/// (<see cref="RetentionOptions.TightenUnderPressure"/>), in which case the engine keeps
/// reporting the full policy and the operator decides.
/// </para>
/// <para>
/// The options are read through an accessor rather than captured once, so a later phase can
/// swap the source of truth (a configuration database, an admin panel edit) without this
/// class knowing or being rebuilt.
/// </para>
/// </summary>
public sealed class RetentionPolicyEngine
{
    private readonly Func<RetentionOptions> _options;

    public RetentionPolicyEngine(Func<RetentionOptions> optionsAccessor)
    {
        _options = optionsAccessor ?? throw new ArgumentNullException(nameof(optionsAccessor));
    }

    /// <summary>The configuration as it stands right now.</summary>
    public RetentionOptions Options => _options();

    /// <summary>
    /// The rule that governs a metric: the first one in the list whose pattern matches. The
    /// list order is the precedence, which is why the catch-all belongs last - a rule sitting
    /// above it would silently never fire for the names it was written for.
    /// </summary>
    public RetentionRule? Match(string? metricName)
    {
        if (string.IsNullOrWhiteSpace(metricName))
        {
            return null;
        }

        foreach (var rule in Options.EffectiveRules)
        {
            if (WildcardMatcher.IsMatch(rule.Pattern, metricName))
            {
                return rule;
            }
        }

        return null;
    }

    /// <summary>Like <see cref="Match"/> but never null: an unmatched metric falls to the catch-all rule.</summary>
    public RetentionRule MatchOrFallback(string? metricName) =>
        Match(metricName) ?? Options.FallbackRule;

    /// <summary>Every metric rule, resolved against the current moment and fill level, in list order.</summary>
    public IReadOnlyList<ResolvedRule> ResolveAll(DateTime nowUtc, string? capacityLevel)
    {
        var options = Options;
        var effective = options.EffectiveRules;
        var resolved = new List<ResolvedRule>(effective.Count);

        foreach (var rule in effective)
        {
            if (!TryResolve(rule, rule.Levels, options.EffectiveMinimumRawMinutes, nowUtc, capacityLevel, out var candidate, out var warning))
            {
                continue;
            }

            resolved.Add(candidate with { Warning = warning });
        }

        return resolved;
    }

    /// <summary>The health rule, resolved the same way. Health is one chain rather than many.</summary>
    public ResolvedRule? ResolveHealth(DateTime nowUtc, string? capacityLevel)
    {
        var options = Options;
        var health = options.HealthChecks;

        var levels = health.EffectiveLevels;

        if (!health.Enabled || levels.Count == 0)
        {
            return null;
        }

        var rule = new RetentionRule
        {
            Name = "health",
            Pattern = "*",
            RawRetentionMinutes = health.RawRetentionMinutes
        };

        if (!TryResolve(rule, levels, options.EffectiveMinimumRawMinutes, nowUtc, capacityLevel, out var candidate, out var warning))
        {
            return null;
        }

        return candidate with { Warning = warning, IsHealth = true };
    }

    /// <summary>
    /// Builds one resolved rule: the raw cutoff, the layer chain with an expiry per layer, and
    /// the T-SQL <c>LIKE</c> form of the pattern, so the database deletes exactly the rows this
    /// engine decided to delete.
    /// </summary>
    private bool TryResolve(
        RetentionRule rule,
        IReadOnlyList<RollupLevel> configuredLevels,
        int minimumRawMinutes,
        DateTime nowUtc,
        string? capacityLevel,
        out ResolvedRule resolved,
        out string? warning)
    {
        resolved = null!;
        warning = null;

        if (string.IsNullOrWhiteSpace(rule.Pattern))
        {
            warning = $"Rule '{rule.Name}' has no pattern and was skipped.";
            return false;
        }

        var pattern = rule.Pattern.Trim();
        var configuredRaw = rule.EffectiveRawRetentionMinutes(minimumRawMinutes);
        var factor = PressureFactor(capacityLevel, Options.TightenUnderPressure);

        // Below the emergency rung no rule may burn raw faster than the configured floor. At
        // the emergency rung the floor is lifted on purpose: a database that refuses writes is
        // worse than a coarse chart, and the purge is the one place allowed to go below it.
        var floor = CapacityLevel.IsAtOrAbove(capacityLevel, CapacityLevel.Emergency) ? 1 : minimumRawMinutes;
        var rawMinutes = Math.Clamp((int)Math.Floor(configuredRaw * factor), floor, 100_800);

        var levels = new List<ResolvedLevel>(configuredLevels.Count);
        var previousBucket = 0;

        foreach (var level in configuredLevels)
        {
            var bucket = level.EffectiveBucketMinutes;

            // A layer must be a whole multiple of the layer below it, or a bucket of the lower
            // layer would be split across two buckets of this one and the summaries would stop
            // adding up. Such a layer is dropped, and the log says so.
            if (previousBucket > 0 && bucket % previousBucket != 0)
            {
                warning ??= $"Rule '{rule.Name}': the {bucket}-minute layer is not a multiple of the previous {previousBucket}-minute layer and was dropped.";
                break;
            }

            var days = Math.Max(1, (int)Math.Floor(level.EffectiveRetentionDays * factor));
            levels.Add(new ResolvedLevel(bucket, days, nowUtc.AddDays(-days)));
            previousBucket = bucket;
        }

        if (levels.Count == 0)
        {
            warning ??= $"Rule '{rule.Name}' has no usable layer, so its raw rows would be deleted without being summarised first.";
        }

        resolved = new ResolvedRule(
            rule.Name,
            pattern,
            WildcardMatcher.ToSqlLike(pattern),
            configuredRaw,
            rawMinutes,
            nowUtc.AddMinutes(-rawMinutes),
            levels,
            rule.IsCatchAll);

        return true;
    }

    /// <summary>
    /// How hard a full database shortens a policy. At or below the compact-early rung nothing
    /// changes - there the answer is "run sooner", not "keep less". Above it each rung bites
    /// again, hardest at the emergency rung.
    /// </summary>
    private static double PressureFactor(string? capacityLevel, bool tightenUnderPressure)
    {
        if (!tightenUnderPressure)
        {
            return 1.0;
        }

        var rank = CapacityLevel.Rank(capacityLevel);

        if (rank <= CapacityLevel.Rank(CapacityLevel.CompactEarly))
        {
            return 1.0;
        }

        if (rank >= CapacityLevel.Rank(CapacityLevel.Emergency))
        {
            return 0.1;
        }

        if (rank >= CapacityLevel.Rank(CapacityLevel.HealthOnly))
        {
            return 0.25;
        }

        return 0.5;
    }
}

/// <summary>A retention rule with its numbers worked out for one moment and one fill level.</summary>
/// <param name="Name">The rule's label, used in logs and on the dashboard.</param>
/// <param name="Pattern">The metric-name pattern as configured.</param>
/// <param name="SqlLikePattern">The same pattern as a T-SQL <c>LIKE</c> operand.</param>
/// <param name="ConfiguredRawRetentionMinutes">What the configuration asks for, before any tightening.</param>
/// <param name="RawRetentionMinutes">What is in force now, after tightening and after the floor.</param>
/// <param name="RawCutoffUtc">Raw rows older than this are summarised and then deleted.</param>
/// <param name="Levels">The layers, finest first, each with its own expiry.</param>
/// <param name="IsCatchAll">True for the rule that matches every metric name.</param>
/// <param name="IsHealth">True for the resolved <c>dbo.HealthChecks</c> rule.</param>
/// <param name="Warning">Set when the rule had to be adjusted, for the log and the panel.</param>
public sealed record ResolvedRule(
    string Name,
    string Pattern,
    string SqlLikePattern,
    int ConfiguredRawRetentionMinutes,
    int RawRetentionMinutes,
    DateTime RawCutoffUtc,
    IReadOnlyList<ResolvedLevel> Levels,
    bool IsCatchAll = false,
    bool IsHealth = false,
    string? Warning = null)
{
    /// <summary>The widest layer, which is what a span has to be a multiple of.</summary>
    public int WidestBucketMinutes =>
        Levels.Count == 0 ? 0 : Levels[Levels.Count - 1].BucketMinutes;

    /// <summary>The narrowest layer, which is what a sub-window has to be a multiple of.</summary>
    public int NarrowestBucketMinutes =>
        Levels.Count == 0 ? 0 : Levels[0].BucketMinutes;
}

/// <summary>One layer of a resolved rule.</summary>
/// <param name="BucketMinutes">Width of one bucket.</param>
/// <param name="RetentionDays">How long buckets of this width are kept.</param>
/// <param name="ExpiresBeforeUtc">Rollup rows older than this are deleted.</param>
public readonly record struct ResolvedLevel(int BucketMinutes, int RetentionDays, DateTime ExpiresBeforeUtc);