using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Web.Monitoring.Tests;

/// <summary>
/// The parts of the admin panel that decide who is allowed in: the password hash, the session
/// token, the rate limiter and the mask that keeps a credential off a screen.
/// <para>
/// These are the pieces where a mistake is invisible until someone is on the wrong side of them,
/// so each one is tested against the attack it exists for rather than against its own happy path.
/// </para>
/// </summary>
public class SecurityTests
{
    // ---------------------------------------------------------------- password hashing

    [Fact]
    public void TheSamePasswordHashesDifferentlyEveryTime()
    {
        var first = PasswordHasher.Hash("correct horse battery", out var firstSalt);
        var second = PasswordHasher.Hash("correct horse battery", out var secondSalt);

        // Two identical hashes would mean a fixed salt, and a fixed salt turns the table into a
        // lookup: one rainbow table works against every account on every installation.
        Assert.NotEqual(first, second);
        Assert.NotEqual(firstSalt, secondSalt);

        Assert.True(PasswordHasher.Verify("correct horse battery", first, firstSalt, PasswordHasher.DefaultIterations));
        Assert.True(PasswordHasher.Verify("correct horse battery", second, secondSalt, PasswordHasher.DefaultIterations));
    }

    [Fact]
    public void AVerificationFailsForTheWrongPasswordAndForCorruptStorage()
    {
        var hash = PasswordHasher.Hash("correct horse battery", out var salt);

        Assert.False(PasswordHasher.Verify("Correct horse battery", hash, salt, PasswordHasher.DefaultIterations));
        Assert.False(PasswordHasher.Verify(string.Empty, hash, salt, PasswordHasher.DefaultIterations));

        // A corrupt row must be a failed login, not an unhandled exception on the login route.
        Assert.False(PasswordHasher.Verify("correct horse battery", "not base64!!", salt, PasswordHasher.DefaultIterations));
        Assert.False(PasswordHasher.Verify("correct horse battery", hash, "not base64!!", PasswordHasher.DefaultIterations));
        Assert.False(PasswordHasher.Verify("correct horse battery", hash, string.Empty, PasswordHasher.DefaultIterations));
        Assert.False(PasswordHasher.Verify("correct horse battery", null, salt, PasswordHasher.DefaultIterations));
    }

    [Fact]
    public void AnIterationCountWrittenByAnOlderBuildStillVerifies()
    {
        var old = PasswordHasher.Hash("correct horse battery", out var salt, iterations: 10_000);

        // The count is stored per account for exactly this: raising the default must not lock
        // everybody out, and a hand-edited row must not make verification free.
        Assert.True(PasswordHasher.Verify("correct horse battery", old, salt, 10_000));
        Assert.Equal(PasswordHasher.DefaultIterations, PasswordHasher.ClampIterations(0));
        Assert.Equal(PasswordHasher.DefaultIterations, PasswordHasher.ClampIterations(-5));
        Assert.Equal(PasswordHasher.DefaultIterations, PasswordHasher.ClampIterations(int.MaxValue));
        Assert.Equal(50_000, PasswordHasher.ClampIterations(50_000));
    }

    // ---------------------------------------------------------------- session tokens

    [Fact]
    public void ASessionTokenCarriesItsUsernameAndExpiryAndSurvivesARoundTrip()
    {
        var key = AccessToken.NewKey();
        var expires = DateTimeOffset.UtcNow.AddHours(4);

        var token = AccessToken.Issue("admin", expires, key);

        Assert.True(AccessToken.TryValidate(token, key, out var username, out var validatedExpiry, out var reason));
        Assert.Equal("admin", username);
        Assert.Equal(expires.UtcTicks, validatedExpiry.UtcTicks);
        Assert.Equal(string.Empty, reason);
    }

    [Fact]
    public void AnEditedTokenIsRefused()
    {
        var key = AccessToken.NewKey();
        var token = AccessToken.Issue("admin", DateTimeOffset.UtcNow.AddHours(4), key);

        var separator = token.IndexOf('.');
        var payload = token[..separator];
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(payload));

        // The attack: sign in as yourself, then edit the timestamp to make the session last a year.
        // The signature covers the payload, so the edit is detected rather than trusted.
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes(decoded.Replace("admin", "root")));
        var tampered = forged + "." + token[(separator + 1)..];

        Assert.False(AccessToken.TryValidate(tampered, key, out _, out _, out var reason));
        Assert.Contains("not ours", reason);

        // And a token signed with a different key is not accepted by this one.
        Assert.False(AccessToken.TryValidate(token, AccessToken.NewKey(), out _, out _, out _));
    }

    [Fact]
    public void AnExpiredSessionIsRefused()
    {
        var key = AccessToken.NewKey();
        var token = AccessToken.Issue("admin", DateTimeOffset.UtcNow.AddMinutes(-1), key);

        Assert.False(AccessToken.TryValidate(token, key, out _, out _, out var reason));
        Assert.Contains("expired", reason);

        // Malformed input is refused too: a cookie that has been truncated by a proxy must not
        // throw on the way past the guard.
        foreach (var junk in new[] { "", "no-dot", ".onlysignature", "...." })
        {
            Assert.False(AccessToken.TryValidate(junk, key, out _, out _, out _));
        }
    }

    // ---------------------------------------------------------------- rate limiting

    [Fact]
    public void TheRateLimiterAllowsExactlyItsCapacityAndThenRefuses()
    {
        var limiter = new SlidingWindowRateLimiter(3, TimeSpan.FromMinutes(5));
        var now = new DateTimeOffset(2024, 6, 17, 10, 0, 0, TimeSpan.Zero);

        Assert.True(limiter.TryHit("1.2.3.4", now));
        Assert.True(limiter.TryHit("1.2.3.4", now.AddSeconds(1)));
        Assert.True(limiter.TryHit("1.2.3.4", now.AddSeconds(2)));
        Assert.False(limiter.TryHit("1.2.3.4", now.AddSeconds(3)));

        // Another address is another allowance: one client hammering the panel must not lock out
        // everybody else behind the same front door.
        Assert.True(limiter.TryHit("5.6.7.8", now.AddSeconds(3)));
    }

    [Fact]
    public void TheWindowMovesSoHitsCannotBeSplitAcrossTwoOfThem()
    {
        var limiter = new SlidingWindowRateLimiter(2, TimeSpan.FromMinutes(1));
        var start = new DateTimeOffset(2024, 6, 17, 10, 0, 0, TimeSpan.Zero);

        Assert.True(limiter.TryHit("key", start));
        Assert.True(limiter.TryHit("key", start.AddSeconds(30)));
        Assert.False(limiter.TryHit("key", start.AddSeconds(50)));

        // A fixed-window counter would have reset at 10:01:00 and allowed two more immediately.
        // The sliding one still holds the hits from 10:00:00 and 10:00:30, and keeps counting the
        // refusals too, so waiting does not buy a fresh allowance.
        Assert.False(limiter.TryHit("key", start.AddSeconds(61)));
        Assert.False(limiter.TryHit("key", start.AddSeconds(91)));

        // By 10:02:32 the first two hits have left the window and there is room again.
        Assert.True(limiter.TryHit("key", start.AddSeconds(152)));
    }

    [Fact]
    public void AResetForgetsAnAddressAndPruningForgetsOnesThatHaveGoneQuiet()
    {
        var limiter = new SlidingWindowRateLimiter(1, TimeSpan.FromMinutes(5));
        var now = new DateTimeOffset(2024, 6, 17, 10, 0, 0, TimeSpan.Zero);

        Assert.True(limiter.TryHit("key", now.AddSeconds(1)));
        Assert.False(limiter.TryHit("key", now.AddSeconds(2)));
        Assert.Equal(2, limiter.Count("key", now.AddSeconds(2)));
        Assert.Equal(now.AddSeconds(1) + TimeSpan.FromMinutes(5), limiter.RetryAfter("key", now.AddSeconds(2)));

        limiter.Reset("key");
        Assert.Equal(0, limiter.Count("key", now));

        // A host that runs for months must not keep one entry per address it has ever seen.
        var quiet = new SlidingWindowRateLimiter(5, TimeSpan.FromMinutes(1));
        quiet.TryHit("old", now);
        Assert.Equal(1, quiet.Prune(now.AddMinutes(2)));
        Assert.Equal(0, quiet.Prune(now.AddMinutes(3)));
    }

    // ---------------------------------------------------------------- secret masking

    [Theory]
    [InlineData("Server=localhost;Database=app;User ID=sa;Password=hunter2;", "Server=localhost;Database=app;User ID=sa;Password=********;")]
    [InlineData("Data Source=db.example;Initial Catalog=app;Pwd=secret", "Data Source=db.example;Initial Catalog=app;Pwd=********")]
    [InlineData("Server=localhost;Database=app;Trusted_Connection=True", "Server=localhost;Database=app;Trusted_Connection=True")]
    public void AMaskedConnectionStringKeepsWhatIdentifiesItAndHidesWhatSignsIn(string input, string expected)
    {
        Assert.Equal(expected, SecretScrubber.Scrub(input));
    }

    [Fact]
    public void AMaskedConnectionStringIsRecognisedAsAlreadyMasked()
    {
        var masked = SecretScrubber.Scrub("Server=localhost;Database=app;Password=hunter2;");

        Assert.False(SecretScrubber.LooksLikeASecret(masked));
        Assert.True(SecretScrubber.LooksLikeASecret("Server=localhost;Database=app;Password=hunter2;"));

        // Null and blank are not secrets, and a malformed string must not make the scrubber throw:
        // it is called on every connection string the panel shows, including a broken one.
        Assert.False(SecretScrubber.LooksLikeASecret(null));
        Assert.False(SecretScrubber.LooksLikeASecret("   "));
        Assert.Equal("not a connection string", SecretScrubber.Scrub("not a connection string"));
    }

    // ---------------------------------------------------------------- the login itself

    [Fact]
    public async Task ASignInIssuesASessionAndASessionThatOnlyThatAccountCanUse()
    {
        using var fixture = new AdminFixture();

        await fixture.Store.CreateUserAsync("admin", "correct horse battery");
        await fixture.Registry.InitialiseAsync();

        var outcome = await fixture.Auth.LoginAsync("admin", "correct horse battery", "10.0.0.1");

        Assert.True(outcome.Success);
        Assert.Equal("admin", outcome.Username);
        Assert.NotNull(outcome.Token);

        Assert.True(fixture.Auth.TryValidateSession(outcome.Token, out var username, out _));
        Assert.Equal("admin", username);

        // The CSRF token is derived from the session, so a request from another site - which can
        // send the cookie but cannot read the page to copy the token - is refused.
        var csrf = fixture.Auth.CsrfTokenFor("admin", outcome.Token!);
        Assert.False(string.IsNullOrWhiteSpace(csrf));
        Assert.Equal(csrf, fixture.Auth.CsrfTokenFor("admin", outcome.Token!));
        Assert.NotEqual(csrf, fixture.Auth.CsrfTokenFor("admin", outcome.Token! + "x"));
    }

    [Fact]
    public async Task AWrongPasswordIsRefusedWithoutSayingWhetherTheAccountExists()
    {
        using var fixture = new AdminFixture();
        await fixture.Store.CreateUserAsync("admin", "correct horse battery");
        await fixture.Registry.InitialiseAsync();

        var wrongPassword = await fixture.Auth.LoginAsync("admin", "wrong", "10.0.0.1");
        var unknownAccount = await fixture.Auth.LoginAsync("nobody", "wrong", "10.0.0.1");

        Assert.False(wrongPassword.Success);
        Assert.False(unknownAccount.Success);

        // Identical wording: a panel that confirms which usernames exist hands an attacker half
        // of the work for free.
        Assert.Equal(wrongPassword.Message, unknownAccount.Message);
    }

    [Fact]
    public async Task FiveWrongPasswordsLockTheAccountAndTheLockSurvivesTheHost()
    {
        using var fixture = new AdminFixture();
        await fixture.Store.CreateUserAsync("admin", "correct horse battery");
        await fixture.Registry.InitialiseAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await fixture.Auth.LoginAsync("admin", "wrong", "10.0.0.1");
        }

        var locked = await fixture.Auth.LoginAsync("admin", "correct horse battery", "10.0.0.1");
        Assert.False(locked.Success);
        Assert.Contains("locked", locked.Message);

        // The lock is a moment in the database, not a counter in memory: restarting the host is
        // not a way around it.
        var user = await fixture.Store.FindUserAsync("admin");
        Assert.NotNull(user);
        Assert.True(user.IsLocked);
    }

    [Fact]
    public async Task AnAddressThatAsksTooOftenIsRefusedWhateverTheUsername()
    {
        using var fixture = new AdminFixture();
        await fixture.Store.CreateUserAsync("admin", "correct horse battery");
        await fixture.Registry.InitialiseAsync();

        // The per-address limit is lowered so the test does not have to make fifty attempts.
        var host = fixture.Registry.Host;
        host.LoginMaxAttemptsPerAddress = 4;
        await fixture.Store.WriteHostSettingsAsync(host);
        await fixture.Registry.RefreshAsync();

        for (var attempt = 0; attempt < 6; attempt++)
        {
            await fixture.Auth.LoginAsync("admin-" + attempt, "wrong", "10.0.0.9");
        }

        var refused = await fixture.Auth.LoginAsync("admin", "correct horse battery", "10.0.0.9");

        Assert.False(refused.Success);
        Assert.Contains("this address", refused.Message);
    }

    /// <summary>A configuration database, a registry and an auth service wired together.</summary>
    private sealed class AdminFixture : IDisposable
    {
        private readonly string _path;

        public AdminFixture()
        {
            _path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "monitoring-admin-" + Guid.NewGuid().ToString("N") + ".db");

            Store = new ConfigStore(_path, NullLogger<ConfigStore>.Instance);

            // Without this the file exists but holds no tables, and the first account insert
            // fails with "no such table" - a fixture bug, not a product one.
            Store.InitialiseAsync().GetAwaiter().GetResult();

            Registry = new ProjectRegistry(
                Store,
                Options.Create(new MonitoringOptions()),
                Options.Create(new StorageOptions()),
                Options.Create(new CapacityOptions()),
                Options.Create(new CompactionOptions()),
                Options.Create(new RetentionOptions()),
                NullLogger<ProjectRegistry>.Instance);

            Auth = new AdminAuthService(Store, Options.Create(new AdminOptions()), Registry, NullLogger<AdminAuthService>.Instance);
        }

        public ConfigStore Store { get; }

        public ProjectRegistry Registry { get; }

        public AdminAuthService Auth { get; }

        public void Dispose()
        {
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var file = _path + suffix;
                try
                {
                    if (System.IO.File.Exists(file))
                    {
                        System.IO.File.Delete(file);
                    }
                }
                catch (IOException)
                {
                    // A test that cannot clean up after itself has failed for a different reason.
                }
            }
        }
    }
}