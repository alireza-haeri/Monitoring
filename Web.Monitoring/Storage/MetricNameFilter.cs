namespace Web.Monitoring.Storage;

/// <summary>
/// Builds the <c>MetricName</c> predicate that decides which series a retention rule owns.
/// <para>
/// A rule owns its pattern <em>minus the patterns of every rule above it in the list</em>,
/// because the first matching rule wins: the catch-all <c>*</c> textually matches everything,
/// but the metrics a specific rule already claimed are not its to summarise or to delete.
/// Without the subtraction two jobs would own the same series, and the first one to delete the
/// raw rows would leave the second one summarising a window it could no longer read - the
/// summary would silently lose whatever was already gone.
/// </para>
/// <para>
/// The result is parameterised: patterns arrive as T-SQL <c>LIKE</c> operands produced by
/// <see cref="Retention.WildcardMatcher.ToSqlLike"/>, and every one of them travels as a
/// parameter rather than as text spliced into the statement.
/// </para>
/// </summary>
public static class MetricNameFilter
{
    /// <summary>The predicate used when a job owns every row of its table (health rollups).</summary>
    public const string MatchAll = "1 = 1";

    /// <summary>
    /// Builds the predicate and its parameters.
    /// </summary>
    /// <param name="owned">One entry per pattern a rule claims, each with the patterns it must exclude.</param>
    /// <param name="parameters">Filled with the <c>LIKE</c> operands, in the order the placeholders appear.</param>
    public static string Build(IReadOnlyList<OwnedPattern> owned, out IReadOnlyList<string> parameters)
    {
        if (owned.Count == 0)
        {
            parameters = Array.Empty<string>();
            return MatchAll;
        }

        var fragments = new List<string>(owned.Count);
        var values = new List<string>();

        foreach (var entry in owned)
        {
            // The parentheses close after the whole AND chain, not after the first comparison:
            // the chain is one owner, and an owner is one unit when several are OR'ed together.
            var fragment = new StringBuilder();
            fragment.Append("(MetricName LIKE ");
            fragment.Append(Placeholder(values, entry.Like));

            foreach (var excluded in entry.ExcludedPatterns)
            {
                fragment.Append(" AND MetricName NOT LIKE ");
                fragment.Append(Placeholder(values, excluded));
            }

            fragment.Append(')');

            fragments.Add(fragment.ToString());
        }

        parameters = values;

        // One owner is already grouped by its own fragment, so wrapping it again would only
        // add parentheses. Two or more must be wrapped: the statement this lands in reads
        // "WHERE <time range> AND <filter>", and an OR that binds looser than that AND would
        // hand the job rows outside its time range.
        return fragments.Count == 1 ? fragments[0] : "(" + string.Join(" OR ", fragments) + ")";
    }

    private static string Placeholder(List<string> values, string likeOperand)
    {
        var name = "@n" + values.Count.ToString(CultureInfo.InvariantCulture);
        values.Add(likeOperand);
        return name;
    }
}

/// <summary>One pattern a retention rule claims, and the patterns that take precedence over it.</summary>
/// <param name="Like">The rule's own pattern, as a T-SQL <c>LIKE</c> operand.</param>
/// <param name="ExcludedPatterns">Patterns of the rules above it, which own their metrics first.</param>
public sealed record OwnedPattern(string Like, IReadOnlyList<string> ExcludedPatterns)
{
    public static OwnedPattern Of(string like, params string[] excluded) => new(like, excluded);
}