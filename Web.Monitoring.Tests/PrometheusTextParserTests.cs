using System.Text.Json;
using Web.Monitoring.Metrics;
using Web.Monitoring.Storage;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// The Prometheus exposition parser. It is the one part of the pipeline that was already good, so
/// it is the part that gets pinned rather than rewritten: a regression here turns every scrape into
/// silently missing series, which is the failure mode nobody notices until the chart is empty.
/// </summary>
public class PrometheusTextParserTests
{
    private static readonly DateTime CollectedAt = new(2024, 6, 17, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ReadsSamplesWithTheirTypeAndLabels()
    {
        const string exposition = """
            # HELP acme_http_requests_total Total requests.
            # TYPE acme_http_requests_total counter
            acme_http_requests_total{method="GET",status="200"} 123
            acme_http_requests_total{method="POST",status="500"} 7
            """;

        var result = PrometheusTextParser.Parse(exposition, CollectedAt);

        Assert.Equal(0, result.SkippedLines);
        Assert.Equal(2, result.Samples.Count);

        Assert.Equal("acme_http_requests_total", result.Samples[0].MetricName);
        Assert.Equal("counter", result.Samples[0].MetricType);
        Assert.Equal("""{"method":"GET","status":"200"}""", result.Samples[0].Labels);
        Assert.Equal(123d, result.Samples[0].Value);
        Assert.Equal(CollectedAt, result.Samples[0].CollectedAtUtc);

        Assert.Equal(7d, result.Samples[1].Value);
        Assert.Equal("""{"method":"POST","status":"500"}""", result.Samples[1].Labels);
    }

    [Fact]
    public void ASeriesWithoutLabelsStoresNoneRatherThanAnEmptyObject()
    {
        var result = PrometheusTextParser.Parse("acme_uptime_seconds 42\n", CollectedAt);

        var sample = Assert.Single(result.Samples);
        Assert.Null(sample.Labels);
        Assert.Null(sample.MetricType);
        Assert.Equal(42d, sample.Value);
    }

    [Fact]
    public void ATrailingTimestampIsIgnoredBecauseTheScrapeMomentIsStoredInstead()
    {
        var result = PrometheusTextParser.Parse("acme_uptime_seconds 42 1718620800000\n", CollectedAt);

        Assert.Equal(42d, Assert.Single(result.Samples).Value);
        Assert.Equal(CollectedAt, result.Samples[0].CollectedAtUtc);
    }

    [Fact]
    public void ANotANumberIsDroppedRatherThanStoredAsAValueThatCannotBeReadBack()
    {
        const string exposition = """
            acme_gauge NaN
            acme_infinite +Inf
            acme_finite 1.5
            """;

        var result = PrometheusTextParser.Parse(exposition, CollectedAt);

        // SQL Server FLOAT has no NaN and no infinity, so a stored one would come back as a
        // value no panel can plot and no query can compare.
        var sample = Assert.Single(result.Samples);
        Assert.Equal("acme_finite", sample.MetricName);
        Assert.Equal(2, result.SkippedLines);
    }

    [Fact]
    public void ASummaryFamilyResolvesForItsSumCountAndBucketSeries()
    {
        const string exposition = """
            # TYPE acme_http_request_duration_seconds summary
            acme_http_request_duration_seconds_sum 12.5
            acme_http_request_duration_seconds_count 30
            acme_http_request_duration_seconds_bucket{le="0.5"} 10
            """;

        var result = PrometheusTextParser.Parse(exposition, CollectedAt);

        Assert.Equal(3, result.Samples.Count);
        Assert.All(result.Samples, sample => Assert.Equal("summary", sample.MetricType));
        Assert.Equal("""{"le":"0.5"}""", result.Samples[2].Labels);
    }

    [Fact]
    public void ASpaceInsideAQuotedLabelDoesNotEndTheSeries()
    {
        var result = PrometheusTextParser.Parse("""acme_errors_total{route="/a b"} 3""", CollectedAt);

        var sample = Assert.Single(result.Samples);
        Assert.Equal("""{"route":"/a b"}""", sample.Labels);
        Assert.Equal(3d, sample.Value);
    }

    [Fact]
    public void ALinesThatAreNotSamplesAreCountedAsSkipped()
    {
        const string exposition = """
            this is not a metric
            acme_broken{method="GET" 5
            acme_ok 1
            """;

        var result = PrometheusTextParser.Parse(exposition, CollectedAt);

        Assert.Equal("acme_ok", Assert.Single(result.Samples).MetricName);
        Assert.Equal(2, result.SkippedLines);
    }

    [Fact]
    public void AnEmptyOrCommentOnlyScrapeProducesNoSamplesAndNoNoise()
    {
        Assert.Empty(PrometheusTextParser.Parse(string.Empty, CollectedAt).Samples);
        Assert.Empty(PrometheusTextParser.Parse("# HELP x y\n# TYPE x counter\n", CollectedAt).Samples);
        Assert.Equal(0, PrometheusTextParser.Parse("\n\n  \n", CollectedAt).SkippedLines);
    }

    [Fact]
    public void WholeScrapesShareOneTimestamp()
    {
        const string exposition = """
            metric_a 1
            metric_b 2
            metric_c 3
            """;

        var result = PrometheusTextParser.Parse(exposition, CollectedAt);

        Assert.Equal(3, result.Samples.Count);
        Assert.All(result.Samples, sample => Assert.Equal(CollectedAt, sample.CollectedAtUtc));
    }

    [Fact]
    public void AnEscapedQuoteInsideALabelValueIsUnescaped()
    {
        var result = PrometheusTextParser.Parse("""m{path="a\"b"} 1""", CollectedAt);

        var sample = Assert.Single(result.Samples);
        // The value holds a quote, so the labels JSON has to escape it and still be
        // readable. Deserialising is the assertion that matters; the exact characters
        // are an implementation detail of the serializer.
        using var document = JsonDocument.Parse(sample.Labels!);
        Assert.Equal("a\"b", document.RootElement.GetProperty("path").GetString());
    }
}