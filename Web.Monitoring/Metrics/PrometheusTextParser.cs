namespace Web.Monitoring.Metrics;

/// <summary>
/// Reads the Prometheus text format (0.0.4) that Web.Api serves from <c>/metrics</c> and
/// turns every sample line into a row: family name, type, labels, value. One row per
/// metric and label set is what makes the table a plain time series for Grafana.
/// </summary>
public static class PrometheusTextParser
{
    private const string TypePrefix = "# TYPE ";

    /// <summary>
    /// A summary or histogram is declared once under its family name
    /// (<c># TYPE wagecore_http_request_duration_seconds summary</c>) while its samples are
    /// the <c>_sum</c>, <c>_count</c> and <c>_bucket</c> series, so the suffix resolves the
    /// family of those lines.
    /// </summary>
    private static readonly string[] FamilySuffixes = { "_sum", "_count", "_bucket" };

    public static PrometheusParseResult Parse(string expositionText, DateTime collectedAtUtc)
    {
        var samples = new List<MetricSample>();
        var typeByFamily = new Dictionary<string, string>(StringComparer.Ordinal);
        var skippedLines = 0;

        foreach (var rawLine in expositionText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '#')
            {
                ReadTypeLine(line, typeByFamily);
                continue;
            }

            var sample = TryReadSample(line, typeByFamily, collectedAtUtc);
            if (sample is null)
            {
                skippedLines++;
            }
            else
            {
                samples.Add(sample);
            }
        }

        return new PrometheusParseResult(samples, skippedLines);
    }

    private static void ReadTypeLine(string line, Dictionary<string, string> typeByFamily)
    {
        if (!line.StartsWith(TypePrefix, StringComparison.Ordinal))
        {
            // "# HELP ..." and bare comments carry nothing this table stores.
            return;
        }

        var parts = line[TypePrefix.Length..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length == 2)
        {
            typeByFamily[parts[0]] = parts[1];
        }
    }

    private static MetricSample? TryReadSample(string line, Dictionary<string, string> typeByFamily, DateTime collectedAtUtc)
    {
        var separator = FindSampleSeparator(line);
        if (separator <= 0)
        {
            return null;
        }

        var head = line[..separator];
        if (!TryReadValue(line[(separator + 1)..], out var value))
        {
            return null;
        }

        var braceIndex = head.IndexOf('{');
        string name;
        string? labels = null;

        if (braceIndex < 0)
        {
            name = head;
        }
        else
        {
            var closingBrace = head.LastIndexOf('}');
            if (closingBrace <= braceIndex)
            {
                return null;
            }

            name = head[..braceIndex];
            labels = PrometheusLabels.ToJson(head[(braceIndex + 1)..closingBrace]);
        }

        if (name.Length == 0)
        {
            return null;
        }

        return new MetricSample(collectedAtUtc, name, ResolveFamilyType(name, typeByFamily), labels, value);
    }

    private static bool TryReadValue(string remainder, out double value)
    {
        var valueToken = remainder.Trim();
        var endOfValue = valueToken.IndexOf(' ');
        if (endOfValue >= 0)
        {
            // Everything after the value is an optional timestamp; the table stores the
            // moment of collection instead, so the whole scrape shares one time column.
            valueToken = valueToken[..endOfValue];
        }

        if (!double.TryParse(valueToken, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        // SQL Server FLOAT has no NaN and no infinity, so those lines are dropped rather
        // than stored as a value that could never be read back.
        return double.IsFinite(value);
    }

    private static string? ResolveFamilyType(string name, Dictionary<string, string> typeByFamily)
    {
        if (typeByFamily.TryGetValue(name, out var type))
        {
            return type;
        }

        foreach (var suffix in FamilySuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal)
                && typeByFamily.TryGetValue(name[..^suffix.Length], out var familyType))
            {
                return familyType;
            }
        }

        return null;
    }

    /// <summary>
    /// Index of the first whitespace between the series and its value. Labels may contain
    /// spaces inside quotes (<c>{label="a b"}</c>), so the scan tracks braces and quotes.
    /// </summary>
    private static int FindSampleSeparator(string line)
    {
        var insideBraces = false;
        var insideQuotes = false;
        var escaped = false;

        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];

            if (insideQuotes)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    insideQuotes = false;
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    insideQuotes = true;
                    break;
                case '{':
                    insideBraces = true;
                    break;
                case '}':
                    insideBraces = false;
                    break;
                case ' ':
                case '\t':
                    if (!insideBraces)
                    {
                        return index;
                    }

                    break;
            }
        }

        return -1;
    }
}
