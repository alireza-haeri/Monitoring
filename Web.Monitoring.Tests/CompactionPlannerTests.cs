using Web.Monitoring.Configuration;
using Web.Monitoring.Retention;
using Web.Monitoring.Storage;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// The planner is where a retention policy becomes work, and the place a bug would either lose
/// data (deleting raw rows that were never summarised) or fill the disk (never deleting anything).
/// Both halves are pinned here.
/// </summary>
public class CompactionPlannerTests
{
    private static readonly DateTime Now = new(2024, 6, 17, 12, 0, 0, DateTimeKind.Utc);

    private static CompactionPlanner Planner(RetentionOptions? retention = null, StorageOptions? storage = null) =>
        new(
            new RetentionPolicyEngine(() => retention ?? new RetentionOptions()),
            storage ?? new StorageOptions());

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = text.IndexOf(needle, StringComparison.Ordinal);

        while (index >= 0)
        {
            count++;
            index = text.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
        }

        return count;
    }

    [Fact]
    public void TheDefaultPolicyBecomesOneJobPerDistinctChainAndCutoff()
    {
        var plan = Planner().Build(Now, CapacityLevel.Normal);

        // Three instant rules share a chain and a cutoff, three business rules do, two route rules
        // do, the catch-all is alone, and health is its own table.
        Assert.Equal(5, plan.Jobs.Count);
        Assert.Equal(4, plan.Jobs.Count(job => !job.IsHealth));
        Assert.Single(plan.Jobs.Where(job => job.IsHealth));
        Assert.True(plan.HasWork);
        Assert.Equal(CapacityLevel.Normal, plan.CapacityLevel);
        Assert.Equal(Now, plan.PlannedAtUtc);
    }

    [Fact]
    public void RulesSharingAChainAndACutoffAreSummarisedInOnePass()
    {
        var business = Planner().Build(Now, CapacityLevel.Normal).Jobs.Single(job => job.Name.Contains("business"));

        Assert.Equal(new[] { 5, 60, 1440 }, business.BucketMinutesChain);
        Assert.Equal(Now.AddMinutes(-2 * 1440), business.CutoffUtc);

        // A daily layer forces a daily span: no bucket may be cut in half by a span edge.
        Assert.Equal(1440, business.SpanMinutes);

        Assert.Contains("+", business.Name);
        Assert.Equal(6, business.NameFilterParameters.Count);
        Assert.Equal(2, CountOccurrences(business.NameFilterSql, " OR "));
    }

    [Fact]
    public void ASpanIsAlwaysAWholeNumberOfTheWidestBucket()
    {
        var jobs = Planner().Build(Now, CapacityLevel.Normal).Jobs;

        Assert.Equal(60, jobs.Single(job => job.Name.StartsWith("instant")).SpanMinutes);
        Assert.Equal(1440, jobs.Single(job => job.Name.StartsWith("business")).SpanMinutes);
        Assert.Equal(60, jobs.Single(job => job.Name.StartsWith("routes")).SpanMinutes);
        Assert.Equal(60, jobs.Single(job => job.Name.StartsWith("health")).SpanMinutes);
    }

    [Fact]
    public void TheCatchAllRuleOnlyOwnsWhatNoOtherRuleClaimed()
    {
        var fallback = Planner().Build(Now, CapacityLevel.Normal).Jobs.Single(job => job.Name.StartsWith("default"));

        // Eight rules sit above it, so eight of its parameters are NOT LIKE operands: without
        // them the catch-all would summarise and delete the business counters too, and the first
        // job to delete a raw row would leave the other one summarising a window it cannot read.
        Assert.Equal(9, fallback.NameFilterParameters.Count);
        Assert.Equal("%", fallback.NameFilterParameters[0]);
        Assert.Contains("NOT LIKE", fallback.NameFilterSql);
        Assert.Contains("sample_business_%", fallback.NameFilterParameters);
    }

    [Fact]
    public void RulesAboveClaimTheirMetricsFirst()
    {
        var business = Planner().Build(Now, CapacityLevel.Normal).Jobs.Single(job => job.Name.Contains("business"));

        // The three business rules are merged into one job, and each one after the first excludes
        // the rules above it. That is what stops two owners from deleting the same raw row: the
        // parameters read [own, own, excluded, own, excluded, excluded] in order.
        Assert.Equal(
            new[]
            {
                "sample_business_%",
                "sample_otp_%",
                "sample_business_%",
                "sample_subscription_%",
                "sample_business_%",
                "sample_otp_%"
            },
            business.NameFilterParameters);
    }

    [Fact]
    public void EveryLayerOfEveryRuleGetsItsOwnPurge()
    {
        var plan = Planner().Build(Now, CapacityLevel.Normal);

        // 3 instant x 1 layer + 3 business x 3 layers + 2 routes x 2 layers + 1 catch-all x 1
        // layer + 1 health x 1 layer.
        Assert.Equal(18, plan.Purges.Count);
        Assert.Equal(3, plan.Purges.Count(purge => purge.BucketMinutes == 5));
        Assert.Single(plan.Purges.Where(purge => purge.IsHealth));

        var daily = plan.Purges.First(purge => purge.BucketMinutes == 1440);
        Assert.Equal(365, daily.RetentionDays);
        Assert.Equal(Now.AddDays(-365), daily.ExpiresBeforeUtc);
        Assert.False(daily.IsHealth);
    }

    [Fact]
    public void AFairlyFullDatabaseShortensThePlanBeforeItRuns()
    {
        var plan = Planner().Build(Now, CapacityLevel.Trim);

        var business = plan.Jobs.Single(job => job.Name.Contains("business"));
        Assert.Equal(Now.AddMinutes(-1440), business.CutoffUtc);

        Assert.All(
            plan.Purges.Where(purge => purge.BucketMinutes == 5),
            purge => Assert.Equal(7, purge.RetentionDays));

        Assert.Equal(CapacityLevel.Trim, plan.CapacityLevel);
    }

    [Fact]
    public void ARuleWithNoUsableLayerIsSkippedRatherThanApplied()
    {
        var options = new RetentionOptions
        {
            Rules =
            {
                // A rule whose chain collapsed. Deleting its raw rows would destroy data that was
                // never summarised, so it is left alone and reported.
                new RetentionRule { Name = "broken", Pattern = "foo_*", RawRetentionMinutes = 60 },
                new RetentionRule
                {
                    Name = "fallback",
                    Pattern = "*",
                    RawRetentionMinutes = 1440,
                    Levels = { new RollupLevel(60, 30) }
                }
            }
        };

        var plan = Planner(options).Build(Now, CapacityLevel.Normal);
        var job = Assert.Single(plan.Jobs.Where(candidate => !candidate.IsHealth));

        Assert.Equal("fallback [60]", job.Name);

        // The broken rule claimed nothing, so the catch-all still owns its metrics.
        Assert.Single(job.NameFilterParameters);
        Assert.Contains(plan.Warnings, warning => warning.Contains("no usable layer"));
    }

    [Fact]
    public void DisablingRetentionLeavesNothingToDo()
    {
        var plan = Planner(new RetentionOptions { Enabled = false }).Build(Now, CapacityLevel.Emergency);

        Assert.Empty(plan.Jobs);
        Assert.Empty(plan.Purges);
        Assert.False(plan.HasWork);
        Assert.Contains(plan.Warnings, warning => warning.Contains("disabled"));
    }

    [Fact]
    public void AMetricFilterNeverEndsUpEmptyForAMetricJob()
    {
        foreach (var job in Planner().Build(Now, CapacityLevel.Normal).Jobs.Where(job => !job.IsHealth))
        {
            Assert.NotEqual(MetricNameFilter.MatchAll, job.NameFilterSql);
            Assert.Contains("MetricName LIKE", job.NameFilterSql);
        }
    }

    [Fact]
    public void TheHealthJobHasNoNameFilterBecauseEveryTargetIsOneChain()
    {
        var health = Planner().Build(Now, CapacityLevel.Normal).Jobs.Single(job => job.IsHealth);

        Assert.Equal(MetricNameFilter.MatchAll, health.NameFilterSql);
        Assert.Empty(health.NameFilterParameters);
        Assert.Equal(Now.AddMinutes(-48 * 60), health.CutoffUtc);
    }
}

/// <summary>
/// The predicate that decides which series a job owns. Small, and load-bearing: get it wrong and
/// two jobs delete the same rows, or a metric is never cleaned up at all.
/// </summary>
public class MetricNameFilterTests
{
    [Fact]
    public void NoPatternsMeansEveryRowOfTheTable()
    {
        var sql = MetricNameFilter.Build(Array.Empty<OwnedPattern>(), out var parameters);

        Assert.Equal(MetricNameFilter.MatchAll, sql);
        Assert.Empty(parameters);
    }

    [Fact]
    public void OnePatternBecomesOnePlaceholder()
    {
        var sql = MetricNameFilter.Build(new[] { OwnedPattern.Of("sample_business_%") }, out var parameters);

        Assert.Equal("(MetricName LIKE @n0)", sql);
        Assert.Equal(new[] { "sample_business_%" }, parameters);
    }

    [Fact]
    public void AnExclusionBecomesANotLikeClause()
    {
        var sql = MetricNameFilter.Build(
            new[] { OwnedPattern.Of("%", "sample_business_%", "sample_otp_%") },
            out var parameters);

        Assert.Equal(
            "(MetricName LIKE @n0 AND MetricName NOT LIKE @n1 AND MetricName NOT LIKE @n2)",
            sql);
        Assert.Equal(3, parameters.Count);
    }

    [Fact]
    public void SeveralOwnersAreOredTogetherAndNumberedInOrder()
    {
        var sql = MetricNameFilter.Build(
            new[]
            {
                OwnedPattern.Of("a_%"),
                OwnedPattern.Of("b_%", "a_%")
            },
            out var parameters);

        Assert.Equal("(MetricName LIKE @n0) OR (MetricName LIKE @n1 AND MetricName NOT LIKE @n2)", sql);
        Assert.Equal(new[] { "a_%", "b_%", "a_%" }, parameters);
    }

    [Fact]
    public void TheSharedMatchAllConstantIsWhatTheHealthJobsUse()
    {
        Assert.Equal("1 = 1", MetricNameFilter.MatchAll);
    }
}