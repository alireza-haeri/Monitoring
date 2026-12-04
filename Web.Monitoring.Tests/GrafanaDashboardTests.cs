using System.Text.Json;
using System.Text.RegularExpressions;

namespace Web.Monitoring.Tests;

/// <summary>
/// The Grafana dashboards are checked by the test suite for the same reason the SQL is: they fail
/// silently. A query against a table that does not exist, or a variable that was never declared,
/// does not raise an error in Grafana - it draws an empty panel, and an empty panel is
/// indistinguishable from a system that genuinely has nothing to report. For the one component
/// whose job is to say something is wrong, that is the worst available failure.
/// <para>
/// These tests hold the dashboards to the schema the application actually creates, read from
/// <see cref="MonitoringSchema"/> rather than from a copy, so renaming a column in the storage
/// layer breaks the dashboard tests instead of blanking eighty panels in production.
/// </para>
/// <para>
/// <b>Two formats are in circulation, and reading only one of them is worse than having no guard
/// at all.</b> The older export is a flat <c>schemaVersion 39</c> document with a <c>panels</c>
/// array; the newer one is <c>dashboard.grafana.app/v2</c>, where panels live in
/// <c>spec.elements</c> - a dictionary, not an array - their queries live four objects deep, and
/// their positions live on the layout rows rather than on the panels. A checker written against
/// the first shape reads the second as an empty dashboard: it finds no panels, reports nothing,
/// and the build goes green over a file nobody looked at. So everything below normalises first
/// and then checks, and the two normalisers are the only places that know the difference.
/// </para>
/// </summary>
public class GrafanaDashboardTests
{
    private static readonly Regex CreateTablePattern = new(@"CREATE\s+TABLE\s+dbo\.(\w+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QualifiedTablePattern = new(@"\b(dbo\.\w+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The ${name:format} form is matched as well as the plain $name one. A query written
    // ${target:sqlstring} still depends on a variable being declared, and a pattern that only
    // recognises $target would call that dependency invisible and pass a dashboard that cannot
    // run.
    private static readonly Regex VariablePattern = new(@"\$\{?([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    /// <summary>One panel, whichever format it came in.</summary>
    private sealed record Panel(
        string Title,
        string Id,
        IReadOnlyList<string> Queries,
        bool IsText,
        IReadOnlyList<Box> Boxes);

    /// <summary>A rectangle on the 24-column grid.</summary>
    private readonly record struct Box(int X, int Y, int Width, int Height);

    /// <summary>
    /// Panels that share a coordinate space, so they are the ones that may be compared for
    /// overlap. A v2 dashboard has one row per container and each row's y restarts at zero; a v39
    /// dashboard has a single grid for the whole page.
    /// </summary>
    private sealed record LayoutRow(IReadOnlyList<PlacedPanel> Panels);

    private sealed record PlacedPanel(string Title, Box Box);

    /// <summary>A whole dashboard, whichever format it came in.</summary>
    private sealed record Dashboard(
        string Name,
        string Title,
        IReadOnlyList<Panel> Panels,
        IReadOnlySet<string> Variables,
        IReadOnlySet<string> Datasources,
        IReadOnlyList<LayoutRow> LayoutRows);

    private sealed record DashboardFile(string Name, string Json);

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

    private static IEnumerable<Dashboard> All()
    {
        foreach (var file in Load())
        {
            using var document = JsonDocument.Parse(file.Json);
            yield return Normalize(file.Name, document.RootElement);
        }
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

    // ------------------------------------------------------------------ json readers
    //
    // Every reader below takes the parent and the property name and reports success through its
    // return value. They deliberately avoid nullable JsonElement plus a pattern match: whether
    // `is { } x` on a JsonElement? binds x as JsonElement or as JsonElement? is the kind of
    // detail that costs a round trip through CI to discover, and it buys nothing here.

    private static bool TryObject(JsonElement parent, string property, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object
               && parent.TryGetProperty(property, out value)
               && value.ValueKind == JsonValueKind.Object;
    }

    private static bool TryArray(JsonElement parent, string property, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object
               && parent.TryGetProperty(property, out value)
               && value.ValueKind == JsonValueKind.Array;
    }

    private static string? StringOf(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Int(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt32(out var number)
            ? number
            : 0;

    /// <summary>
    /// The two formats are told apart by <c>apiVersion</c>, which is present on a v2 export and
    /// absent on a v39 one. A dashboard is never read as both: a document that names neither
    /// format is checked as the flat one and is expected to carry a <c>panels</c> array, so a
    /// malformed file fails rather than being reported as an empty dashboard.
    /// </summary>
    private static Dashboard Normalize(string name, JsonElement document)
        => IsV2(document) ? NormalizeV2(name, document) : NormalizeV39(name, document);

    private static bool IsV2(JsonElement document)
    {
        var apiVersion = StringOf(document, "apiVersion");

        return apiVersion is not null
               && apiVersion.StartsWith("dashboard.grafana.app/", StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ normalisation

    private static Dashboard NormalizeV39(string name, JsonElement document)
    {
        var panels = new List<Panel>();

        if (TryArray(document, "panels", out var panelArray))
        {
            foreach (var panel in panelArray.EnumerateArray())
            {
                var queries = new List<string>();

                if (TryArray(panel, "targets", out var targets))
                {
                    foreach (var target in targets.EnumerateArray())
                    {
                        var sql = StringOf(target, "rawSql");
                        if (sql is not null)
                        {
                            queries.Add(sql);
                        }
                    }
                }

                var boxes = new List<Box>();

                if (TryObject(panel, "gridPos", out var grid))
                {
                    boxes.Add(new Box(Int(grid, "x"), Int(grid, "y"), Int(grid, "w"), Int(grid, "h")));
                }

                panels.Add(new Panel(
                    StringOf(panel, "title") ?? "(untitled)",
                    panel.TryGetProperty("id", out var id) ? id.ToString() : "(none)",
                    queries,
                    string.Equals(StringOf(panel, "type"), "text", StringComparison.Ordinal),
                    boxes));
            }
        }

        var variables = new HashSet<string>(StringComparer.Ordinal);

        if (TryObject(document, "templating", out var templating)
            && TryArray(templating, "list", out var list))
        {
            foreach (var variable in list.EnumerateArray())
            {
                var variableName = StringOf(variable, "name");
                if (variableName is not null)
                {
                    variables.Add(variableName);
                }
            }
        }

        // A panel with no gridPos gets no box, and EveryPanelIsPlacedOnTheGrid is the test that
        // reports it - so the coordinate space is built from the panels that have a position
        // rather than reading the first box of every panel and throwing while xunit is still
        // collecting the cases.
        var placed = panels
            .Where(panel => panel.Boxes.Count > 0)
            .Select(panel => new PlacedPanel(panel.Title, panel.Boxes[0]))
            .ToList();

        return new Dashboard(name, StringOf(document, "title") ?? string.Empty, panels,
            variables, CollectDatasources(document),
            placed.Count == 0 ? Array.Empty<LayoutRow>() : new[] { new LayoutRow(placed) });
    }

    private static Dashboard NormalizeV2(string name, JsonElement document)
    {
        var panels = new List<Panel>();
        var variables = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<LayoutRow>();

        if (!TryObject(document, "spec", out var spec))
        {
            return new Dashboard(name, string.Empty, panels, variables,
                CollectDatasources(document), Array.Empty<LayoutRow>());
        }

        var title = StringOf(spec, "title") ?? string.Empty;

        // Positions live on the rows, not on the panels, and every row carries its own grid: y is
        // relative to the row and restarts at zero in each one. Rows are collected first so the
        // panels can be looked up by the reference the layout uses rather than by id, and so that
        // the overlap test can compare panels that genuinely share a coordinate space.
        var boxesByReference = new Dictionary<string, List<Box>>(StringComparer.Ordinal);

        if (TryObject(spec, "layout", out var layout)
            && TryObject(layout, "spec", out var layoutSpec)
            && TryArray(layoutSpec, "rows", out var rowsArray))
        {
            foreach (var row in rowsArray.EnumerateArray())
            {
                if (!TryObject(row, "spec", out var rowSpec)
                    || !TryObject(rowSpec, "layout", out var rowLayout)
                    || !TryObject(rowLayout, "spec", out var rowGrid)
                    || !TryArray(rowGrid, "items", out var items))
                {
                    continue;
                }

                var placed = new List<PlacedPanel>();

                foreach (var item in items.EnumerateArray())
                {
                    if (!TryObject(item, "spec", out var itemSpec))
                    {
                        continue;
                    }

                    if (!TryObject(itemSpec, "element", out var element))
                    {
                        continue;
                    }

                    var reference = StringOf(element, "name");
                    if (reference is null)
                    {
                        continue;
                    }

                    if (!boxesByReference.TryGetValue(reference, out var boxes))
                    {
                        boxes = new List<Box>();
                        boxesByReference[reference] = boxes;
                    }

                    // A box with no width or height in the file reads as zero, which is the
                    // answer EveryPanelIsPlacedOnTheGrid reports. Reading it as "not specified"
                    // instead would let a missing size through.
                    var box = new Box(Int(itemSpec, "x"), Int(itemSpec, "y"),
                        Int(itemSpec, "width"), Int(itemSpec, "height"));

                    boxes.Add(box);
                    placed.Add(new PlacedPanel(reference, box));
                }

                rows.Add(new LayoutRow(placed));
            }
        }

        if (TryObject(spec, "elements", out var elements)
            && elements.ValueKind == JsonValueKind.Object)
        {
            foreach (var element in elements.EnumerateObject())
            {
                if (!TryObject(element.Value, "spec", out var panelBody))
                {
                    panels.Add(new Panel("(untitled)", "(none)", Array.Empty<string>(), false,
                        Array.Empty<Box>()));
                    continue;
                }

                var queries = new List<string>();
                string? group = null;

                if (TryObject(panelBody, "vizConfig", out var vizConfig))
                {
                    group = StringOf(vizConfig, "group");
                }

                if (TryObject(panelBody, "data", out var data)
                    && TryObject(data, "spec", out var dataSpec)
                    && TryArray(dataSpec, "queries", out var queryList))
                {
                    foreach (var query in queryList.EnumerateArray())
                    {
                        if (!TryObject(query, "spec", out var querySpec)
                            || !TryObject(querySpec, "query", out var queryInner)
                            || !TryObject(queryInner, "spec", out var queryBody))
                        {
                            continue;
                        }

                        var sql = StringOf(queryBody, "rawSql");
                        if (sql is not null)
                        {
                            queries.Add(sql);
                        }
                    }
                }

                var reference = element.Name;
                IReadOnlyList<Box> boxes = boxesByReference.TryGetValue(reference, out var found)
                    ? found
                    : Array.Empty<Box>();

                panels.Add(new Panel(
                    StringOf(panelBody, "title") ?? "(untitled)",
                    panelBody.TryGetProperty("id", out var id) ? id.ToString() : "(none)",
                    queries,
                    string.Equals(group, "text", StringComparison.Ordinal),
                    boxes));
            }
        }

        if (TryArray(spec, "variables", out var variableList))
        {
            foreach (var variable in variableList.EnumerateArray())
            {
                string? variableName = null;

                if (TryObject(variable, "spec", out var variableSpec))
                {
                    variableName = StringOf(variableSpec, "name");
                }

                if (variableName is not null)
                {
                    variables.Add(variableName);
                }
            }
        }

        return new Dashboard(name, title, panels, variables, CollectDatasources(document), rows);
    }

    /// <summary>
    /// Every datasource a query in this document points at, literals and variables alike. The
    /// built-in Grafana annotation source is written "-- Grafana --" and points at nothing, so it
    /// is not a choice about which database to read.
    /// </summary>
    private static IReadOnlySet<string> CollectDatasources(JsonElement document)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        WalkForDatasources(document, found);
        return found;
    }

    private static void WalkForDatasources(JsonElement element, HashSet<string> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, "datasource", StringComparison.Ordinal)
                        && property.Value.ValueKind == JsonValueKind.Object)
                    {
                        // v2 names it "name"; v39 names it "uid".
                        foreach (var field in new[] { "name", "uid" })
                        {
                            var value = StringOf(property.Value, field);
                            if (value is not null && !value.StartsWith("--", StringComparison.Ordinal))
                            {
                                found.Add(value);
                            }
                        }
                    }
                    else
                    {
                        WalkForDatasources(property.Value, found);
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    WalkForDatasources(item, found);
                }

                break;
        }
    }

    private static HashSet<string> KnownTables()
        => CreateTablePattern
            .Matches(MonitoringSchema.RawTablesSql + MonitoringSchema.RollupTablesSql
                     + MonitoringSchema.RunLogTableSql)
            .Select(match => "dbo." + match.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------------- the tests

    [Fact]
    public void ThereIsAtLeastOneDashboard()
    {
        Assert.NotEmpty(Load());
    }

    [Theory]
    [MemberData(nameof(DashboardNames))]
    public void EveryDashboardIsValidJsonAndHasPanels(string name)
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

        // How a dashboard is addressed differs by format, and in both cases it is the only thing
        // that lets someone point at it: uid in the old one, metadata.name in the new.
        if (IsV2(document))
        {
            Assert.True(TryObject(document, "metadata", out var metadata)
                        && StringOf(metadata, "name") is not null,
                $"{name} has no metadata.name, which is how a v2 dashboard is addressed.");

            Assert.True(TryObject(document, "spec", out var spec)
                        && StringOf(spec, "title") is not null,
                $"{name} has no spec.title.");
        }
        else
        {
            foreach (var field in new[] { "uid", "title", "panels" })
            {
                Assert.True(document.TryGetProperty(field, out _), $"{name} has no '{field}'.");
            }
        }

        Assert.NotEmpty(Normalize(name, document).Panels);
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
    public void EveryPanelHasAQueryToRun(string name, string panelTitle, string query, bool isText)
    {
        // A text panel is prose, not a query. Demanding SQL from it would only teach whoever
        // reads this message to ignore it, and a message that is ignored is not a guard.
        if (isText)
        {
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(query),
            $"{name}: panel '{panelTitle}' has no query, so it can never draw anything.");
    }

    public static IEnumerable<object[]> DashboardQueries()
    {
        foreach (var dashboard in All())
        {
            foreach (var panel in dashboard.Panels)
            {
                if (panel.Queries.Count == 0)
                {
                    // Reported by the test that checks for it, rather than thrown from here while
                    // xunit is still collecting the cases.
                    yield return new object[] { dashboard.Name, panel.Title, string.Empty, panel.IsText };
                    continue;
                }

                foreach (var query in panel.Queries)
                {
                    yield return new object[] { dashboard.Name, panel.Title, query, panel.IsText };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(DashboardQueries))]
    public void EveryTableAQueryReadsIsOneTheMonitorCreates(string name, string panelTitle, string query,
        bool isText)
    {
        // xUnit1026 wants every theory parameter used. A text panel is prose with no query behind
        // it, so the flag is consumed by handing that case back rather than by inventing an
        // assertion about a paragraph.
        if (isText && string.IsNullOrEmpty(query))
        {
            return;
        }

        var known = KnownTables();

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
        foreach (var dashboard in All())
        {
            foreach (var panel in dashboard.Panels)
            {
                foreach (var query in panel.Queries)
                {
                    foreach (Match match in VariablePattern.Matches(query))
                    {
                        var variable = match.Groups[1].Value;

                        // A Grafana macro is written $__something. A template variable is not.
                        var isBuiltin = variable.StartsWith("__", StringComparison.Ordinal);

                        yield return new object[]
                        {
                            dashboard.Name, panel.Title, variable,
                            isBuiltin || dashboard.Variables.Contains(variable),
                        };
                    }
                }
            }
        }
    }

    [Fact]
    public void NoTwoPanelsShareAnId()
    {
        foreach (var dashboard in All())
        {
            var seen = new Dictionary<string, string>();

            foreach (var panel in dashboard.Panels)
            {
                if (seen.TryGetValue(panel.Id, out var other))
                {
                    throw new InvalidOperationException(
                        $"{dashboard.Name}: panel id {panel.Id} is used by both '{other}' and " +
                        $"'{panel.Title}'. Grafana addresses panels by id, so two of them collide.");
                }

                seen[panel.Id] = panel.Title;
            }
        }
    }

    [Fact]
    public void EveryPanelIsPlacedOnTheGrid()
    {
        foreach (var dashboard in All())
        {
            foreach (var panel in dashboard.Panels)
            {
                // In the old format the position is on the panel; in the new one it is on the
                // layout row that holds it. Either way an unplaced panel is one Grafana has to
                // guess a position for, and the layout then changes between versions.
                Assert.NotEmpty(panel.Boxes);

                foreach (var box in panel.Boxes)
                {
                    Assert.True(box.Width > 0,
                        $"{dashboard.Name}: panel '{panel.Title}' has no width.");

                    Assert.True(box.Height > 0,
                        $"{dashboard.Name}: panel '{panel.Title}' has no height.");
                }
            }
        }
    }

    [Fact]
    public void NoPanelOverlapsAnotherAndNoneRunsOffTheGrid()
    {
        // In the flat format panels do not share a coordinate space: two rows can each hold a
        // panel at x=0, y=0 and that is correct. So positions are only ever compared inside one
        // container - a layout row in v2, the whole grid in v39 - and comparing across containers
        // would report an overlap on every row in the repository.
        foreach (var dashboard in All())
        {
            foreach (var row in dashboard.LayoutRows)
            {
                for (var i = 0; i < row.Panels.Count; i++)
                {
                    var (title, box) = row.Panels[i];

                    Assert.True(box.X >= 0 && box.Y >= 0,
                        $"{dashboard.Name}: panel '{title}' has a negative position.");

                    Assert.True(box.X + box.Width <= 24,
                        $"{dashboard.Name}: panel '{title}' reaches column {box.X + box.Width}, " +
                        "past the 24 columns the grid has, so it is clipped on every screen.");

                    for (var j = i + 1; j < row.Panels.Count; j++)
                    {
                        var (otherTitle, other) = row.Panels[j];

                        Assert.True(box.X >= other.X + other.Width || other.X >= box.X + box.Width ||
                                    box.Y >= other.Y + other.Height || other.Y >= box.Y + box.Height,
                            $"{dashboard.Name}: '{title}' and '{otherTitle}' occupy the same cells " +
                            "of the grid, so one hides the other.");
                    }
                }
            }
        }
    }

    [Fact]
    public void EveryQueryNamesTheSameDatabase()
    {
        // One database per monitored project, so a dashboard whose queries disagree about which
        // database to read is a dashboard that quietly shows the wrong one. Naming a single
        // datasource literally everywhere is only a portability cost - moving server means editing
        // every query - and the Python guard in grafana/tools warns about that; what cannot be
        // allowed is half the panels on one server and half on another.
        foreach (var dashboard in All())
        {
            var literal = dashboard.Datasources
                .Where(source => !source.StartsWith("$", StringComparison.Ordinal))
                .OrderBy(source => source, StringComparer.Ordinal)
                .ToList();

            Assert.True(literal.Count <= 1,
                $"{dashboard.Name} reads from {literal.Count} different datasources: " +
                string.Join(", ", literal) + ".");
        }
    }

    [Fact]
    public void TheDashboardReadsTheSummarisedLayersRatherThanOnlyTheRawRows()
    {
        // The raw tables are deleted on a schedule; that is the whole point of the rollups. A
        // dashboard that reads only raw rows looks correct for a week and then silently starts
        // losing data, which is worse than no chart at all.
        foreach (var dashboard in All())
        {
            var tables = dashboard.Panels
                .SelectMany(panel => panel.Queries)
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
