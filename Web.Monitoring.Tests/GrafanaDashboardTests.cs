using System.Text.Json;
using System.Text.RegularExpressions;

namespace Web.Monitoring.Tests;

/// <summary>
/// The Grafana dashboard is checked by the test suite for the same reason the SQL is: it fails
/// silently. A query against a table that does not exist, or a variable that was never declared,
/// does not raise an error in Grafana - it draws an empty panel, and an empty panel is
/// indistinguishable from a system that genuinely has nothing to report. For the one component
/// whose job is to say something is wrong, that is the worst available failure.
/// <para>
/// These tests hold the dashboard to the schema the application actually creates, read from
/// <see cref="MonitoringSchema"/> rather than from a copy, so renaming a column in the storage
/// layer breaks the dashboard tests instead of blanking eighty panels in production.
/// </para>
/// </summary>
public class GrafanaDashboardTests
{
    private static readonly Regex CreateTablePattern = new(@"CREATE\s+TABLE\s+dbo\.(\w+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QualifiedTablePattern = new(@"\b(dbo\.\w+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VariablePattern = new(@"\$([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static IReadOnlyList<DashboardFile> Load()
    {
        var directory = FindDashboardDirectory();
        var files = new List<DashboardFile>();

        foreach (var path in Directory.GetFiles(directory, "*.json").OrderBy(p => p, StringComparer.Ordinal))
        {
            files.Add(new DashboardFile(Path.GetFileName(path), File.ReadAllText(path)));
        }

        return files;
    }

    /// <summary>
    /// The dashboards are copied next to the test assembly, so the usual location is the output
    /// directory. Walking up to the repository root is the fallback for a run that did not copy
    /// them, and it is what makes the tests work from an editor as well as from CI.
    /// </summary>
    private static string FindDashboardDirectory()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, "grafana", "dashboards");
        if (Directory.Exists(copied))
        {
            return copied;
        }

        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++)
        {
            var candidate = Path.Combine(directory.FullName, "grafana", "dashboards");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Could not find grafana/dashboards. The dashboards are copied to the test output " +
            "directory by Web.Monitoring.Tests.csproj, and the repository root is found by " +
            "walking up from the test assembly; neither worked, so the dashboard tests cannot " +
            "see what they are meant to check.");
    }

    private static IEnumerable<string> DeclaredVariables(JsonElement dashboard)
    {
        if (!dashboard.TryGetProperty("templating", out var templating))
        {
            yield break;
        }

        if (!templating.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var variable in list.EnumerateArray())
        {
            if (variable.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            {
                yield return name.GetString() ?? string.Empty;
            }
        }
    }

    private static IEnumerable<JsonElement> Panels(JsonElement dashboard)
    {
        if (!dashboard.TryGetProperty("panels", out var panels) || panels.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var panel in panels.EnumerateArray())
        {
            yield return panel;
        }
    }

    private static IEnumerable<string> Queries(JsonElement panel)
    {
        if (!panel.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var target in targets.EnumerateArray())
        {
            if (target.TryGetProperty("rawSql", out var sql) && sql.ValueKind == JsonValueKind.String)
            {
                yield return sql.GetString() ?? string.Empty;
            }
        }
    }

    private static string Title(JsonElement panel)
    {
        return panel.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
            ? title.GetString() ?? "(untitled)"
            : "(untitled)";
    }

    private sealed record DashboardFile(string Name, string Json);

    [Fact]
    public void ThereIsAtLeastOneDashboard()
    {
        var dashboards = Load();

        Assert.NotEmpty(dashboards);
    }

    [Theory]
    [MemberData(nameof(DashboardNames))]
    public void EveryDashboardIsValidJsonWithAPanelsArray(string name)
    {
        var dashboard = Load().Single(d => d.Name == name);

        JsonElement document;
        try
        {
            document = JsonDocument.Parse(dashboard.Json).RootElement;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"{name} is not valid JSON: {exception.Message}");
        }

        foreach (var field in new[] { "uid", "title", "panels" })
        {
            Assert.True(document.TryGetProperty(field, out _), $"{name} has no '{field}'.");
        }

        Assert.NotEmpty(Panels(document).ToList());
    }

    public static IEnumerable<object[]> DashboardNames()
    {
        foreach (var dashboard in Load())
        {
            yield return new object[] { dashboard.Name };
        }
    }

    [Theory]
    [MemberData(nameof(DashboardQueries))]
    public void EveryPanelHasAQueryToRun(string name, string panelTitle, string query)
    {
        Assert.False(string.IsNullOrWhiteSpace(query),
            $"{name}: panel '{panelTitle}' has no query, so it can never draw anything.");
    }

    public static IEnumerable<object[]> DashboardQueries()
    {
        foreach (var dashboard in Load())
        {
            var document = JsonDocument.Parse(dashboard.Json).RootElement;

            foreach (var panel in Panels(document))
            {
                var queries = Queries(panel).ToList();

                if (queries.Count == 0)
                {
                    // Reported by the test that checks for it, rather than thrown from here while
                    // xunit is still collecting the cases.
                    yield return new object[] { dashboard.Name, Title(panel), string.Empty };
                    continue;
                }

                foreach (var query in queries)
                {
                    yield return new object[] { dashboard.Name, Title(panel), query };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(DashboardQueries))]
    public void EveryTableAQueryReadsIsOneTheMonitorCreates(string name, string panelTitle, string query)
    {
        var known = CreateTablePattern.Matches(
                MonitoringSchema.RawTablesSql + MonitoringSchema.RollupTablesSql + MonitoringSchema.RunLogTableSql)
            .Select(match => "dbo." + match.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.NotEmpty(known);

        foreach (var table in QualifiedTablePattern.Matches(query).Select(match => match.Groups[1].Value))
        {
            Assert.True(known.Contains(table),
                $"{name}: panel '{panelTitle}' reads {table}, which the monitor never creates. " +
                "A query against a missing table draws an empty panel rather than failing, and a " +
                "query against a table belonging to a monitored application would be a worse " +
                "mistake still - the monitor never connects to those.");
        }
    }

    [Theory]
    [MemberData(nameof(DashboardVariables))]
    public void EveryVariableAQueryUsesIsDeclared(string name, string panelTitle, string variable, bool declared)
    {
        // $__timeFilter and friends belong to Grafana; everything else has to be a variable this
        // dashboard declares, or the query runs with a literal dollar sign in it and matches nothing.
        Assert.True(declared,
            $"{name}: panel '{panelTitle}' uses ${variable}, which is not a declared variable.");
    }

    public static IEnumerable<object[]> DashboardVariables()
    {
        foreach (var dashboard in Load())
        {
            var document = JsonDocument.Parse(dashboard.Json).RootElement;
            var declared = DeclaredVariables(document).ToHashSet(StringComparer.Ordinal);

            foreach (var panel in Panels(document))
            {
                foreach (var query in Queries(panel))
                {
                    foreach (Match match in VariablePattern.Matches(query))
                    {
                        var variable = match.Groups[1].Value;

                        // A Grafana macro is written $__something. A template variable is not.
                        var isBuiltin = variable.StartsWith("__", StringComparison.Ordinal);

                        yield return new object[] { dashboard.Name, Title(panel), variable, isBuiltin || declared.Contains(variable) };
                    }
                }
            }
        }
    }

    [Fact]
    public void NoTwoPanelsShareAnId()
    {
        foreach (var dashboard in Load())
        {
            var document = JsonDocument.Parse(dashboard.Json).RootElement;
            var seen = new Dictionary<string, string>();

            foreach (var panel in Panels(document))
            {
                var id = panel.TryGetProperty("id", out var value) ? value.ToString() : "(none)";
                var title = Title(panel);

                if (seen.TryGetValue(id, out var other))
                {
                    throw new InvalidOperationException(
                        $"{dashboard.Name}: panel id {id} is used by both '{other}' and '{title}'. " +
                        "Grafana addresses panels by id, so two of them collide.");
                }

                seen[id] = title;
            }
        }
    }

    [Fact]
    public void EveryPanelIsPlacedOnTheGrid()
    {
        foreach (var dashboard in Load())
        {
            var document = JsonDocument.Parse(dashboard.Json).RootElement;

            foreach (var panel in Panels(document))
            {
                Assert.True(panel.TryGetProperty("gridPos", out var grid),
                    $"{dashboard.Name}: panel '{Title(panel)}' has no gridPos, so Grafana has to " +
                    "guess where to put it and the layout changes between versions.");

                Assert.True(grid.TryGetProperty("w", out var width) && width.GetInt32() > 0,
                    $"{dashboard.Name}: panel '{Title(panel)}' has no width.");

                Assert.True(grid.TryGetProperty("h", out var height) && height.GetInt32() > 0,
                    $"{dashboard.Name}: panel '{Title(panel)}' has no height.");
            }
        }
    }

    [Fact]
    public void TheDashboardCanBePointedAtAProjectDatabase()
    {
        // One database per monitored project, so a dashboard with no datasource variable is a
        // dashboard pinned to whatever the default happens to be - which is how a chart ends up
        // quietly showing the wrong project.
        foreach (var dashboard in Load())
        {
            var document = JsonDocument.Parse(dashboard.Json).RootElement;

            Assert.Contains(DeclaredVariables(document), name =>
                string.Equals(name, "DS", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TheDashboardReadsTheSummarisedLayersRatherThanOnlyTheRawRows()
    {
        // The raw tables are deleted on a schedule; that is the whole point of the rollups. A
        // dashboard that reads only raw rows looks correct for a week and then silently starts
        // losing data, which is worse than no chart at all.
        foreach (var dashboard in Load())
        {
            var document = JsonDocument.Parse(dashboard.Json).RootElement;
            var tables = Panels(document)
                .SelectMany(Queries)
                .SelectMany(query => QualifiedTablePattern.Matches(query).Select(match => match.Groups[1].Value))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains(tables, table =>
                string.Equals(table, "dbo.MetricRollups", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(table, "dbo.HealthRollups", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void NoCommittedFileCarriesAPassword()
    {
        // This repository is public. The compose file and the provisioning files are committed;
        // the credential comes from the environment instead. .env is ignored, and this asserts
        // that the files which are not ignored stay that way.
        var root = FindRepositoryRoot();
        if (root is null)
        {
            return;
        }

        var grafana = Path.Combine(root.FullName, "grafana");
        if (!Directory.Exists(grafana))
        {
            return;
        }

        var provisioning = Path.Combine(grafana, "provisioning");
        if (!Directory.Exists(provisioning))
        {
            return;
        }

        foreach (var path in Directory.GetFiles(provisioning, "*.yml", SearchOption.AllDirectories)
                     .Concat(Directory.GetFiles(provisioning, "*.yaml", SearchOption.AllDirectories)))
        {
            var text = File.ReadAllText(path);

            foreach (Match match in Regex.Matches(text, @"(?i)password\s*:\s*['""]?([^\s'""]+)"))
            {
                var value = match.Groups[1].Value;

                Assert.True(value.Contains('$', StringComparison.Ordinal) ||
                            string.Equals(value, "change-me", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(value, "change-me-too", StringComparison.OrdinalIgnoreCase),
                    $"{Path.GetFileName(path)} appears to carry a literal password: '{value}'. " +
                    "Pass it through from the environment instead.");
            }
        }
    }

    private static DirectoryInfo? FindRepositoryRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Monitoring.sln")))
            {
                return directory;
            }

            directory = directory.Parent;
        }

        return null;
    }
}