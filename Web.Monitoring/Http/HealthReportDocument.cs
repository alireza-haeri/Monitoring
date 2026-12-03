namespace Web.Monitoring.Http;

/// <summary>
/// The document a monitored site answers <c>/health</c> with. Storing <c>status</c> is the point;
/// the check list is kept whole in the payload column so a reader can see afterwards
/// which dependency failed and how long it took.
/// </summary>
public sealed record HealthReportDocument(string? Status, IReadOnlyList<HealthReportCheck>? Checks)
{
    /// <summary>The report is camelCase on the wire, so matching is case-insensitive.</summary>
    private static readonly JsonSerializerOptions SerializerOptions = new() { PropertyNameCaseInsensitive = true };

    public static HealthReportDocument? TryParse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<HealthReportDocument>(body, SerializerOptions);
        }
        catch (JsonException)
        {
            // A gateway error page answers 200 with HTML often enough that this is a
            // normal outcome, not an exceptional one.
            return null;
        }
    }

    public static string? TryReadStatus(string body) => TryParse(body)?.Status;
}

/// <summary>One entry of the report: the API itself, its database, a sibling site.</summary>
public sealed record HealthReportCheck(string? Name, string? Status, double? Duration, string? Description);
