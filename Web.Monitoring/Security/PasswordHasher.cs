using System.Security.Cryptography;

namespace Web.Monitoring.Security;

/// <summary>
/// How an admin password is stored: PBKDF2-SHA256 with a random salt per user.
/// <para>
/// Deliberately not a dependency. The requirement is that the password is never stored in
/// plain text and never recoverable from what is stored, and <see cref="Rfc2898DeriveBytes"/>
/// does both with something that ships in the framework - which matters here more than usual,
/// because this project carries one dependency on purpose and adds to it only when it has to.
/// </para>
/// <para>
/// The iteration count is stored beside the hash rather than assumed, so raising it later does
/// not invalidate the accounts that exist: a hash written at 100,000 iterations still verifies
/// at 100,000 after the default has moved to 200,000.
/// </para>
/// </summary>
public static class PasswordHasher
{
    /// <summary>The count new hashes are written with. Chosen to cost a fraction of a second.</summary>
    public const int DefaultIterations = 100_000;

    private const int SaltBytes = 16;
    private const int KeyBytes = 32;
    private const int MinimumIterations = 1_000;
    private const int MaximumIterations = 10_000_000;

    /// <summary>
    /// Hashes <paramref name="password"/> and returns the key as base64, with the salt as a
    /// separate base64 string. Two strings rather than one encoded blob: the salt has to be
    /// readable without the password, and keeping it separate makes that obvious.
    /// </summary>
    public static string Hash(string password, out string saltBase64, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var effective = ClampIterations(iterations);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, effective, HashAlgorithmName.SHA256, KeyBytes);

        saltBase64 = Convert.ToBase64String(salt);
        return Convert.ToBase64String(key);
    }

    /// <summary>
    /// Constant-time comparison, so a wrong password takes the same time as a right one. The
    /// decode is guarded because a corrupt row must be a failed login, not an unhandled
    /// exception on the login route.
    /// </summary>
    public static bool Verify(string password, string? storedHashBase64, string? saltBase64, int iterations)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(storedHashBase64) || string.IsNullOrWhiteSpace(saltBase64))
        {
            return false;
        }

        byte[] stored;
        byte[] salt;

        try
        {
            stored = Convert.FromBase64String(storedHashBase64);
            salt = Convert.FromBase64String(saltBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length == 0)
        {
            return false;
        }

        var candidate = Rfc2898DeriveBytes.Pbkdf2(
            password, salt, ClampIterations(iterations), HashAlgorithmName.SHA256, stored.Length);

        return CryptographicOperations.FixedTimeEquals(stored, candidate);
    }

    /// <summary>
    /// Keeps a hand-edited iteration count from being used to make verification free, or from
    /// making the host unable to start. A value outside the range is replaced by the default
    /// rather than rejected, because a row written by hand should still log in.
    /// </summary>
    public static int ClampIterations(int iterations) =>
        iterations < MinimumIterations || iterations > MaximumIterations ? DefaultIterations : iterations;
}