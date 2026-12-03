namespace Web.Monitoring.Retention;

/// <summary>
/// Matches a metric name against a retention pattern: <c>*</c> stands for any run of
/// characters, including none, and everything else is compared literally.
/// <para>
/// Written by hand rather than as a regular expression on purpose. The patterns come from
/// configuration and are evaluated for every metric of every scrape, so the matcher has to
/// be cheap, allocation-free and impossible to break by injecting a construct into it - a
/// regex built from user text is a small injection surface, and <c>Like</c> semantics with
/// one wildcard is all a retention rule needs.
/// </para>
/// </summary>
public static class WildcardMatcher
{
    /// <summary>
    /// True when <paramref name="value"/> matches <paramref name="pattern"/>.
    /// Comparison is case-insensitive, matching the way SQL Server compares the metric names
    /// this ends up in a <c>LIKE</c> predicate for.
    /// </summary>
    public static bool IsMatch(string? pattern, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            // An empty name matches an empty pattern, or a pattern made only of stars.
            return string.IsNullOrEmpty(pattern) || pattern!.All(character => character == '*');
        }

        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        // Dynamic programming over the two strings: matched[i, j] means "pattern[0..i)
        // matches value[0..j)". Two rows are enough, because row i only reads row i-1.
        var patternLength = pattern.Length;
        var valueLength = value.Length;

        var previous = new bool[valueLength + 1];
        var current = new bool[valueLength + 1];

        // An empty pattern matches an empty value only.
        previous[0] = true;

        for (var patternIndex = 1; patternIndex <= patternLength; patternIndex++)
        {
            var character = char.ToLowerInvariant(pattern[patternIndex - 1]);

            if (character == '*')
            {
                // A star also matches nothing, so the previous row carries straight across.
                current[0] = previous[0];
                for (var valueIndex = 1; valueIndex <= valueLength; valueIndex++)
                {
                    current[valueIndex] = current[valueIndex - 1] || previous[valueIndex];
                }
            }
            else
            {
                current[0] = false;
                for (var valueIndex = 1; valueIndex <= valueLength; valueIndex++)
                {
                    current[valueIndex] = previous[valueIndex - 1]
                        && char.ToLowerInvariant(value[valueIndex - 1]) == character;
                }
            }

            (previous, current) = (current, previous);
        }

        return previous[valueLength];
    }

    /// <summary>
    /// The same pattern as a T-SQL <c>LIKE</c> operand, so the engine that decides *which*
    /// rule matches a metric in memory and the database that deletes its rows agree.
    /// <c>*</c> becomes <c>%</c>; a literal <c>%</c>, <c>_</c> or <c>[</c> is escaped, because
    /// those are wildcards to SQL Server and must not be smuggled in by a metric name.
    /// </summary>
    public static string ToSqlLike(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(pattern.Length + 8);

        foreach (var character in pattern)
        {
            switch (character)
            {
                case '*':
                    builder.Append('%');
                    break;
                case '%':
                case '_':
                case '[':
                case ']':
                    builder.Append('[').Append(character).Append(']');
                    break;
                default:
                    builder.Append(character);
                    break;
            }
        }

        return builder.ToString();
    }
}