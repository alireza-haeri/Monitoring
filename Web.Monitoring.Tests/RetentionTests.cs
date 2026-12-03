using Web.Monitoring.Configuration;
using Web.Monitoring.Retention;
using Web.Monitoring.Storage;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// Pattern matching and the resolved cutoffs. The matcher is hand-written rather than a regular
/// expression, so it gets tested like one: a wrong answer here decides which metrics keep two days
/// of raw rows and which keep an hour.
/// </summary>
public class WildcardMatcherTests
{
    [Theory]
    [InlineData("acme_business_*", "acme_business_operations_total", true)]
    [InlineData("acme_business_*", "acme_business_amount_rial_total", true)]
    [InlineData("acme_business_*", "acme_otp_verifications_total", false)]
    [InlineData("*_in_flight", "acme_http_requests_in_flight", true)]
    [InlineData("*_in_flight", "acme_http_requests_total", false)]
    [InlineData("acme_process_*", "acme_process_working_set_bytes", true)]
    [InlineData("*", "anything_at_all", true)]
    [InlineData("a*b*c", "axxbyyc", true)]
    [InlineData("a*c", "ac", true)]
    [InlineData("a*c", "abc", true)]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "abcd", false)]
    [InlineData("", "", true)]
    public void Matches_the_way_the_retention_patterns_are_written(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.IsMatch(pattern, value));
    }

    [Fact]
    public void MatchingIsCaseInsensitiveBecauseSqlServerComparesMetricNamesThatWay()
    {
        Assert.True(WildcardMatcher.IsMatch("ACME_BUSINESS_*", "acme_business_total"));
        Assert.True(WildcardMatcher.IsMatch("acme_business_*", "ACME_BUSINESS_TOTAL"));
    }

    [Fact]
    public void AMissingNameOrPatternNeverMatchesAnythingUnexpected()
    {
        Assert.False(WildcardMatcher.IsMatch(null, "acme_x"));
        Assert.False(WildcardMatcher.IsMatch("", "acme_x"));
        Assert.True(WildcardMatcher.IsMatch("*", null));
        Assert.True(WildcardMatcher.IsMatch(null, null));
        Assert.False(WildcardMatcher.IsMatch("acme_*", null));
    }

    [Theory]
    // The underscore is escaped because T-SQL reads a bare _ as "any single character".
    [InlineData("acme_business_*", "acme[_]business[_]%")]
    [InlineData("*", "%")]
    [InlineData("a_b", "a[_]b")]
    [InlineData("100%", "100[%]")]
    [InlineData("a[b", "a[[]b")]
    public void APatternBecomesTheSameThingInTSQL(string pattern, string expected)
    {
        // The engine decides in memory which rule owns a metric; the database deletes its rows.
        // If the two disagree, a metric is summarised by one rule and deleted by another.
        Assert.Equal(expected, WildcardMatcher.ToSqlLike(pattern));
    }

    [Fact]
    public void AnEmptyPatternBecomesAnEmptyOperand()
    {
        Assert.Equal(string.Empty, WildcardMatcher.ToSqlLike(null));
        Assert.Equal(string.Empty, WildcardMatcher.ToSqlLike(string.Empty));
    }
}

/// <summary>
/// The policy engine: which rule owns a metric, and what its cutoffs are right now - including
/// when the database is full enough that the policy has to shorten itself.
/// </summary>
public class RetentionPolicyEngineTests
{
    private static readonly DateTime Now = new(2024, 6, 17, 12, 0, 0, DateTimeKind.Utc);

    private static RetentionPolicyEngine Engine(RetentionOptions? options = null) =>
        new(() => options ?? new RetentionOptions());

    [Theory]
    [InlineData("acme_business_operations_total", "business")]
    [InlineData("acme_otp_verifications_total", "business")]
    [InlineData("acme_subscription_payments_submitted_total", "business")]
    [InlineData("acme_http_requests_in_flight", "instant")]
    [InlineData("acme_uptime_seconds", "instant")]
    [InlineData("acme_process_working_set_bytes", "instant")]
    [InlineData("acme_http_route_requests_total", "routes")]
    [InlineData("acme_db_commands_by_source_total", "routes")]
    [InlineData("some_metric_nobody_configured", "default")]
    public void TheFirstMatchingRuleOwnsTheMetric(string metricName, string expectedRule)
    {
        Assert.Equal(expectedRule, Engine().MatchOrFallback(metricName).Name);
    }

    [Fact]
    public void AMissingMetricNameMatchesNothing()
    {
        Assert.Null(Engine().Match(null));
        Assert.Null(Engine().Match("   "));
    }

    [Fact]
    public void TheDefaultChainKeepsTwoDaysOfRawBusinessCountersAndAYearOfDailyTotals()
    {
        var rule = Engine().ResolveAll(Now, CapacityLevel.Normal).First(candidate => candidate.Name == "business");

        Assert.Equal(2 * 1440, rule.RawRetentionMinutes);
        Assert.Equal(Now.AddMinutes(-2 * 1440), rule.RawCutoffUtc);
        Assert.Equal(new[] { 5, 60, 1440 }, rule.Levels.Select(level => level.BucketMinutes).ToArray());
        Assert.Equal(new[] { 14, 90, 365 }, rule.Levels.Select(level => level.RetentionDays).ToArray());
        Assert.Equal(Now.AddDays(-14), rule.Levels[0].ExpiresBeforeUtc);
        Assert.Equal(Now.AddDays(-90), rule.Levels[1].ExpiresBeforeUtc);
        Assert.Equal(Now.AddDays(-365), rule.Levels[2].ExpiresBeforeUtc);
    }

    [Fact]
    public void AnInstantaneousGaugeIsOnlyInterestingWhileItIsHappening()
    {
        var rule = Engine().ResolveAll(Now, CapacityLevel.Normal).First(candidate => candidate.Name == "instant");

        Assert.Equal(60, rule.RawRetentionMinutes);
        Assert.Equal(Now.AddMinutes(-60), rule.RawCutoffUtc);
        Assert.Equal(new[] { 60 }, rule.Levels.Select(level => level.BucketMinutes).ToArray());
        Assert.Equal(2, rule.Levels[0].RetentionDays);
    }

    [Fact]
    public void TheRawFloorAppliesWhileTheDatabaseIsInsideItsBudget()
    {
        var options = new RetentionOptions
        {
            MinimumRawMinutes = 30,
            Rules =
            {
                new RetentionRule
                {
                    Name = "tiny",
                    Pattern = "*",
                    RawRetentionMinutes = 5,
                    Levels = { new RollupLevel(60, 30) }
                }
            }
        };

        var rule = Engine(options).ResolveAll(Now, CapacityLevel.Normal).Single();

        // Five minutes of raw history is not a history; the floor lifts it to thirty.
        Assert.Equal(30, rule.RawRetentionMinutes);
    }

    [Theory]
    [InlineData(CapacityLevel.Normal, 2880, 14, 90, 365)]
    [InlineData(CapacityLevel.CompactEarly, 2880, 14, 90, 365)]
    [InlineData(CapacityLevel.Trim, 1440, 7, 45, 182)]
    [InlineData(CapacityLevel.HealthOnly, 720, 3, 22, 91)]
    [InlineData(CapacityLevel.Emergency, 288, 1, 9, 36)]
    public void AFullDatabaseShortensThePolicyLongestLivesFirst(string level, int rawMinutes, int days14, int days90, int days365)
    {
        var rule = Engine().ResolveAll(Now, level).First(candidate => candidate.Name == "business");

        Assert.Equal(rawMinutes, rule.RawRetentionMinutes);
        Assert.Equal(days14, rule.Levels[0].RetentionDays);
        Assert.Equal(days90, rule.Levels[1].RetentionDays);
        Assert.Equal(days365, rule.Levels[2].RetentionDays);
    }

    [Fact]
    public void TighteningCanBeRefusedSoHistoryIsNeverLostWithoutAHumanAgreeing()
    {
        var options = new RetentionOptions { TightenUnderPressure = false };

        var rule = Engine(options).ResolveAll(Now, CapacityLevel.Emergency).First(candidate => candidate.Name == "business");

        Assert.Equal(2880, rule.RawRetentionMinutes);
        Assert.Equal(365, rule.Levels[2].RetentionDays);
    }

    [Fact]
    public void TheEmergencyRungIsTheOnlyOneAllowedBelowTheRawFloor()
    {
        var options = new RetentionOptions
        {
            MinimumRawMinutes = 30,
            Rules =
            {
                new RetentionRule
                {
                    Name = "tiny",
                    Pattern = "*",
                    RawRetentionMinutes = 60,
                    Levels = { new RollupLevel(60, 30) }
                }
            }
        };

        Assert.Equal(30, Engine(options).ResolveAll(Now, CapacityLevel.Trim).Single().RawRetentionMinutes);
        Assert.Equal(6, Engine(options).ResolveAll(Now, CapacityLevel.Emergency).Single().RawRetentionMinutes);
    }

    [Fact]
    public void ALayerThatIsNotAMultipleOfTheOneBelowItIsDroppedAndReported()
    {
        var options = new RetentionOptions
        {
            Rules =
            {
                new RetentionRule
                {
                    Name = "broken",
                    Pattern = "*",
                    RawRetentionMinutes = 1440,
                    Levels =
                    {
                        new RollupLevel(60, 30),
                        new RollupLevel(90, 60)
                    }
                }
            }
        };

        var rule = Engine(options).ResolveAll(Now, CapacityLevel.Normal).Single();

        Assert.Equal(new[] { 60 }, rule.Levels.Select(level => level.BucketMinutes).ToArray());
        Assert.NotNull(rule.Warning);
        Assert.Contains("90-minute", rule.Warning);
    }

    [Fact]
    public void HealthKeepsFarMoreRawHistoryThanAMetricDoes()
    {
        var health = Engine().ResolveHealth(Now, CapacityLevel.Normal);

        Assert.NotNull(health);
        Assert.True(health!.IsHealth);
        Assert.Equal(48 * 60, health.RawRetentionMinutes);
        Assert.Equal(Now.AddHours(-48), health.RawCutoffUtc);
        Assert.Equal(new[] { 60 }, health.Levels.Select(level => level.BucketMinutes).ToArray());
        Assert.Equal(180, health.Levels[0].RetentionDays);
    }

    [Fact]
    public void HealthRetentionCanBeSwitchedOff()
    {
        var options = new RetentionOptions();
        options.HealthChecks.Enabled = false;

        Assert.Null(Engine(options).ResolveHealth(Now, CapacityLevel.Normal));
    }

    [Fact]
    public void TheSqlLikeFormOfAPatternIsCarriedAlongsideIt()
    {
        var rule = Engine().ResolveAll(Now, CapacityLevel.Normal).First(candidate => candidate.Pattern == "*_business_*");

        Assert.Equal("%[_]business[_]%", rule.SqlLikePattern);
    }

    [Fact]
    public void ConfiguredRulesReplaceTheDefaultsRatherThanSittingOnTopOfThem()
    {
        // Configuration binding appends to a list that already has items, so the defaults live
        // behind EffectiveRules and an empty configured list means "use the defaults".
        var options = new RetentionOptions();
        Assert.Equal(9, options.EffectiveRules.Count);

        options.Rules.Add(new RetentionRule { Name = "only", Pattern = "*", RawRetentionMinutes = 120 });

        Assert.Single(options.EffectiveRules);
        Assert.Equal("only", Engine(options).MatchOrFallback("whatever").Name);
    }
}