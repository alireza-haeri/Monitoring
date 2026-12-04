using Microsoft.Extensions.Logging;
using Web.Monitoring.Diagnostics;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// A monitor whose database is unreachable fails forever, and the log used to say so forever at
/// full volume: one sixty-line stack trace per probe per interval. These are the rules that keep a
/// standing fault to a line or two without ever letting it disappear completely.
/// </summary>
public sealed class FaultLogTests : IDisposable
{
    private readonly RecordingLogger _logger = new();
    private readonly TimeSpan _previousRepeatAfter = FaultLog.RepeatAfter;

    public FaultLogTests() => FaultLog.Reset();

    public void Dispose()
    {
        FaultLog.RepeatAfter = _previousRepeatAfter;
        FaultLog.Reset();
    }

    [Fact]
    public void TheFirstFailureIsReportedInFull()
    {
        FaultLog.Report(_logger, "probe", new TimeoutException("nothing answered"), "Probe {Probe} failed.", "api");

        var entry = Assert.Single(_logger.Errors);
        Assert.Contains("failed", entry.Message);
        Assert.IsType<TimeoutException>(entry.Exception);
        Assert.Equal(1, FaultLog.CountOf("probe"));
        Assert.True(FaultLog.IsFailing("probe"));
    }

    [Fact]
    public void TheSameFailureDoesNotFillTheLog()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            FaultLog.Report(_logger, "probe", new TimeoutException("nothing answered"), "Probe failed.");
        }

        // One full report and forty-nine debug lines nobody has to read: that is the whole point.
        Assert.Single(_logger.Errors);
        Assert.Equal(49, _logger.Debugs.Count);
        Assert.Empty(_logger.Warnings);
    }

    [Fact]
    public void AFaultThatPersistsRemindsOncePerQuietPeriod()
    {
        FaultLog.RepeatAfter = TimeSpan.Zero;

        FaultLog.Report(_logger, "probe", new TimeoutException("nothing answered"), "Probe failed.");
        FaultLog.Report(_logger, "probe", new TimeoutException("nothing answered"), "Probe failed.");

        // The first was the full report; the second is the reminder carrying how long it has run.
        Assert.Single(_logger.Errors);
        Assert.Contains(_logger.Warnings, warning => warning.Message.Contains("has been failing"));
        Assert.Equal(2, FaultLog.CountOf("probe"));
    }

    [Fact]
    public void ADifferentFailureIsReportedAgainHoweverRecently()
    {
        FaultLog.Report(_logger, "probe", new TimeoutException("nothing answered"), "Probe failed.");
        FaultLog.Report(_logger, "probe", new StandingFault("the server went away"), "Probe failed.");

        // A timeout and a dead server are two problems, and silencing the second because the first
        // was just reported would hide the one that explains the other.
        Assert.Equal(2, _logger.Errors.Count);
        Assert.Contains(_logger.Errors, entry => entry.Exception is StandingFault);
    }

    [Fact]
    public void TwoLoopsFailingForTheSameReasonAreKeptApart()
    {
        FaultLog.Report(_logger, "probe:api", new TimeoutException("nothing answered"), "Failed.");
        FaultLog.Report(_logger, "probe:ui", new TimeoutException("nothing answered"), "Failed.");

        Assert.Equal(2, _logger.Errors.Count);
        Assert.True(FaultLog.IsFailing("probe:api"));
        Assert.True(FaultLog.IsFailing("probe:ui"));
    }

    [Fact]
    public void RecoveryIsSaidOutLoud()
    {
        FaultLog.Report(_logger, "probe", new TimeoutException("nothing answered"), "Probe failed.");
        FaultLog.Report(_logger, "probe", new TimeoutException("nothing answered"), "Probe failed.");

        FaultLog.Recovered(_logger, "probe");

        // A fault that stops being logged is indistinguishable from one nobody fixed, so the
        // success path has to say it ended and how long it lasted.
        Assert.Contains(_logger.Infos, info => info.Message.Contains("recovered"));
        Assert.False(FaultLog.IsFailing("probe"));
        Assert.Equal(0, FaultLog.CountOf("probe"));
    }

    [Fact]
    public void RecoveringSomethingThatWasNeverBrokenSaysNothing()
    {
        FaultLog.Recovered(_logger, "probe");

        Assert.Empty(_logger.Infos);
    }

    [Fact]
    public void AKeyIsRequired()
    {
        Assert.ThrowsAny<ArgumentException>(() => FaultLog.Report(_logger, "  ", new Exception("x"), "x"));
        Assert.Throws<ArgumentNullException>(() => FaultLog.Report(null!, "probe", new Exception("x"), "x"));
    }

    /// <summary>
    /// Stands in for the logger so the test can count what would have reached the console rather
    /// than reading it back out of a file.
    /// </summary>
    private sealed class RecordingLogger : ILogger
    {
        public List<(string Message, Exception? Exception)> Errors { get; } = new();
        public List<(string Message, Exception? Exception)> Warnings { get; } = new();
        public List<(string Message, Exception? Exception)> Infos { get; } = new();
        public List<(string Message, Exception? Exception)> Debugs { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var entry = (formatter(state, exception), exception);

            switch (logLevel)
            {
                case LogLevel.Error:
                    Errors.Add(entry);
                    break;
                case LogLevel.Warning:
                    Warnings.Add(entry);
                    break;
                case LogLevel.Information:
                    Infos.Add(entry);
                    break;
                case LogLevel.Debug:
                case LogLevel.Trace:
                    Debugs.Add(entry);
                    break;
            }
        }
    }

    /// <summary>
    /// A second, distinct exception type, because the signature the collapse is built on includes
    /// the type: a test that used one type throughout could not show that a changed failure is
    /// reported again.
    /// </summary>
    private sealed class StandingFault : Exception
    {
        public StandingFault(string message)
            : base(message)
        {
        }
    }
}