using System.Text.RegularExpressions;

namespace Web.Monitoring.Tests;

/// <summary>
/// The DDL the monitor ships, checked as text rather than against a server.
/// <para>
/// There is no SQL Server in the test suite, and there should not be: what these scripts have to
/// get right is decided before a connection is opened. A single unquoted reserved word in one
/// column definition stops the whole batch - and the batch is the one that creates every table the
/// maintenance jobs need, so the failure arrives somewhere else entirely, as a job reporting a
/// table that does not exist. That is exactly how it went in production, and it is the kind of
/// mistake a reader's eye slides straight over.
/// </para>
/// </summary>
public sealed class MonitoringSchemaTests
{
    /// <summary>The exact text handed to <c>ExecuteNonQuery</c>, in the order it is executed.</summary>
    private const string Ddl = MonitoringSchema.MaintenanceTablesSql;

    private static readonly Regex TablePattern = new(
        @"CREATE\s+TABLE\s+dbo\.(\w+)\s*\((?<body>.*?)\n\s*\);",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// The words T-SQL reserves. A column may still be called one of them - bracketed - and this is
    /// what tells "bracketed" apart from "a syntax error waiting for a server to meet it".
    /// </summary>
    private static readonly HashSet<string> ReservedWords = new(
        """
        ADD ALL ALTER AND ANY AS ASC AUTHORIZATION BACKUP BEGIN BETWEEN BREAK BROWSE BULK BY CASCADE
        CASE CHECK CHECKPOINT CLOSE CLUSTERED COALESCE COLLATE COLUMN COMMIT COMPUTE CONSTRAINT
        CONTAINS CONTAINSTABLE CONTINUE CONVERT CREATE CROSS CURRENT CURRENT_DATE CURRENT_TIME
        CURRENT_TIMESTAMP CURRENT_USER CURSOR DATABASE DBCC DEALLOCATE DECLARE DEFAULT DELETE DENY
        DESC DISK DISTINCT DISTRIBUTED DOUBLE DROP DUMP ELSE END ERRLVL ESCAPE EXCEPT EXEC EXECUTE
        EXISTS EXIT EXTERNAL FETCH FILE FILLFACTOR FOR FOREIGN FREETEXT FREETEXTTABLE FROM FULL
        FUNCTION GOTO GRANT GROUP HAVING HOLDLOCK IDENTITY IDENTITYCOL IF IN INDEX INNER INSERT
        INTERSECT INTO IS JOIN KEY KILL LEFT LIKE LINENO LOAD MERGE NATIONAL NOCHECK NONCLUSTERED
        NOT NULL NULLIF OF OFF OFFSETS ON OPEN OPENDATASOURCE OPENQUERY OPENROWSET OPENXML OPTION OR
        ORDER OUTER OVER PERCENT PIVOT PLAN PRECISION PRIMARY PRINT PROC PROCEDURE PUBLIC RAISERROR
        READ READTEXT RECONFIGURE REFERENCES REPLICATION RESTORE RESTRICT RETURN REVERT REVOKE RIGHT
        ROLLBACK ROWCOUNT ROWGUIDCOL RULE SAVE SCHEMA SECURITYAUDIT SELECT SEMANTICKEYPHRASETABLE
        SERVER SEMANTICRELATEDTABLE SESSION_USER SET SETUSER SHUTDOWN SOME STATISTICS SYSTEM_USER
        TABLE TABLESAMPLE TEXTIMAGE_TOP THEN TO TOP TRAN TRANSACTION TRIGGER TRUNCATE TRY_CONVERT
        TSEQUAL UNION UNIQUE UNPIVOT UPDATE UPDATETEXT USE USER VARYING VIEW WAITFOR WHEN WHERE
        WHILE WITH WITHIN_GROUP WRITETEXT
        """.Split(' ', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void EveryTableIsCreatedOnlyWhenItIsMissing()
    {
        var creates = Regex.Matches(Ddl, @"CREATE\s+TABLE\s+dbo\.(\w+)", RegexOptions.IgnoreCase);

        // Five: the two raw tables, the two summarised layers and the journal. A table added to one
        // of the scripts and not the others is a job that fails on a host that was set up correctly.
        Assert.Equal(5, creates.Count);

        foreach (Match create in creates)
        {
            var before = Ddl[..create.Index];
            var lastGuard = before.LastIndexOf("IF OBJECT_ID", StringComparison.OrdinalIgnoreCase);
            var lastCreate = before.LastIndexOf("CREATE TABLE", StringComparison.OrdinalIgnoreCase);

            // Without the guard a second run is "There is already an object named ...", which fails
            // the batch - and the batch is all-or-nothing, so one table's existence takes the other
            // four down with it.
            Assert.True(
                lastGuard > lastCreate,
                $"dbo.{create.Groups[1].Value} is created with no IF OBJECT_ID guard in front of it.");
        }
    }

    [Fact]
    public void NoReservedWordIsLeftUnquotedInAColumnList()
    {
        foreach (Match table in TablePattern.Matches(Ddl))
        {
            var name = table.Groups[1].Value;

            foreach (var raw in table.Groups["body"].Value.Split('\n'))
            {
                var line = raw.Trim().TrimEnd(',').Trim();
                if (line.Length == 0 || IsConstraint(line))
                {
                    continue;
                }

                var token = line.Split(' ')[0];
                var bare = token.Trim('[', ']');

                Assert.False(
                    ReservedWords.Contains(bare) && !token.StartsWith('['),
                    $"dbo.{name}.{token} is a reserved word used unquoted; SQL Server will not parse it.");
            }
        }
    }

    [Fact]
    public void TheScriptsTheMonitorRunsNeverDestroyAnything()
    {
        // An operator asking "must I reset the database first?" deserves a definite answer, and this
        // is where it is decided: the only statements shipped are guarded creates. Nothing here
        // drops, alters or empties, so pointing the monitor at a database that already holds data
        // adds tables and leaves the rest alone.
        Assert.DoesNotContain("DROP ", Ddl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALTER ", Ddl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TRUNCATE", Ddl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE ", Ddl, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for the lines of a column list that name a rule rather than a column.</summary>
    private static bool IsConstraint(string line) =>
        line.StartsWith("--") ||
        new[] { "CONSTRAINT", "PRIMARY", "FOREIGN", "UNIQUE", "CHECK" }
            .Any(keyword => line.StartsWith(keyword, StringComparison.OrdinalIgnoreCase));
}
