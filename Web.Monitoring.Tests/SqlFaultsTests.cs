using Web.Monitoring.Storage;
using Xunit;

namespace Web.Monitoring.Tests;

/// <summary>
/// Recognising "the database is out of room". The previous build keyed its emergency cleanup on a
/// single error number that production never threw, so the escape hatch never fired and a full
/// database was reported as a mystery for weeks. These are the cases that must be caught, and the
/// ones that must not be.
/// </summary>
public class SqlFaultsTests
{
    [Theory]
    [InlineData(1101)]
    [InlineData(1105)]
    [InlineData(9002)]
    public void TheThreeCodesThatMeanOutOfRoomAreAlwaysCaught(int number)
    {
        Assert.True(SqlFaults.IsSpaceError(number, null));
        Assert.True(SqlFaults.IsSpaceError(number, "whatever the message says"));
    }

    [Theory]
    [InlineData("Could not allocate new page for database 'monitoring'. There are no more pages available in filegroup PRIMARY.")]
    [InlineData("The database file 'monitoring' has reached the maximum size (1048576 KB), and growth has been disabled.")]
    [InlineData("The transaction log for database 'monitoring' is full due to 'LOG_BACKUP'.")]
    [InlineData("Executed successfully. Not enough free disk space to complete the operation.")]
    public void AMessageThatLeavesNoDoubtIsCaughtEvenUnderAnUnknownNumber(string message)
    {
        Assert.True(SqlFaults.IsSpaceError(50000, message));
    }

    [Theory]
    [InlineData(2627, "Violation of PRIMARY KEY constraint 'PK_MetricSamples'. Cannot insert duplicate key in object 'dbo.MetricSamples'.")]
    [InlineData(8152, "String or binary data would be truncated.")]
    [InlineData(207, "Invalid column name 'IsCompacted'.")]
    [InlineData(102, "Incorrect syntax near the keyword 'SELECT'.")]
    [InlineData(0, "Connection refused.")]
    public void OrdinaryFailuresAreNotMistakenForALackOfRoom(int number, string message)
    {
        Assert.False(SqlFaults.IsSpaceError(number, message));
    }

    [Fact]
    public void AMissingMessageIsNotEnoughOnItsOwn()
    {
        Assert.False(SqlFaults.IsSpaceError(2627, null));
        Assert.False(SqlFaults.IsSpaceError(0, "   "));
    }

    [Fact]
    public void ANullExceptionIsDescribedRatherThanThrown()
    {
        Assert.False(SqlFaults.IsSpaceFault(null));
        Assert.Equal("(no exception)", SqlFaults.Describe(null));
    }
}