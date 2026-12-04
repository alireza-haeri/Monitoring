using System.Security.Cryptography;
using System.Text;

namespace Web.Monitoring.Security;

/// <summary>
/// The signed token behind an admin session: <c>username|expiry</c>, then an HMAC over it.
/// <para>
/// Signed rather than encrypted because what it carries is a username and a timestamp, and what
/// it has to guarantee is that neither can be changed without detection. The key lives in the
/// configuration database, so a restart does not log every open browser out - which is the
/// difference between a monitor an operator can leave open on a screen and one they cannot.
/// </para>
/// </summary>
public static class AccessToken
{
    private const int KeyBytes = 32;

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    public static string Issue(string username, DateTimeOffset expiresAtUtc, byte[] key)
    {
        ArgumentException.ThrowIfNullOrEmpty(username);
        ArgumentNullException.ThrowIfNull(key);

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + "|" + expiresAtUtc.UtcTicks));
        return payload + "." + Signature(payload, key);
    }

    /// <summary>
    /// Checks the signature, then the expiry, and says which of the two failed. The signature is
    /// compared in constant time, and the expiry is only looked at once the token is known to be
    /// ours - an attacker must not be able to learn anything by editing the timestamp.
    /// </summary>
    public static bool TryValidate(string? token, byte[] key, out string username, out DateTimeOffset expiresAtUtc, out string reason)
    {
        username = string.Empty;
        expiresAtUtc = DateTimeOffset.MinValue;
        reason = "not signed in";

        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var separator = token.IndexOf('.');
        if (separator <= 0 || separator == token.Length - 1)
        {
            reason = "the session token is malformed";
            return false;
        }

        var payload = token[..separator];
        var provided = token[(separator + 1)..];

        if (!FixedTimeEqualsSafe(provided, Signature(payload, key)))
        {
            reason = "the session token is not ours";
            return false;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        }
        catch (FormatException)
        {
            reason = "the session token is malformed";
            return false;
        }

        var bar = decoded.LastIndexOf('|');
        if (bar <= 0 || bar == decoded.Length - 1 || !long.TryParse(decoded[(bar + 1)..], out var ticks))
        {
            reason = "the session token is malformed";
            return false;
        }

        var candidate = new DateTimeOffset(ticks, TimeSpan.Zero);
        if (candidate <= DateTimeOffset.UtcNow)
        {
            reason = "the session has expired";
            return false;
        }

        username = decoded[..bar];
        expiresAtUtc = candidate;
        reason = string.Empty;
        return true;
    }

    private static string Signature(string payload, byte[] key)
    {
        using var hmac = new HMACSHA256(key);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    private static bool FixedTimeEqualsSafe(string left, string right)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromBase64String(left), Convert.FromBase64String(right));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}