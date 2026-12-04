using System.Text.RegularExpressions;

namespace Web.Monitoring.Tests;

/// <summary>
/// The DDL the monitor ships, checked as text.
/// <para>
/// <c>ai/tools/check-sql.py</c> checks the same constants with a real grammar - comments, reserved
/// words, statement parsing, and whether every table a query names is one the schema creates. It
/// is the stronger of the two and it runs in CI. These tests repeat the two rules that have each
/// cost a debugging round, because <c>dotnet test</c> is what someone runs at 22:00 on their own
/// machine and a check that only exists in CI is a check they never see. If you change a rule
/// here, change it there; both files say so at the point of duplication.
/// </para>
/// <para>
/// What neither of them does is run the SQL against a server. <see cref="SqlSchemaIntegrationTests"/>
/// does, when a server is configured - see the note there for why it is optional.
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
    /// Mirrored in <c>ai/tools/check-sql.py</c>; keep the two in step.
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
        foreach (Match table in TablePattern.Matches(WithoutComments(Ddl)))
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

    /// <summary>
    /// Comments in these scripts are <c>--</c>. This is a regression test, not a style rule.
    /// </summary>
    /// <remarks>
    /// The explanation of why <c>[Trigger]</c> is bracketed was once written with <c>//</c>, which
    /// is how a C# programmer writes a comment and how SQL Server reads a division. It produced
    /// three error messages that named nothing useful - a stray <c>/</c>, the keyword <c>with</c>
    /// from "down with it", and an object type <c>was</c> from "the create was the only place" -
    /// and the host failed to start. A column-name check cannot see it: the comment is not a column.
    /// </remarks>
    [Fact]
    public void NoSqlConstantCommentsInCSharpSyntax()
    {
        foreach (var (name, sql) in EveryConstant())
        {
            foreach (var raw in sql.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("//"))
                {
                    Assert.Fail($"{name}: a line starts with // which SQL Server reads as division, not a comment.");
                }

                // Inside a string literal a // may be legitimate - a URL, a path - so only whole
                // lines are checked here; the tool strips literals properly and checks every one.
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

    /// <summary>
    /// Every SQL constant in the schema, so a rule can be applied to all of them rather than only
    /// to the batch this file happens to name.
    /// </summary>
    private static IEnumerable<(string Name, string Sql)> EveryConstant()
    {
        yield return ("RawTablesSql", MonitoringSchema.RawTablesSql);
        yield return ("RollupTablesSql", MonitoringSchema.RollupTablesSql);
        yield return ("RunLogTableSql", MonitoringSchema.RunLogTableSql);
        yield return ("CapacitySql", MonitoringSchema.CapacitySql);
        yield return ("DataFileNamesSql", MonitoringSchema.DataFileNamesSql);
    }

    /// <summary>
    /// Blanks <c>--</c> and block comments so a scan of a column list sees columns. The first
    /// version of <see cref="NoReservedWordIsLeftUnquotedInAColumnList"/> did not do this, and it
    /// slid straight over a <c>//</c> line: split on a space, its first token was <c>//</c>, which
    /// is in no reserved-word list, so the test passed on the day the host stopped starting.
    /// </summary>
    private static string WithoutComments(string sql)
    {
        var lines = sql.Split('\n')
            .Select(line =>
            {
                var trimmed = line.TrimStart();
                return trimmed.StartsWith("--") || trimmed.StartsWith("/*")
                    ? new string(' ', line.Length)
                    : line;
            })
            .ToArray();

        return string.Join("\n", lines);
    }

    /// <summary>True for the lines of a column list that name a rule rather than a column.</summary>
    private static bool IsConstraint(string line) =>
        new[] { "CONSTRAINT", "PRIMARY", "FOREIGN", "UNIQUE", "CHECK" }
            .Any(keyword => line.StartsWith(keyword, StringComparison.OrdinalIgnoreCase));
}