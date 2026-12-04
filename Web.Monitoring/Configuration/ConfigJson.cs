namespace Web.Monitoring.Configuration;

/// <summary>
/// How the settings objects are written to and read back from the configuration database.
/// <para>
/// They are stored as JSON rather than as one column per setting on purpose. The settings are
/// versioned code: adding a property to <see cref="CapacityOptions"/> must not require a
/// migration, and an old row that predates the new property has to keep loading with the new
/// property at its default. Deserialising a partial document into a freshly constructed object
/// does exactly that - a row written by an older build reads fine, and only the settings it
/// actually knew about come back changed.
/// </para>
/// </summary>
public static class ConfigJson
{
    /// <summary>
    /// Web defaults: case-insensitive on the way in, camelCase on the way out. The admin panel
    /// sends camelCase field names, which is what a browser form and a JSON body both use.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Null and blank both mean "not set", so an older row still loads.</summary>
    public static T? Read<T>(string? json) where T : class =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>Like <see cref="Read{T}"/>, but a missing document yields a default instance.</summary>
    public static T ReadOrNew<T>(string? json) where T : class, new() => Read<T>(json) ?? new T();

    /// <summary>
    /// True when <paramref name="json"/> cannot be read as <typeparamref name="T"/>. Used to
    /// report a corrupt row instead of silently falling back to defaults, which would look like
    /// an operator's edit having been ignored.
    /// </summary>
    public static bool IsUnreadable<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Options) is null;
        }
        catch (JsonException)
        {
            return true;
        }
    }
}