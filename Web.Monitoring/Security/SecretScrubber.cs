namespace Web.Monitoring.Security;

/// <summary>
/// Keeps a credential out of anything that is displayed, logged or returned.
/// <para>
/// A connection string is the one place a password hides in plain sight in this whole system: it
/// is a settings value, so it is read by the admin panel, and a settings value is shown on a
/// screen. The server and the database name are what an operator needs to recognise a project;
/// the password is not, and masking it costs nothing.
/// </para>
/// </summary>
public static class SecretScrubber
{
    /// <summary>
    /// What a masked value looks like. Sending it back means "leave it alone": the panel shows the
    /// mask, and a save that sends the mask back is read as "this field did not change".
    /// </summary>
    public const string Masked = "********";

    private static readonly string[] SecretKeys = { "password", "pwd", "credential" };

    /// <summary>
    /// Returns the connection string with every credential-bearing value replaced. Anything that
    /// is not a key-value pair is passed through untouched, so a malformed string cannot make this
    /// throw - a scrubber that throws on the one string it was written for is worse than none.
    /// </summary>
    public static string? Scrub(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return connectionString;
        }

        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var index = 0; index < parts.Length; index++)
        {
            var separator = parts[index].IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = parts[index][..separator].Trim();

            foreach (var secret in SecretKeys)
            {
                if (key.Contains(secret, StringComparison.OrdinalIgnoreCase))
                {
                    parts[index] = key + "=" + Masked;
                    break;
                }
            }
        }

        // The trailing separator is kept: a scrubbed value that is paste-able back into a
        // configuration field is worth more than one that has been quietly reformatted.
        var scrubbed = string.Join(';', parts);

        return connectionString.TrimEnd().EndsWith(";", StringComparison.Ordinal) ? scrubbed + ";" : scrubbed;
    }

    /// <summary>True when the value still carries something that looks like a password.</summary>
    public static bool LooksLikeASecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = part[..separator].Trim();
            var secret = SecretKeys.Any(candidate => key.Contains(candidate, StringComparison.OrdinalIgnoreCase));

            if (secret && !string.Equals(part[(separator + 1)..].Trim(), Masked, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}