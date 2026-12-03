using Web.Monitoring.Storage;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// The bucket arithmetic the maintenance jobs are built on. These tests exist because the same
/// formula runs twice - once here and once as T-SQL - and a disagreement between the two would
/// summarise a row into a bucket the engine does not know about, silently and permanently.
/// </summary>
public class BucketMathTests
{
    private static readonly DateTime Now = new(2024, 6, 17, 10, 37, 12, DateTimeKind.Utc);

    [Fact]
    public void Floors_a_timestamp_to_the_start_of_its_hour()
    {
        Assert.Equal(
            new DateTime(2024, 6, 17, 10, 0, 0, DateTimeKind.Utc),
            BucketMath.FloorToBucket(Now, 60));
    }

    [Fact]
    public void Floors_a_timestamp_to_the_start_of_its_five_minute_bucket()
    {
        Assert.Equal(
            new DateTime(2024, 6, 17, 10, 35, 0, DateTimeKind.Utc),
            BucketMath.FloorToBucket(Now, 5));
    }

    [Fact]
    public void Floors_a_timestamp_to_utc_midnight_for_a_daily_bucket()
    {
        Assert.Equal(
            new DateTime(2024, 6, 17, 0, 0, 0, DateTimeKind.Utc),
            BucketMath.FloorToBucket(Now, 1440));
    }

    [Fact]
    public void The_epoch_belongs_to_the_first_bucket()
    {
        Assert.Equal(BucketMath.EpochUtc, BucketMath.FloorToBucket(BucketMath.EpochUtc, 60));
    }

    [Fact]
    public void A_timestamp_before_the_epoch_is_clamped_instead_of_going_negative()
    {
        var before = new DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(BucketMath.EpochUtc, BucketMath.FloorToBucket(before, 60));
    }

    [Fact]
    public void ATinyBucketIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BucketMath.FloorToBucket(Now, 0));
    }

    [Fact]
    public void ASpanIsAtLeastTheWidestBucketItHasToCover()
    {
        // A daily layer forces a daily span: a bucket must never be cut in half by a span edge.
        Assert.Equal(1440, BucketMath.SpanMinutes(widestBucketMinutes: 1440, minimumSpanMinutes: 60));
    }

    [Fact]
    public void ASpanIsRoundedUpToAWholeNumberOfTheWidestBucket()
    {
        Assert.Equal(60, BucketMath.SpanMinutes(widestBucketMinutes: 5, minimumSpanMinutes: 60));
        Assert.Equal(60, BucketMath.SpanMinutes(widestBucketMinutes: 15, minimumSpanMinutes: 60));
        Assert.Equal(60, BucketMath.SpanMinutes(widestBucketMinutes: 60, minimumSpanMinutes: 60));

        // 90 does not divide 60, so the span becomes 90 rather than a fraction of a bucket.
        Assert.Equal(90, BucketMath.SpanMinutes(widestBucketMinutes: 90, minimumSpanMinutes: 60));
    }

    [Fact]
    public void ASpanStartsOnABoundaryRatherThanWhereTheOldestRowHappensToBe()
    {
        Assert.Equal(
            new DateTime(2024, 6, 17, 10, 0, 0, DateTimeKind.Utc),
            BucketMath.AlignToSpan(Now, 60));

        Assert.Equal(
            new DateTime(2024, 6, 17, 0, 0, 0, DateTimeKind.Utc),
            BucketMath.AlignToSpan(Now, 1440));
    }

    [Fact]
    public void SpansCoverTheWholeRangeAndTheLastOneIsClipped()
    {
        var from = new DateTime(2024, 6, 17, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2024, 6, 17, 13, 30, 0, DateTimeKind.Utc);

        var spans = BucketMath.Spans(from, to, spanMinutes: 60, maxSpans: 10);

        Assert.Equal(4, spans.Count);
        Assert.Equal(from, spans[0].From);
        Assert.Equal(new DateTime(2024, 6, 17, 11, 0, 0, DateTimeKind.Utc), spans[0].To);
        Assert.Equal(new DateTime(2024, 6, 17, 13, 0, 0, DateTimeKind.Utc), spans[3].From);
        Assert.Equal(to, spans[3].To);
    }

    [Fact]
    public void SpansStopAtTheBudgetSoOnePassStaysBounded()
    {
        var from = new DateTime(2024, 6, 17, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(3);

        var spans = BucketMath.Spans(from, to, spanMinutes: 60, maxSpans: 10);

        Assert.Equal(10, spans.Count);
        Assert.Equal(72, BucketMath.CountSpans(from, to, 60));
    }

    [Fact]
    public void AnEmptyRangeProducesNoSpans()
    {
        var moment = new DateTime(2024, 6, 17, 10, 0, 0, DateTimeKind.Utc);

        Assert.Empty(BucketMath.Spans(moment, moment, 60, 10));
        Assert.Empty(BucketMath.Spans(moment, moment.AddMinutes(-5), 60, 10));
        Assert.Equal(0, BucketMath.CountSpans(moment, moment, 60));
    }

    [Fact]
    public void ASpanAlignedToTheEpochLandsOnTheSameEdgeWhenResumed()
    {
        // The property that makes a pass resumable: re-deriving the spans from the oldest
        // surviving row has to land on the same edges, or a crash would summarise a bucket twice.
        var from = new DateTime(2024, 6, 17, 3, 12, 0, DateTimeKind.Utc);
        var to = new DateTime(2024, 6, 17, 9, 0, 0, DateTimeKind.Utc);

        var first = BucketMath.Spans(from, to, 60, 100);
        var resumed = BucketMath.Spans(first[1].From, to, 60, 100);

        Assert.Equal(first[1].From, resumed[0].From);
        Assert.Equal(first[1].To, resumed[0].To);
    }

    [Fact]
    public void TimeRangeIsHalfOpen()
    {
        var span = new TimeRange(
            new DateTime(2024, 6, 17, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2024, 6, 17, 11, 0, 0, DateTimeKind.Utc));

        Assert.True(span.Contains(span.From));
        Assert.False(span.Contains(span.To));
        Assert.Equal(60, span.Minutes);
    }
}