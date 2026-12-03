using Web.Monitoring.Configuration;
using Web.Monitoring.Retention;
using Web.Monitoring.Storage;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// The planner is where a retention policy becomes work, and the place a bug would either lose
/// data (deleting raw rows that were never summarised) or fill the disk (never deleting anything).
/// Both halves are pinned here, and both are pinned against the shipped default policy, because
/// that policy - not a hand-written one - is what runs on the server.
/// </summary>
public class CompactionPlannerTests
{
    private static readonly DateTime Now = new(2024, 6, 17, 12, 0, 0, DateTimeKind.Utc);

    private static CompactionPlanner Planner(RetentionOptions? retention = null, StorageOptions? storage = null) =>
        new(
            new RetentionPolicyEngine(() => retention ?? new RetentionOptions()),
            storage ?? new StorageOptions());

    /// <summary>
    /// How many times <paramref name="needle"/> occurs in <paramref name="text"/>. Hand-rolled so
    /// the test does not depend on an overload of <c>string.Contains</c> that behaves differently
    /// between frameworks.
    /// </summary>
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

        // Nine rules, but eight of them share a chain and a cutoff with a sibling: three instant
        // rules merge into one job, three business rules into another, two route rules into a
        // third, the catch-all stands alone, and health is its own table.
        Assert.Equal(5, plan.Jobs.Count);
        Assert.Equal(4, plan.Jobs.Count(job => !job.IsHealth));
        Assert.Single(plan.Jobs, job => job.IsHealth);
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

        // The three business rules are merged, so the filter owns three patterns - and each one
        // after the first also excludes the rules that sit above it in the list. Six operands,
        // five exclusions between them: the first two rules are excluded twice each, the third
        // is not excluded at all because it is last.
        // Four operands for the first rule (its own pattern plus the three instant rules
        // above it), five for the second, six for the third: fifteen in one filter.
        Assert.Equal(15, business.NameFilterParameters.Count);
        Assert.Equal(2, CountOccurrences(business.NameFilterSql, " OR "));
        Assert.Equal(12, CountOccurrences(business.NameFilterSql, "NOT LIKE"));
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

        // Nine rules sit above it, so nine of its operands are NOT LIKE exclusions: without them
        // the catch-all would summarise and delete the business counters too, and the first job
        // to delete a raw row would leave the other one summarising a window it can no longer read.
        Assert.Equal(9, fallback.NameFilterParameters.Count);
        Assert.Equal("%", fallback.NameFilterParameters[0]);
        Assert.Equal(8, CountOccurrences(fallback.NameFilterSql, "NOT LIKE"));
        Assert.Contains("%[_]business[_]%", fallback.NameFilterParameters);
    }

    [Fact]
    public void RulesAboveClaimTheirMetricsFirst()
    {
        var business = Planner().Build(Now, CapacityLevel.Normal).Jobs.Single(job => job.Name.Contains("business"));

        // Each of the three business rules owns its own pattern and excludes every pattern
        // claimed before it in the list - the three instant rules first, then each sibling.
        // Four operands for the first, five for the second, six for the third.
        Assert.Equal(
            new[]
            {
                "%[_]business[_]%",                     // business; above it: the three instant rules
                "%[_]in[_]flight", "%[_]uptime[_]seconds", "%[_]process[_]%",
                "%[_]otp[_]%",                          // otp; above it: those three plus business
                "%[_]in[_]flight", "%[_]uptime[_]seconds", "%[_]process[_]%", "%[_]business[_]%",
                "%[_]subscription[_]%",                 // subscription; above it: those four plus otp
                "%[_]in[_]flight", "%[_]uptime[_]seconds", "%[_]process[_]%",
                "%[_]business[_]%", "%[_]otp[_]%"
            },
            business.NameFilterParameters);
    }

    [Fact]
    public void EveryLayerOfEveryRuleGetsItsOwnPurge()
    {
        var plan = Planner().Build(Now, CapacityLevel.Normal);

        // 3 instant rules x 1 layer + 3 business x 3 + 2 routes x 2 + 1 catch-all x 1 = 17 metric
        // purges, plus the health layer. Several of them ask for exactly the same thing, so they
        // are collapsed before the pass runs: running one DELETE twice would count the same rows
        // as deleted twice and make the journal lie about how much space was freed.
        Assert.Equal(17, plan.Purges.Count(purge => !purge.IsHealth));
        Assert.Single(plan.Purges, purge => purge.IsHealth);

        var daily = plan.Purges.First(purge => purge.BucketMinutes == 1440);
        Assert.Equal(365, daily.RetentionDays);
        Assert.Equal(Now.AddDays(-365), daily.ExpiresBeforeUtc);
        Assert.False(daily.IsHealth);

        // Five-minute buckets are the finest layer in the policy and exist for three rules at the
        // same expiry, which is one purge entry rather than three.
        var fiveMinute = plan.Purges.Where(purge => purge.BucketMinutes == 5).ToArray();
        Assert.Equal(3, fiveMinute.Length);
        Assert.All(fiveMinute, purge => Assert.Equal(14, purge.RetentionDays));
    }

    [Fact]
    public void AFairlyFullDatabaseShortensThePlanBeforeItRuns()
    {
        var plan = Planner().Build(Now, CapacityLevel.Trim);

        // At the trim rung the policy is halved: two days of raw business rows become one.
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
                    Levels = { new RollupLevel { BucketMinutes = 60, RetentionDays = 30 } }
                }
            }
        };

        var plan = Planner(options).Build(Now, CapacityLevel.Normal);
        var job = Assert.Single(plan.Jobs, candidate => !candidate.IsHealth);

        Assert.Equal("fallback [60]", job.Name);

        // The broken rule claimed nothing, so the catch-all still owns its metrics - and with only
        // itself in the list there is nothing to exclude.
        Assert.Single(job.NameFilterParameters);
        Assert.Contains(plan.Warnings, warning => warning.Contains("no usable layer"));
    }

    [Fact]
    public void ARuleWhoseLayerIsNotAMultipleOfTheOneBelowItIsDroppedWithAWarning()
    {
        var options = new RetentionOptions
        {
            Rules =
            {
                new RetentionRule
                {
                    Name = "ragged",
                    Pattern = "foo_*",
                    RawRetentionMinutes = 1440,
                    Levels =
                    {
                        new RollupLevel { BucketMinutes = 60, RetentionDays = 30 },
                        // 90 is not a whole multiple of 60, so a 60-minute summary would be split
                        // across two 90-minute buckets and the layers would stop adding up.
                        new RollupLevel { BucketMinutes = 90, RetentionDays = 365 }
                    }
                }
            }
        };

        var plan = Planner(options).Build(Now, CapacityLevel.Normal);

        Assert.DoesNotContain(plan.Warnings, warning => warning.Contains("disabled"));
        Assert.Contains(
            plan.Jobs.Select(job => job.Name),
            name => name.StartsWith("ragged"));
        Assert.Contains(plan.Warnings, warning => warning.Contains("not a multiple"));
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

        // Health keeps two days of raw rows and one summarised layer for half a year.
        Assert.Equal(Now.AddMinutes(-48 * 60), health.CutoffUtc);
        Assert.Equal(new[] { 60 }, health.BucketMinutesChain);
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
        var sql = MetricNameFilter.Build(new[] { OwnedPattern.Of("acme_business_%") }, out var parameters);

        Assert.Equal("(MetricName LIKE @n0)", sql);
        Assert.Equal(new[] { "acme_business_%" }, parameters);
    }

    [Fact]
    public void AnExclusionBecomesANotLikeClause()
    {
        var sql = MetricNameFilter.Build(
            new[] { OwnedPattern.Of("%", "acme_business_%", "acme_otp_%") },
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

        // The whole predicate is grouped, because it is spliced into a WHERE that already has
        // an AND in it: "a AND b OR c" would not mean what the job thinks it means.
        Assert.Equal(
            "((MetricName LIKE @n0) OR (MetricName LIKE @n1 AND MetricName NOT LIKE @n2))",
            sql);
        Assert.Equal(new[] { "a_%", "b_%", "a_%" }, parameters);
    }

    [Fact]
    public void TheSharedMatchAllConstantIsWhatTheHealthJobsUse()
    {
        Assert.Equal("1 = 1", MetricNameFilter.MatchAll);
    }
}