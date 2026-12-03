using Web.Monitoring.Configuration;
using Web.Monitoring.Storage;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// The ladder that turns "the database is 91% full" into an action. It is pure arithmetic on
/// purpose, because the alternative is a bug that only appears in production, at three in the
/// morning, on a database that is already full.
/// </summary>
public class CapacityLadderTests
{
    private static readonly DateTime MeasuredAt = new(2024, 6, 17, 10, 0, 0, DateTimeKind.Utc);

    private static CapacityOptions Options() => new()
    {
        BudgetTargetPercent = 75m,
        CompactEarlyPercent = 75,
        TrimPercent = 85,
        HealthOnlyPercent = 93,
        EmergencyPercent = 97
    };

    [Theory]
    [InlineData(0, CapacityLevel.Normal)]
    [InlineData(48.8, CapacityLevel.Normal)]
    [InlineData(74.9, CapacityLevel.Normal)]
    [InlineData(75, CapacityLevel.CompactEarly)]
    [InlineData(84.9, CapacityLevel.CompactEarly)]
    [InlineData(85, CapacityLevel.Trim)]
    [InlineData(92.9, CapacityLevel.Trim)]
    [InlineData(93, CapacityLevel.HealthOnly)]
    [InlineData(96.9, CapacityLevel.HealthOnly)]
    [InlineData(97, CapacityLevel.Emergency)]
    [InlineData(100, CapacityLevel.Emergency)]
    public void EachRungIsReachedAtItsThreshold(double percent, string expected)
    {
        Assert.Equal(expected, CapacityLadder.EvaluateLevel(percent, Options()));
    }

    [Fact]
    public void AMetricWriteIsAllowedBelowTheHealthOnlyRung()
    {
        Assert.True(CapacityLevel.AllowsMetricWrites(CapacityLevel.Normal));
        Assert.True(CapacityLevel.AllowsMetricWrites(CapacityLevel.CompactEarly));
        Assert.True(CapacityLevel.AllowsMetricWrites(CapacityLevel.Trim));
        Assert.False(CapacityLevel.AllowsMetricWrites(CapacityLevel.HealthOnly));
        Assert.False(CapacityLevel.AllowsMetricWrites(CapacityLevel.Emergency));
        // Unknown is not paused: before the first measurement the monitor has to write, or it
        // would store nothing at all until the capacity engine has run once.
        Assert.True(CapacityLevel.AllowsMetricWrites(null));
    }

    [Fact]
    public void TheBudgetIsTheShareOfTheCeilingTheConfigurationNames()
    {
        var options = Options();

        var snapshot = CapacityLadder.Evaluate(
            "monitoring",
            new CapacityMeasurements(UsedMb: 500, DataFileMb: 600, MaxFileMb: 1024, MaxIsUnlimited: false, LogFileMb: 64),
            options,
            MeasuredAt);

        Assert.Equal(1024, snapshot.MaxMb);
        Assert.Equal(768, snapshot.BudgetMb);
        Assert.Equal(48.8, snapshot.UsedPercentOfMax);
        Assert.Equal(65.1, snapshot.UsedPercentOfBudget);
        Assert.Equal(268, snapshot.HeadroomMb);
        Assert.Equal(CapacityLevel.Normal, snapshot.Level);
        Assert.Equal(MeasuredAt, snapshot.MeasuredAtUtc);
    }

    [Fact]
    public void AConfiguredCeilingWinsOverWhatTheFileCouldGrowTo()
    {
        var options = Options();
        options.MaxDatabaseSizeMb = 500;

        var snapshot = CapacityLadder.Evaluate(
            "db",
            new CapacityMeasurements(UsedMb: 500, DataFileMb: 600, MaxFileMb: 1024, MaxIsUnlimited: false, LogFileMb: 64),
            options,
            MeasuredAt);

        Assert.Equal(500, snapshot.MaxMb);
        Assert.Equal(375, snapshot.BudgetMb);
        Assert.Equal(100, snapshot.UsedPercentOfMax);
        Assert.Equal(CapacityLevel.Emergency, snapshot.Level);
        Assert.Contains(snapshot.Notes, note => note.Contains("caps this monitor at 500 MB"));
    }

    [Fact]
    public void AFileWithNoGrowthLimitUsesTheConfiguredCeiling()
    {
        var options = Options();
        options.MaxDatabaseSizeMb = 2048;

        var snapshot = CapacityLadder.Evaluate(
            "db",
            new CapacityMeasurements(UsedMb: 100, DataFileMb: 100, MaxFileMb: 0, MaxIsUnlimited: true, LogFileMb: 8),
            options,
            MeasuredAt);

        Assert.Equal(2048, snapshot.MaxMb);
        Assert.Equal(1536, snapshot.BudgetMb);
        Assert.Contains(snapshot.Notes, note => note.Contains("no growth limit"));
    }

    [Fact]
    public void AFileWithNoGrowthLimitAndNoCeilingSaysSoInsteadOfGuessing()
    {
        // Inventing a number here is exactly what the design forbids: the ladder would then be
        // measured against a fiction, and the operator would never learn a ceiling is missing.
        var snapshot = CapacityLadder.Evaluate(
            "db",
            new CapacityMeasurements(UsedMb: 900, DataFileMb: 900, MaxFileMb: 0, MaxIsUnlimited: true, LogFileMb: 8),
            Options(),
            MeasuredAt);

        Assert.Equal(0, snapshot.MaxMb);
        Assert.Equal(0, snapshot.BudgetMb);
        Assert.Equal(0, snapshot.UsedPercentOfMax);
        Assert.Equal(CapacityLevel.Normal, snapshot.Level);
        Assert.Contains(snapshot.Notes, note => note.Contains("Capacity:MaxDatabaseSizeMb"));
    }

    [Fact]
    public void ThresholdsAreSortedSoAHandEditedOrderCannotInvertTheLadder()
    {
        var options = Options();
        options.CompactEarlyPercent = 97;
        options.TrimPercent = 75;
        options.HealthOnlyPercent = 93;
        options.EmergencyPercent = 85;

        var (compactEarly, trim, healthOnly, emergency) = options.OrderedThresholds;

        Assert.Equal(75, compactEarly);
        Assert.Equal(85, trim);
        Assert.Equal(93, healthOnly);
        Assert.Equal(97, emergency);

        // And the ladder still climbs in the right order: 80% is above the 75 rung and below
        // the 85 one, whichever order the four were typed in.
        Assert.Equal(CapacityLevel.CompactEarly, CapacityLadder.EvaluateLevel(80, options));
    }

    [Fact]
    public void BudgetPercentIsClampedIntoARangeThatMakesSense()
    {
        var options = Options();
        options.BudgetTargetPercent = 500m;

        Assert.Equal(99m, options.EffectiveBudgetTargetPercent);

        options.BudgetTargetPercent = 0m;
        Assert.Equal(10m, options.EffectiveBudgetTargetPercent);
    }

    [Fact]
    public void HeadroomNeverGoesNegative()
    {
        var snapshot = CapacityLadder.Evaluate(
            "db",
            new CapacityMeasurements(UsedMb: 1000, DataFileMb: 1000, MaxFileMb: 1024, MaxIsUnlimited: false, LogFileMb: 8),
            Options(),
            MeasuredAt);

        Assert.Equal(0, snapshot.HeadroomMb);
        Assert.True(snapshot.OverBudget);
    }

    [Fact]
    public void EveryRungHasAReasonThatCanBeRead()
    {
        foreach (var level in new[]
                 {
                     CapacityLevel.Normal, CapacityLevel.CompactEarly, CapacityLevel.Trim,
                     CapacityLevel.HealthOnly, CapacityLevel.Emergency
                 })
        {
            Assert.False(string.IsNullOrWhiteSpace(CapacityLevel.Describe(level)));
        }

        Assert.Equal(0, CapacityLevel.Rank(CapacityLevel.Normal));
        Assert.True(CapacityLevel.Rank(CapacityLevel.Emergency) > CapacityLevel.Rank(CapacityLevel.Trim));
    }
}