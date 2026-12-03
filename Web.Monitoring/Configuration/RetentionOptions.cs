namespace Web.Monitoring.Configuration;

/// <summary>
/// The tiered retention rules: for every kind of metric, how long its raw rows stay in the table
/// and which summarised layers survive afterwards.
/// <para>
/// A rule is a pattern plus a chain of layers. Raw rows older than
/// <see cref="RetentionRule.RawRetentionMinutes"/> are summarised into the first layer; that layer
/// is summarised into the next one, and so on, until the oldest layer's
/// <see cref="RollupLevel.RetentionDays"/> runs out and the row is deleted. Each layer is therefore
/// tens of times cheaper than the one below it, and the shape of the history is chosen per metric
/// instead of one rule for everything.
/// </para>
/// <para>
/// <see cref="Rules"/> is empty until something is configured, and <see cref="EffectiveRules"/> then
/// supplies the built-in defaults. Configuration binding appends to a list that already has items
/// in it, so a populated default would leave a configured rule sitting on top of eight stale ones -
/// the empty-list-plus-effective-view shape is what makes "configured rules replace the defaults"
/// behave the way it reads.
/// </para>
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Monitoring:Retention";

    /// <summary>Off means nothing is ever summarised or deleted, whatever the capacity ladder says.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Shortest raw window any rule may ask for while the database is inside its budget. It is a
    /// floor on convenience, not on safety: the emergency purge deletes raw rows below it, because
    /// a database that refuses writes is worse than a coarse chart.
    /// </summary>
    public int MinimumRawMinutes { get; set; } = 30;

    /// <summary>
    /// Whether high fill levels shorten the long layers automatically. On by default: the
    /// alternative is a database that fills up and then refuses writes. Set it to false to keep
    /// every day of history no matter what, and accept that an operator has to act.
    /// </summary>
    public bool TightenUnderPressure { get; set; } = true;

    /// <summary>
    /// Rules for <c>dbo.MetricSamples</c>, evaluated in order - the first one that matches a metric
    /// owns it. Empty means <see cref="EffectiveRules"/>, the built-in defaults, are in force.
    /// </summary>
    public List<RetentionRule> Rules { get; set; } = new();

    /// <summary>The rule for <c>dbo.HealthChecks</c>, which is one chain rather than many.</summary>
    public HealthRetentionOptions HealthChecks { get; set; } = new();

    /// <summary>The rules in force: the configured ones, or the built-in defaults when none are.</summary>
    public IReadOnlyList<RetentionRule> EffectiveRules => Rules.Count == 0 ? DefaultRules : Rules;

    /// <summary>The fallback every metric matches when no other rule does.</summary>
    public RetentionRule FallbackRule
    {
        get
        {
            foreach (var rule in EffectiveRules)
            {
                if (rule.IsCatchAll)
                {
                    return rule;
                }
            }

            return new RetentionRule { Pattern = "*", RawRetentionMinutes = 1440 };
        }
    }

    public int EffectiveMinimumRawMinutes => Math.Clamp(MinimumRawMinutes, 1, 100_800);

    /// <summary>
    /// The starting rules, matching the metric families the monitored API exposes. They are ordinary
    /// configuration: the admin panel edits these, and a pattern that matches nothing simply never
    /// fires. The catch-all belongs last, because the first match wins.
    /// </summary>
    public static IReadOnlyList<RetentionRule> DefaultRules { get; } = BuildDefaultRules();

    private static List<RetentionRule> BuildDefaultRules() => new()
    {
        // Instantaneous readings: a gauge that is only interesting while it is happening.
        new RetentionRule
        {
            Name = "instant",
            Pattern = "*_in_flight",
            RawRetentionMinutes = 60,
            Levels = { new RollupLevel { BucketMinutes = 60, RetentionDays = 2 } }
        },
        new RetentionRule
        {
            Name = "instant",
            Pattern = "*_uptime_seconds",
            RawRetentionMinutes = 60,
            Levels = { new RollupLevel { BucketMinutes = 60, RetentionDays = 2 } }
        },
        new RetentionRule
        {
            Name = "instant",
            Pattern = "sample_process_*",
            RawRetentionMinutes = 60,
            Levels = { new RollupLevel { BucketMinutes = 60, RetentionDays = 2 } }
        },

        // Business counters: the reason the database exists. Two days of raw rows so a question
        // about "yesterday afternoon" is answered exactly, then five minutes for a fortnight, an
        // hour for a quarter and a day for a year.
        new RetentionRule
        {
            Name = "business",
            Pattern = "sample_business_*",
            RawRetentionMinutes = 2 * 1440,
            Levels =
            {
                new RollupLevel { BucketMinutes = 5, RetentionDays = 14 },
                new RollupLevel { BucketMinutes = 60, RetentionDays = 90 },
                new RollupLevel { BucketMinutes = 1440, RetentionDays = 365 }
            }
        },
        new RetentionRule
        {
            Name = "business",
            Pattern = "sample_otp_*",
            RawRetentionMinutes = 2 * 1440,
            Levels =
            {
                new RollupLevel { BucketMinutes = 5, RetentionDays = 14 },
                new RollupLevel { BucketMinutes = 60, RetentionDays = 90 },
                new RollupLevel { BucketMinutes = 1440, RetentionDays = 365 }
            }
        },
        new RetentionRule
        {
            Name = "business",
            Pattern = "sample_subscription_*",
            RawRetentionMinutes = 2 * 1440,
            Levels =
            {
                new RollupLevel { BucketMinutes = 5, RetentionDays = 14 },
                new RollupLevel { BucketMinutes = 60, RetentionDays = 90 },
                new RollupLevel { BucketMinutes = 1440, RetentionDays = 365 }
            }
        },

        // Per-route and per-database counters: useful at minute resolution for a week, then hourly
        // for two months.
        new RetentionRule
        {
            Name = "routes",
            Pattern = "sample_http_route_*",
            RawRetentionMinutes = 6 * 60,
            Levels =
            {
                new RollupLevel { BucketMinutes = 15, RetentionDays = 7 },
                new RollupLevel { BucketMinutes = 60, RetentionDays = 60 }
            }
        },
        new RetentionRule
        {
            Name = "routes",
            Pattern = "sample_db_*",
            RawRetentionMinutes = 6 * 60,
            Levels =
            {
                new RollupLevel { BucketMinutes = 15, RetentionDays = 7 },
                new RollupLevel { BucketMinutes = 60, RetentionDays = 60 }
            }
        },

        // Everything else, including any metric this configuration has never seen.
        new RetentionRule
        {
            Name = "default",
            Pattern = "*",
            RawRetentionMinutes = 24 * 60,
            Levels = { new RollupLevel { BucketMinutes = 60, RetentionDays = 30 } }
        }
    };
}

/// <summary>One pattern and the chain of summarised layers behind it.</summary>
public sealed class RetentionRule
{
    /// <summary>Free-form label used in the logs and on the capacity dashboard.</summary>
    public string Name { get; set; } = "rule";

    /// <summary>
    /// A metric-name pattern. <c>*</c> matches any run of characters, including none, anywhere in
    /// the name, so <c>sample_business_*</c> covers every business counter and <c>*</c> covers
    /// everything. The first rule in the list that matches a metric owns it, which is why the
    /// catch-all belongs last.
    /// </summary>
    public string Pattern { get; set; } = "*";

    /// <summary>How long the raw rows of a matching metric stay in <c>dbo.MetricSamples</c>.</summary>
    public int RawRetentionMinutes { get; set; } = 1440;

    /// <summary>
    /// The layers, coarsest last. Every layer must be a whole multiple of the layer before it, so a
    /// bucket is never split across two summaries; a rule that breaks that has its broken layer
    /// dropped and says so in the log.
    /// </summary>
    public List<RollupLevel> Levels { get; set; } = new();

    /// <summary>True for the rule whose pattern is exactly <c>*</c>, the one that matches every name.</summary>
    public bool IsCatchAll => Pattern.Trim() == "*";

    /// <summary>The raw window in minutes, never below the configured floor.</summary>
    public int EffectiveRawRetentionMinutes(int minimumRawMinutes) =>
        Math.Max(Math.Clamp(RawRetentionMinutes, 1, 100_800), Math.Max(1, minimumRawMinutes));
}

/// <summary>One summarised layer: a bucket size and how long buckets of it are kept.</summary>
public sealed class RollupLevel
{
    /// <summary>Width of one bucket, in minutes (5, 15, 60, 1440, ...).</summary>
    public int BucketMinutes { get; set; } = 60;

    /// <summary>How many days buckets of this width are kept before they are deleted.</summary>
    public int RetentionDays { get; set; } = 30;

    public RollupLevel()
    {
    }

    public RollupLevel(int bucketMinutes, int retentionDays)
    {
        BucketMinutes = bucketMinutes;
        RetentionDays = retentionDays;
    }

    /// <summary>Buckets are never kept for less than a day, however hard the ladder pushes.</summary>
    public int EffectiveRetentionDays => Math.Clamp(RetentionDays, 1, 36_500);

    public int EffectiveBucketMinutes => Math.Clamp(BucketMinutes, 1, 100_800);
}

/// <summary>
/// The retention rule for <c>dbo.HealthChecks</c>. Health rows are small and the dashboard draws
/// them for months, so they keep far more raw history than a metric does - and one chain, because
/// every target is the same kind of question.
/// </summary>
public sealed class HealthRetentionOptions
{
    public bool Enabled { get; set; } = true;

    public int RawRetentionMinutes { get; set; } = 48 * 60;

    /// <summary>Empty means <see cref="EffectiveLevels"/>, the built-in default, is in force.</summary>
    public List<RollupLevel> Levels { get; set; } = new();

    /// <summary>The layers in force: the configured ones, or the built-in default when none are.</summary>
    public IReadOnlyList<RollupLevel> EffectiveLevels => Levels.Count == 0 ? DefaultLevels : Levels;

    public static IReadOnlyList<RollupLevel> DefaultLevels { get; } = new List<RollupLevel>
    {
        new RollupLevel { BucketMinutes = 60, RetentionDays = 180 }
    };

    public int EffectiveRawRetentionMinutes(int minimumRawMinutes) =>
        Math.Max(Math.Clamp(RawRetentionMinutes, 1, 100_800), Math.Max(1, minimumRawMinutes));
}